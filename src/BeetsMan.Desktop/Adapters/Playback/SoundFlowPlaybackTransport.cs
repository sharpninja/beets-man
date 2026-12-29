using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;

namespace BeetsMan.Desktop.Adapters.Playback;

/// <summary>Resolves the requested catalog track and sends transport to the SoundFlow decks.</summary>
/// <remarks>2026-11-24: Bind cached media to the native backend for FR-PLAYER-001#ac-transport and FR-LIBRARY-001#ac-offline.</remarks>
/// <remarks>2026-11-25: Share the native application adapter with mixer and EQ commands for FR-PLAYER-001#ac-mix.</remarks>
/// <remarks>2026-11-30: Prepare verified shared media directly for TR-PEERSYNC-ARCH-001#ac-scoped-effects.</remarks>
public sealed class SoundFlowPlaybackTransport(LiteDbCatalogReader catalog, SoundFlowDecks decks, IPlaybackLoudnessAnalyzer? analysis = null)
    : IPlaybackTransportTarget, IPlaybackMixTarget, IPlaybackPolicyFileTarget, IPlaybackOccurrenceTarget, IPlaybackRecordingTarget, IOpticalPlaybackTarget
{
    /// <inheritdoc />
    public async Task<Outcome<DeckState>> ChangeAsync(DeckId deck, Guid trackId, TimeSpan? startPosition, TransportStatus status,
        CancellationToken cancellationToken)
    {
        if (startPosition is not { } position)
            return await decks.ChangeStatusAsync(deck, trackId, status, cancellationToken).ConfigureAwait(false);

        return await PrepareOccurrenceAsync(deck, trackId, null, position, status, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>2026-12-27: Prepare the exact album-aware native policy for TR-PLAYBACKPROFILE-ARCH-001#ac-contract.</remarks>
    public Task<Outcome<DeckState>> PrepareOccurrenceAsync(DeckId deck, Guid trackId, Guid? albumContext, TimeSpan position,
        TransportStatus status, CancellationToken cancellationToken) =>
        PrepareNativeAsync(deck, trackId, trackId, albumContext, position, status, cancellationToken);

    /// <inheritdoc />
    public Task<Outcome<DeckState>> PrepareRecordingAsync(DeckId deck, QueueEntry occurrence, RecordingVersionCandidate recording,
        TimeSpan position, TransportStatus status, CancellationToken token) =>
        PrepareNativeAsync(deck, occurrence.TrackId, recording.TrackId, occurrence.AlbumContextId, position, status, token, recording);

    /// <summary>Loads the selected file using the logical queue track ID and the actual recording's native options.</summary>
    /// <remarks>2026-12-27: Share the normal playback graph and native policy for TR-PLAYBACKPROFILE-ARCH-001#ac-contract.</remarks>
    private async Task<Outcome<DeckState>> PrepareNativeAsync(DeckId deck, Guid queueTrack, Guid fileTrack, Guid? albumContext,
        TimeSpan position, TransportStatus status, CancellationToken token, RecordingVersionCandidate? selected = null)
    {
        var source = await catalog.ResolveSoundFlowTrackAsync(fileTrack, albumContext, analysis, token, selected).ConfigureAwait(false);
        return source switch
        {
            Outcome<(TrackAvailability, string?, ResolvedNativePlaybackPolicy)>.Success { Value: (TrackAvailability.Downloaded, { } path, var policy) } =>
                await decks.PrepareAsync(deck, queueTrack, path, position, status, policy, token).ConfigureAwait(false),
            Outcome<(TrackAvailability, string?, ResolvedNativePlaybackPolicy)>.Success => new Outcome<DeckState>.Invalid([new("track-not-available")]),
            Outcome<(TrackAvailability, string?, ResolvedNativePlaybackPolicy)>.Cancelled => new Outcome<DeckState>.Cancelled(),
            Outcome<(TrackAvailability, string?, ResolvedNativePlaybackPolicy)>.Conflict conflict => new Outcome<DeckState>.Conflict(conflict.Code, conflict.ActualRevision),
            Outcome<(TrackAvailability, string?, ResolvedNativePlaybackPolicy)>.Invalid invalid => new Outcome<DeckState>.Invalid(invalid.Issues),
            Outcome<(TrackAvailability, string?, ResolvedNativePlaybackPolicy)>.DependencyFailure failure => new Outcome<DeckState>.DependencyFailure(failure.Code, failure.Retryable),
            _ => throw new InvalidOperationException("Unexpected media resolution result.")
        };
    }

    /// <inheritdoc />
    public TimeSpan? ReadPreparedCrossfadeOffset(DeckId deck, Guid track) => decks.ReadPreparedCrossfadeOffset(deck, track);

    /// <inheritdoc />
    public Task<Outcome<DeckState>> PrepareFileAsync(DeckId deck, Guid track, string path, TimeSpan position, TransportStatus status,
        CancellationToken token) => decks.PrepareAsync(deck, track, path, position, status, token);

    /// <inheritdoc />
    /// <remarks>2026-12-29: Prepare the admitted optical track without catalog lookup for FR-PLAYQUEUE-001#ac-cd-album-mode.</remarks>
    public Task<Outcome<DeckState>> PrepareOpticalAsync(DeckId deck, Guid track, Stream stream, TimeSpan position,
        TransportStatus status, CancellationToken token) => decks.PrepareOpticalAsync(deck, track, stream, position, status, token);

    /// <inheritdoc />
    /// <remarks>2026-12-27: Apply the admitted Direct owner's immutable policy for TR-PLAYBACKPROFILE-ARCH-001#ac-contract.</remarks>
    public Task<Outcome<DeckState>> PrepareFileWithPolicyAsync(DeckId deck, Guid track, string path, TimeSpan position,
        TransportStatus status, ResolvedNativePlaybackPolicy policy, CancellationToken token) =>
        decks.PrepareAsync(deck, track, path, position, status, policy, token);

    /// <inheritdoc />
    public Task<Outcome<DeckState>> SeekAsync(DeckId deck, Guid trackId, TimeSpan position, CancellationToken cancellationToken) =>
        decks.SeekAsync(deck, trackId, position, cancellationToken);

    /// <inheritdoc />
    public Task<Outcome<DeckState>> ReadAsync(DeckId deck, Guid trackId, CancellationToken cancellationToken) =>
        decks.ReadAsync(deck, trackId, cancellationToken);

    /// <inheritdoc />
    public Task<Outcome<bool>> ApplyMixAsync(PlaybackMixSettings settings, bool abandonAutomaticFade, CancellationToken cancellationToken) =>
        decks.ApplyMixAsync(settings, abandonAutomaticFade, cancellationToken);
}
