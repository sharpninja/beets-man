using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbCatalogReader
{
    /// <summary>Captures the native owner together with the exact media path before reading its local playback policy.</summary>
    /// <remarks>2026-12-27: Keep native track policy reads off the audio callback and within the captured library for TR-PLAYBACKPROFILE-ARCH-001#ac-contract.</remarks>
    internal async Task<Outcome<(TrackAvailability Availability, string? Path, ResolvedNativePlaybackPolicy Policy)>> ResolveSoundFlowTrackAsync(
        Guid trackId, Guid? albumContext, IPlaybackLoudnessAnalyzer? analysis, CancellationToken token, RecordingVersionCandidate? selected = null)
    {
        var resolved = await store.ReadAsync<(TrackAvailability Availability, string? Path, NativePlaybackPolicyInput? Input)>(database =>
        {
            var native = Volatile.Read(ref nativeCatalog);
            var catalog = ReadCatalogDocuments(database, ReadLocalMaintenance(batchScope?.OriginInstanceId), native);
            var (availability, path) = ResolveMedia(catalog, native, trackId, verifyContent: true);
            // 2026-12-27: Reject a changed native owner or media path before analyzing a selected version for TR-TRACKVERSION-ARCH-001#ac-contract.
            if (selected is { } expected && (native is null || native.Rows.Binding.LibraryId != expected.Scope.LibraryId ||
                native.Rows.Binding.LocalCatalogId != expected.Scope.LocalCatalogId || trackId != expected.TrackId ||
                availability != TrackAvailability.Downloaded || path is null || !string.Equals(path, expected.LocalPath, StringComparison.Ordinal)))
                return new Outcome<(TrackAvailability, string?, NativePlaybackPolicyInput?)>.Conflict("recording-source-changed", null);
            NativePlaybackPolicyInput? input = null;
            if (availability == TrackAvailability.Downloaded && native is not null &&
                native.Rows.Tracks.TryGetValue(trackId, out var item))
            {
                var genre = ReadText(item, "Genre");
                ImmutableArray<string> tags = string.IsNullOrWhiteSpace(genre) ? [] : [genre];
                var album = albumContext is { } id && native.Rows.Albums.ContainsKey(id) ? id : (Guid?)null;
                input = new(native.Rows.Binding.LibraryId, trackId, album, tags);
            }
            return new Outcome<(TrackAvailability, string?, NativePlaybackPolicyInput?)>.Success((availability, path, input));
        }, token).ConfigureAwait(false);

        switch (resolved)
        {
            case Outcome<(TrackAvailability Availability, string? Path, NativePlaybackPolicyInput? Input)>.Success { Value: var track }:
                if (track.Input is not { } input)
                    return new Outcome<(TrackAvailability, string?, ResolvedNativePlaybackPolicy)>.Success((track.Availability, track.Path, ResolvedNativePlaybackPolicy.Default));
                var tuning = await new NativePlaybackPolicyResolver(store, analysis).ResolveAsync(input, token, track.Path).ConfigureAwait(false);
                return tuning is Outcome<ResolvedNativePlaybackPolicy>.Success { Value: var policy }
                    ? new Outcome<(TrackAvailability, string?, ResolvedNativePlaybackPolicy)>.Success((track.Availability, track.Path, policy))
                    : SoundFlowPolicyFailure(tuning);
            default:
                return SoundFlowPolicyFailure(resolved);
        }
    }

    /// <summary>Forwards the exact catalog or preference failure to the transport.</summary>
    private static Outcome<(TrackAvailability, string?, ResolvedNativePlaybackPolicy)> SoundFlowPolicyFailure<T>(Outcome<T> result) => result switch
    {
        Outcome<T>.Cancelled => new Outcome<(TrackAvailability, string?, ResolvedNativePlaybackPolicy)>.Cancelled(),
        Outcome<T>.Conflict conflict => new Outcome<(TrackAvailability, string?, ResolvedNativePlaybackPolicy)>.Conflict(conflict.Code, conflict.ActualRevision),
        Outcome<T>.Invalid invalid => new Outcome<(TrackAvailability, string?, ResolvedNativePlaybackPolicy)>.Invalid(invalid.Issues),
        Outcome<T>.DependencyFailure failure =>
            new Outcome<(TrackAvailability, string?, ResolvedNativePlaybackPolicy)>.DependencyFailure(failure.Code, failure.Retryable),
        _ => throw new InvalidOperationException("Unexpected native playback source result.")
    };
}
