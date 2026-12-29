using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Application.Playback;

/// <summary>Resolves a known queue occurrence in the currently active native catalog.</summary>
/// <remarks>2026-12-27: Keep ordinary and explicitly selected recording playback on the same native resolution boundary for FR-TRACKVERSION-001#ac-album-precedence.</remarks>
public interface IRecordingPlaybackSource
{
    /// <summary>Gets the admitted native owner of the current playback catalog, if present.</summary>
    /// <remarks>2026-12-29: Match the persisted Manual owner before resolving occurrences for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
    RecordingCatalogScope? ActiveCatalog => null;

    /// <summary>Returns a scoped decision from the active native owner. Legacy sources return an absent decision.</summary>
    Task<Outcome<RecordingVersionDecision?>> ResolveOccurrenceAsync(QueueEntry occurrence, RecordingSelectionMode mode,
        Guid? explicitTrack, CancellationToken token);

    /// <summary>Resolves the occurrence only through its expected native owner.</summary>
    /// <remarks>2026-12-29: Carry the Manual checkpoint scope through lookup for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
    Task<Outcome<RecordingVersionDecision?>> ResolveBoundOccurrenceAsync(RecordingCatalogScope expected, QueueEntry occurrence,
        RecordingSelectionMode mode, Guid? explicitTrack, CancellationToken token) => ActiveCatalog == expected
        ? ResolveOccurrenceAsync(occurrence, mode, explicitTrack, token)
        : Task.FromResult<Outcome<RecordingVersionDecision?>>(new Outcome<RecordingVersionDecision?>.Conflict("playback-manual-catalog-unresolved", null));
}

/// <summary>Changes the listener's current recording mode without reordering or restarting the queue.</summary>
/// <remarks>2026-12-27: Allow disabling verified mode filtering for FR-TRACKVERSION-001#ac-verified-modes.</remarks>
public sealed record SetRecordingMode(Guid SessionId, RecordingSelectionMode Mode) : ICommand<PlaybackState>;

/// <summary>Requests one exact recording for a particular queue occurrence.</summary>
/// <remarks>2026-12-27: Preserve the source occurrence while honoring a one-time override for FR-TRACKVERSION-001#ac-album-precedence.</remarks>
public sealed record PlayRecordingVersion(Guid SessionId, Guid EntryId, Guid StableTrackId) : ICommand<PlaybackState>;

/// <summary>Confirms one exact fallback previously offered for an occurrence.</summary>
/// <remarks>2026-12-27: Fence delayed fallback confirmations for FR-TRACKVERSION-001#ac-album-precedence.</remarks>
public sealed record DecideRecordingFallback(Guid SessionId, Guid OfferId, bool Accept) : ICommand<PlaybackState>;

/// <summary>Exposes the mode, audible file and latest scoped disclosure without replacing queue identity.</summary>
/// <remarks>2026-12-27: Show the chosen file or waiting fallback for FR-TRACKVERSION-001#ac-album-precedence.</remarks>
public sealed record RecordingPlaybackState(RecordingSelectionMode Mode, Guid? SelectedTrackId, Guid? OfferId = null,
    Guid? ProposedTrackId = null, string? Reason = null);

