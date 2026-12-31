using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Application.Playback;

/// <summary>Applies playback eligibility to the live queue by occurrence.</summary>
/// <remarks>2026-12-29: Preserve order, avoid implicit starts, and stop an exhausted queue for FR-PLAYQUEUE-001#ac-checked-occurrence.</remarks>
public sealed partial class PlaybackSessionHandlers : ICommandHandler<SetQueueOccurrenceCheck, PlaybackState>
{
    /// <inheritdoc />
    public Task<Outcome<PlaybackState>> HandleAsync(SetQueueOccurrenceCheck command, CommandContext context, CancellationToken token) =>
        RunCommandAsync(command.SessionId, command, context, ct => SetOccurrenceCheckAsync(command, context.Request, ct), token);

    /// <summary>Updates only the checked occurrence and persists any resulting stop with the new queue.</summary>
    /// <remarks>2026-12-29: Scope a check to the visible revision and its owner for FR-PLAYQUEUE-001#ac-checked-occurrence.</remarks>
    /// <remarks>2026-12-29: Persist the exact source choice for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
    private async Task<Outcome<PlaybackState>> SetOccurrenceCheckAsync(SetQueueOccurrenceCheck command, RequestContext request, CancellationToken token)
    {
        if (!MatchesQueueCatalog(request))
            return await RejectedQueueScope().ConfigureAwait(false);
        if (command.ExpectedQueueRevision != state.Queue.QueueRevision)
            return Conflict("stale-playback-queue", state.Queue.QueueRevision);
        var entry = state.Queue.Entries.FirstOrDefault(candidate => candidate.EntryId == command.EntryId);
        if (entry is null)
            return Invalid("queue-entry-unavailable");
        if (entry.IsChecked == command.IsChecked)
            return Success();

        var entries = state.Queue.Entries.Replace(entry, entry with { IsChecked = command.IsChecked });
        var exhausted = !entries.Any(candidate => candidate.IsChecked);
        var queue = state.Queue with { Entries = entries, QueueRevision = checked(state.Queue.QueueRevision + 1) };
        AlbumSourceCheckEdit? edit = null;
        if (queue.NativeAlbum is { } album)
        {
            var member = new UncheckedAlbumMember(album.Catalog.LibraryId, album.AlbumId, entry.EntryId);
            queue = queue with { UncheckedAlbumMembers = command.IsChecked
                ? queue.UncheckedAlbumMembers.Remove(member) : queue.UncheckedAlbumMembers.Add(member) };
            edit = new(new AlbumSourceCheckScope.NativeAlbum(member.LibraryId, member.AlbumId),
                AlbumSourceCheckEdit.NativeChoice(entry.TrackId, member.MemberId), entry.EntryId, command.IsChecked);
        }
        if (queue.OpticalAlbum is { } optical)
        {
            var trackNumber = optical.Tracks.First(track => track.EntryId == entry.EntryId).Number;
            queue = queue with { UncheckedOpticalEntries = command.IsChecked
                ? queue.UncheckedOpticalEntries.Remove(entry.EntryId) : queue.UncheckedOpticalEntries.Add(entry.EntryId) };
            edit = new(new AlbumSourceCheckScope.AudioDisc(optical.LayoutDigest), AlbumSourceCheckEdit.DiscChoice(trackNumber),
                entry.EntryId, command.IsChecked);
        }
        if (exhausted || !command.IsChecked && automaticFade?.Entry.EntryId == entry.EntryId)
        {
            var reset = await CancelAutomaticFadeAsync(token).ConfigureAwait(false);
            if (reset is not Outcome<PlaybackState>.Success)
                return reset;
        }

        if (!exhausted || !state.ActiveQueueEntryId.HasValue || state.Status == TransportStatus.Stopped)
            return await CommitAsync(state with { Queue = queue }, false, token, edit).ConfigureAwait(false);

        var primary = state.Decks.FirstOrDefault(candidate => candidate.DeckId == PrimaryDeck);
        if (TransportBackend is not { } target || primary?.TrackId is not Guid track)
            return Invalid("deck-not-prepared");
        var stopped = await target.ChangeAsync(PrimaryDeck, track, null, TransportStatus.Stopped, token).ConfigureAwait(false);
        if (stopped is not Outcome<DeckState>.Success { Value: var deck })
            return CopyFailure(stopped);
        if (!MatchesDeck(deck, PrimaryDeck, track) || deck.Status != TransportStatus.Stopped)
            return InvalidDeckReceipt();

        ObservePlaybackOccurrence(deck, track, state.ActiveQueueEntryId, TransportStatus.Stopped, false);
        return await CommitAsync(WithDeck(state, deck) with
        {
            Queue = queue, Position = deck.Position, Duration = deck.Duration, Status = deck.Status
        }, true, CancellationToken.None, edit).ConfigureAwait(false);
    }
}
