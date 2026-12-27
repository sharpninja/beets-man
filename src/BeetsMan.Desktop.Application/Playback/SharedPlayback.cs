using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Replication;

namespace BeetsMan.Desktop.Application.Playback;

/// <summary>Prepares an exact verified file without resolving its track ID in the private catalog.</summary>
/// <remarks>2026-11-30: Preserve scoped playback for TR-PEERSYNC-ARCH-001#ac-scoped-effects.</remarks>
public interface IPlaybackFileTarget
{
    /// <summary>Prepares a deck from the supplied local file at the requested position.</summary>
    Task<Outcome<DeckState>> PrepareFileAsync(DeckId deck, Guid track, string path, TimeSpan position, TransportStatus status,
        CancellationToken token);
}

/// <summary>Prepares the verified file with its policy already resolved by the catalog owner.</summary>
/// <remarks>2026-12-27: Keep scoped native processing off the audio callback for TR-PLAYBACKPROFILE-ARCH-001#ac-contract.</remarks>
public interface IPlaybackPolicyFileTarget : IPlaybackFileTarget
{
    /// <summary>Prepares an exact path and its native playback settings without a catalog lookup in the output.</summary>
    Task<Outcome<DeckState>> PrepareFileWithPolicyAsync(DeckId deck, Guid track, string path, TimeSpan position,
        TransportStatus status, ResolvedNativePlaybackPolicy policy, CancellationToken token);
}

/// <summary>Provides the approved local file and the current shared history permission.</summary>
/// <remarks>2026-11-30: Keep audio access and play publication separate for FR-PEERSYNC-001#ac-committed-records.</remarks>
public sealed record SharedPlaybackMedia(string LocalPath, bool RecordHistory)
{
    /// <summary>Gets the exact native file's optional policy, resolved before opening the deck.</summary>
    /// <remarks>2026-12-27: Carry one catalog-owned policy for FR-PLAYBACKPROFILE-001#ac-eq-profiles and ac-loudness.</remarks>
    public ResolvedNativePlaybackPolicy? Policy { get; init; }
}

/// <summary>Returns the saved local checkpoint and whether the agreement admitted the observed play.</summary>
/// <remarks>2026-11-30: Preserve local playback when authority changes before commitment for FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
public sealed record SharedPlaybackCheckpoint(PlaybackCheckpoint Checkpoint, bool PlayRecorded);

/// <summary>Resolves playable media and persists plays within a specific shared catalog.</summary>
/// <remarks>2026-11-30: Bind FR-PLAYER-001#ac-transport and FR-RECORDS-001#ac-offline to the same agreement.</remarks>
public interface ISharedPlaybackCatalog
{
    /// <summary>Resolves the selected track to an approved file on this desktop.</summary>
    Task<Outcome<SharedPlaybackMedia>> ResolveAsync(DirectPeerCatalogTarget target, Guid track, CancellationToken token);

    /// <summary>Resolves verified media and its native policy for an output that can apply it.</summary>
    /// <remarks>2026-12-27: Preserve the exact recording and explicit album for FR-PLAYBACKPROFILE-001#ac-eq-profiles.</remarks>
    Task<Outcome<SharedPlaybackMedia>> ResolveForPreparationAsync(DirectPeerCatalogTarget target, Guid track, Guid? albumContext,
        CancellationToken token) => ResolveAsync(target, track, token);

    /// <summary>Resolves recording choices within the selected native agreement, or returns no policy for a legacy catalog.</summary>
    /// <remarks>2026-12-27: Preserve the agreement and occurrence for FR-TRACKVERSION-001#ac-album-precedence.</remarks>
    Task<Outcome<RecordingVersionDecision?>> ResolveRecordingAsync(DirectPeerCatalogTarget target, QueueEntry occurrence,
        RecordingSelectionMode mode, Guid? explicitTrack, CancellationToken token) =>
        Task.FromResult<Outcome<RecordingVersionDecision?>>(new Outcome<RecordingVersionDecision?>.Success(null));

    /// <summary>Commits the observed play and the playback checkpoint together.</summary>
    Task<Outcome<SharedPlaybackCheckpoint>> SavePlayAsync(DirectPeerCatalogTarget target, PlaybackCheckpoint checkpoint, long revision,
        RecordPlay play, CancellationToken token);
}

public sealed partial class PlaybackSessionHandlers
{
    private readonly Dictionary<DeckId, SharedDeckSource> sharedDecks = [];

    /// <summary>Checks the owner of the prepared deck before a scoped control can affect it.</summary>
    /// <remarks>2026-11-30: Fence same-ID private decks for TR-PEERSYNC-ARCH-001#ac-scoped-effects.</remarks>
    private bool MatchesDeckCatalog(RequestContext request, DeckId deck) =>
        request.DirectCatalog is not { } catalog || sharedDecks.GetValueOrDefault(deck)?.Target == catalog;