public sealed partial class PlaybackSessionHandlers :
    ICommandHandler<SetRecordingMode, PlaybackState>,
    ICommandHandler<PlayRecordingVersion, PlaybackState>,
    ICommandHandler<DecideRecordingFallback, PlaybackState>
{
    private RecordingSelectionMode recordingMode;
    private RecordingPlaybackOffer? recordingOffer;

    /// <inheritdoc />
    public Task<Outcome<PlaybackState>> HandleAsync(SetRecordingMode command, CommandContext context, CancellationToken token) =>
        RunCommandAsync(command.SessionId, command, context, ct =>
        {
            if (!Enum.IsDefined(command.Mode) || (recordingSources is null && sharedPlayback is null))
                return Task.FromResult(Invalid("invalid-recording-mode"));
            recordingMode = command.Mode;
            recordingOffer = null;
            SetRecordingReadback(new(recordingMode, state.Recording?.SelectedTrackId));
            return Task.FromResult(Success());
        }, token);

    /// <inheritdoc />
    public Task<Outcome<PlaybackState>> HandleAsync(PlayRecordingVersion command, CommandContext context, CancellationToken token) =>
        RunCommandAsync(command.SessionId, command, context, async ct =>
        {
            if (context.Request.DirectCatalog != playlistBinding?.DirectCatalog || command.StableTrackId == Guid.Empty ||
                state.Queue.Entries.FirstOrDefault(entry => entry.EntryId == command.EntryId) is not { } occurrence)
                return Invalid("recording-occurrence-unavailable");
            return await StartRecordingEntryAsync(occurrence, TimeSpan.Zero, true, command.StableTrackId, ct).ConfigureAwait(false);
        }, token);

    /// <inheritdoc />
    /// <remarks>2026-12-28: Keep the unavailable reason when Back retires the offer for FR-TRACKVERSION-001#ac-album-precedence.</remarks>
    public Task<Outcome<PlaybackState>> HandleAsync(DecideRecordingFallback command, CommandContext context, CancellationToken token) =>
        RunCommandAsync(command.SessionId, command, context, async ct =>
        {
            if (context.Request.DirectCatalog != playlistBinding?.DirectCatalog ||
                recordingOffer is not { } offer || offer.Id != command.OfferId || offer.QueueRevision != state.Queue.QueueRevision ||
                offer.Mode != recordingMode || !state.Queue.Entries.Contains(offer.Occurrence))
                return Invalid("recording-offer-stale");
            recordingOffer = null;
            if (!command.Accept)
            {
                SetRecordingReadback(new(recordingMode, state.Recording?.SelectedTrackId, Reason: offer.Reason));
                return Success();
            }
            var rechecked = await ResolveRecordingAsync(offer.Occurrence, offer.Mode, offer.ExplicitTrackId, ct).ConfigureAwait(false);
            if (rechecked is not Outcome<RecordingVersionDecision?>.Success { Value: { } latest } ||
                latest.Disposition != RecordingVersionDisposition.Offer || latest.File != offer.File)
            {
                SetRecordingReadback(new(recordingMode, state.Recording?.SelectedTrackId, Reason: "recording-unavailable"));
                return Success();
            }
            return await StartSelectedRecordingAsync(offer.Occurrence, offer.File, TimeSpan.Zero, offer.Reason, true, ct).ConfigureAwait(false);
        }, token);

    /// <summary>Reuses normal playback for legacy inputs and runs scoped selection for native queue occurrences.</summary>
    private async Task<Outcome<PlaybackState>> StartRecordingEntryAsync(QueueEntry entry, TimeSpan position, bool newOccurrence,
        Guid? explicitTrack, CancellationToken token)
    {
        if (!entry.IsChecked)
            return Invalid("queue-entry-unchecked");
        if (state.Queue.OpticalAlbum is { } optical)
            return explicitTrack is null ? await StartOpticalEntryAsync(optical, entry, position, token).ConfigureAwait(false) :
                Invalid("optical-recording-selection-unavailable");
        recordingOffer = null;
        var lookup = await ResolveRecordingAsync(entry, recordingMode, explicitTrack, token).ConfigureAwait(false);
        if (lookup is not Outcome<RecordingVersionDecision?>.Success { Value: var decision })
            return CopyFailure(lookup);
        if (decision is null && state.Queue.NativeAlbum is not null)
            return Conflict("album-playback-owner-unavailable", state.Queue.QueueRevision);
        if (decision is null)
            return explicitTrack is null
                ? await StartDefaultRecordingAsync(entry, position, token, newOccurrence).ConfigureAwait(false)
                : Invalid("recording-catalog-unavailable");
        if (decision.Disposition == RecordingVersionDisposition.Play && decision.File is { } selected)
            return await StartSelectedRecordingAsync(entry, selected, position, decision.Reason, newOccurrence, token).ConfigureAwait(false);

        if (decision.Disposition == RecordingVersionDisposition.Offer && decision.File is { } proposed)
        {
            recordingOffer = new(Guid.NewGuid(), state.Queue.QueueRevision, recordingMode, entry, explicitTrack, proposed, decision.Reason);
            SetRecordingReadback(new(recordingMode, state.Recording?.SelectedTrackId, recordingOffer.Id, proposed.TrackId, decision.Reason));
        }
        else
            SetRecordingReadback(new(recordingMode, state.Recording?.SelectedTrackId, Reason: decision.Reason));
        return Success();
    }

    /// <summary>Queries only the queue's actual owner, including for fallback and automatic fade.</summary>
    /// <remarks>2026-12-27: Never resolve a Direct occurrence in the private catalog under FR-TRACKVERSION-001#ac-album-precedence.</remarks>
    /// <remarks>2026-12-29: Pin local Album resolution to its admitted catalog before any recording lookup for FR-TRACKVERSION-001#ac-album-precedence.</remarks>
    private Task<Outcome<RecordingVersionDecision?>> ResolveRecordingAsync(QueueEntry entry, RecordingSelectionMode mode,
        Guid? explicitTrack, CancellationToken token)
    {
        var album = state.Queue.NativeAlbum;
        if (album is not null && LocalAlbumOwnerChanged(album))
            return Task.FromResult<Outcome<RecordingVersionDecision?>>(
                new Outcome<RecordingVersionDecision?>.Conflict("album-playback-owner-changed", state.Queue.QueueRevision));

        var owner = album?.Catalog ?? (playlistBinding is null && !state.Queue.IsAlbum ? manualCatalog : null);
        var operation = state.Queue.DirectCatalog is { } direct
            ? sharedPlayback?.ResolveRecordingAsync(direct, entry, mode, explicitTrack, token)
            : owner is { } expected
                ? recordingSources?.ResolveBoundOccurrenceAsync(expected, entry, mode, explicitTrack, token)
                : recordingSources?.ResolveOccurrenceAsync(entry, mode, explicitTrack, token);
        return operation ?? Task.FromResult<Outcome<RecordingVersionDecision?>>(album is null
            ? new Outcome<RecordingVersionDecision?>.Success(null)
            : new Outcome<RecordingVersionDecision?>.DependencyFailure("album-playback-owner-unavailable", true));
    }

    /// <summary>Prepares the selected file while retaining the logical queue track and occurrence IDs.</summary>
    private async Task<Outcome<PlaybackState>> StartSelectedRecordingAsync(QueueEntry entry, RecordingVersionCandidate file,
        TimeSpan position, string reason, bool newOccurrence, CancellationToken token)
    {
        if (TransportBackend is not { } target)
            return Invalid("recording-output-unavailable");
        var reset = await CancelAutomaticFadeAsync(token).ConfigureAwait(false);
        if (reset is not Outcome<PlaybackState>.Success)
            return reset;
        var applied = await PrepareSelectedRecordingAsync(target, PrimaryDeck, entry, file, position, TransportStatus.Playing, token)
            .ConfigureAwait(false);
        ObserveEngineStart(entry.TrackId, applied);
        var result = await ApplyDeckResultAsync(applied, PrimaryDeck, entry.TrackId, entry.EntryId, true, TransportStatus.Playing, newOccurrence)
            .ConfigureAwait(false);
        if (result is not Outcome<PlaybackState>.Success)
            return result;
        SetRecordingReadback(new(recordingMode, file.TrackId, Reason: reason));
        return Success();
    }

    /// <summary>Prepares one selected native recording for either the primary deck or an automatic fade.</summary>
    /// <remarks>2026-12-27: Preserve the source occurrence and its explicit album context throughout sample preparation for FR-TRACKVERSION-001#ac-album-precedence.</remarks>
    private async Task<Outcome<DeckState>> PrepareSelectedRecordingAsync(IPlaybackTransportTarget target, DeckId deck,
        QueueEntry entry, RecordingVersionCandidate file, TimeSpan position, TransportStatus status, CancellationToken token)
    {
        if (state.Queue.NativeAlbum is { } album && file.Scope != album.Catalog)
            return new Outcome<DeckState>.Conflict("album-playback-owner-changed", state.Queue.QueueRevision);
        if (state.Queue.DirectCatalog is { } direct)
            return await PrepareDeckAsync(target, deck, entry.TrackId, position, status, direct, token, entry.AlbumContextId, file)
                .ConfigureAwait(false);
        Outcome<DeckState> applied;
        if (target is IPlaybackRecordingTarget recordings)
            applied = await recordings.PrepareRecordingAsync(deck, entry, file, position, status, token).ConfigureAwait(false);
        else if (file.TrackId == entry.TrackId)
            return await PrepareDeckAsync(target, deck, entry.TrackId, position, status, null, token, entry.AlbumContextId)
                .ConfigureAwait(false);
        else if (target is IPlaybackFileTarget files && file.LocalPath is { } path)
            applied = await files.PrepareFileAsync(deck, entry.TrackId, path, position, status, token).ConfigureAwait(false);
        else
            return new Outcome<DeckState>.Invalid([new("recording-output-unavailable")]);
        if (applied is Outcome<DeckState>.Success { Value: var prepared } && MatchesDeck(prepared, deck, entry.TrackId) && sharedDecks.Remove(deck))
            playingOccurrences.Remove(deck);
        return applied;
    }

    /// <summary>Keeps the visible recording choice ordered with the owning playback session.</summary>
    private void SetRecordingReadback(RecordingPlaybackState value) =>
        state = state with { Recording = value, Revision = checked(state.Revision + 1) };

    /// <summary>Retains the exact file and queue revision until the listener responds.</summary>
    private sealed record RecordingPlaybackOffer(Guid Id, long QueueRevision, RecordingSelectionMode Mode, QueueEntry Occurrence,
        Guid? ExplicitTrackId, RecordingVersionCandidate File, string Reason);
}