    /// <summary>Commits a shared start and forgets its occurrence if current authority prevented recording it.</summary>
    /// <remarks>2026-11-30: Keep restart continuity tied to admitted history for FR-RECORDS-001#ac-offline.</remarks>
    private async Task<Outcome<PlaybackCheckpoint>> PersistSharedPlayAsync(DirectPeerCatalogTarget target, PlaybackCheckpoint checkpoint,
        RecordPlay play, DeckId deck, CancellationToken token)
    {
        var result = await sharedPlayback!.SavePlayAsync(target, checkpoint, checkpointRevision, play, token).ConfigureAwait(false);
        if (result is Outcome<SharedPlaybackCheckpoint>.Success { Value: var saved })
        {
            if (!saved.PlayRecorded && playingOccurrences.GetValueOrDefault(deck)?.PlayId == play.PlayId)
                playingOccurrences.Remove(deck);
            return new Outcome<PlaybackCheckpoint>.Success(saved.Checkpoint);
        }
        return result switch
        {
            Outcome<SharedPlaybackCheckpoint>.Cancelled => new Outcome<PlaybackCheckpoint>.Cancelled(),
            Outcome<SharedPlaybackCheckpoint>.Invalid invalid => new Outcome<PlaybackCheckpoint>.Invalid(invalid.Issues),
            Outcome<SharedPlaybackCheckpoint>.Conflict conflict => new Outcome<PlaybackCheckpoint>.Conflict(conflict.Code, conflict.ActualRevision),
            Outcome<SharedPlaybackCheckpoint>.DependencyFailure failure => new Outcome<PlaybackCheckpoint>.DependencyFailure(failure.Code, failure.Retryable),
            _ => throw new InvalidOperationException("Unexpected shared playback checkpoint result.")
        };
    }

    /// <summary>Prepares a queue track using the selected catalog and retains the actual owner of each loaded deck.</summary>
    /// <remarks>2026-11-30: Prevent same-ID fallback during direct playback and automatic fade for TR-PEERSYNC-ARCH-001#ac-scoped-effects.</remarks>
    /// <remarks>2026-12-27: Carry the actual file and occurrence's album into the playback policy resolver for FR-PLAYBACKPROFILE-001#ac-eq-profiles.</remarks>
    private async Task<Outcome<DeckState>> PrepareDeckAsync(IPlaybackTransportTarget transport, DeckId deck, Guid track,
        TimeSpan position, TransportStatus status, DirectPeerCatalogTarget? catalog, CancellationToken token, Guid? albumContext = null,
        RecordingVersionCandidate? recording = null)
    {
        Outcome<DeckState> prepared;
        if (catalog is { } target)
        {
            if (sharedPlayback is null || transport is not IPlaybackFileTarget output)
                return SharedMediaUnavailable<DeckState>();
            var nativeOutput = output as IPlaybackPolicyFileTarget;
            var fileTrack = recording?.TrackId ?? track;
            var resolved = await (nativeOutput is null ? sharedPlayback.ResolveAsync(target, fileTrack, token)
                : sharedPlayback.ResolveForPreparationAsync(target, fileTrack, albumContext, token)).ConfigureAwait(false);
            if (resolved is not Outcome<SharedPlaybackMedia>.Success { Value: var media })
                return resolved switch
                {
                    Outcome<SharedPlaybackMedia>.Cancelled => new Outcome<DeckState>.Cancelled(),
                    Outcome<SharedPlaybackMedia>.Invalid invalid => new Outcome<DeckState>.Invalid(invalid.Issues),
                    Outcome<SharedPlaybackMedia>.Conflict conflict => new Outcome<DeckState>.Conflict(conflict.Code, conflict.ActualRevision),
                    Outcome<SharedPlaybackMedia>.DependencyFailure failure => new Outcome<DeckState>.DependencyFailure(failure.Code, failure.Retryable),
                    _ => throw new InvalidOperationException("Unexpected shared media resolution result.")
                };
            if (recording is not null && !string.Equals(recording.LocalPath, media.LocalPath,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                return SharedMediaUnavailable<DeckState>();
            prepared = await (nativeOutput is not null && media.Policy is { } policy
                ? nativeOutput.PrepareFileWithPolicyAsync(deck, track, media.LocalPath, position, status, policy, token)
                : output.PrepareFileAsync(deck, track, media.LocalPath, position, status, token)).ConfigureAwait(false);
            if (prepared is Outcome<DeckState>.Success { Value: var loaded } && MatchesDeck(loaded, deck, track))
            {
                if (sharedDecks.GetValueOrDefault(deck)?.Target != target && state.Decks.Any(current => current.DeckId == deck && current.Ready))
                    playingOccurrences.Remove(deck);
                sharedDecks[deck] = new(target, media.RecordHistory);
            }
            return prepared;
        }

        prepared = transport is IPlaybackOccurrenceTarget occurrenceTarget
            ? await occurrenceTarget.PrepareOccurrenceAsync(deck, track, albumContext, position, status, token).ConfigureAwait(false)
            : await transport.ChangeAsync(deck, track, position, status, token).ConfigureAwait(false);
        if (prepared is Outcome<DeckState>.Success { Value: var local } && MatchesDeck(local, deck, track) && sharedDecks.Remove(deck))
            playingOccurrences.Remove(deck);
        return prepared;
    }

    private sealed record SharedDeckSource(DirectPeerCatalogTarget Target, bool RecordHistory);
}
