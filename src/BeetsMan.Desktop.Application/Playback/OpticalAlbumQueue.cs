using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaJobs;

namespace BeetsMan.Desktop.Application.Playback;

/// <summary>Starts playback of the audio disc selected in the local drive picker.</summary>
/// <remarks>2026-12-29: Verify the selected medium and capture its native ordering for FR-PLAYQUEUE-001#ac-cd-album-mode.</remarks>
public sealed record PlayAudioDisc(Guid SessionId, long ExpectedQueueRevision, string DeviceId, string LayoutDigest) : ICommand<PlaybackState>;

/// <summary>Identifies the native track number and its stable disc-scoped occurrence.</summary>
/// <remarks>2026-12-29: Keep optical checks stable after drive changes for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
public readonly record struct OpticalQueueTrack(Guid EntryId, int Number);

/// <summary>Identifies the selected optical layout and its ordered audio tracks.</summary>
/// <remarks>2026-12-29: Keep optical Album independent of the catalog for FR-PLAYQUEUE-001#ac-cd-album-mode.</remarks>
public sealed record OpticalAlbumQueue(string DeviceId, string LayoutDigest, ImmutableArray<OpticalQueueTrack> Tracks);

/// <summary>Loads the exact optical Album and sends only its own sectors to the playback deck.</summary>
/// <remarks>2026-12-29: Bind native sectors and ordered queue transport for FR-PLAYQUEUE-001#ac-cd-album-mode.</remarks>
public sealed partial class PlaybackSessionHandlers : ICommandHandler<PlayAudioDisc, PlaybackState>
{
    private Guid? opticalDeckTrack;

    /// <inheritdoc />
    public Task<Outcome<PlaybackState>> HandleAsync(PlayAudioDisc command, CommandContext context, CancellationToken token) =>
        RunCommandAsync(command.SessionId, command, context, ct => LoadOpticalQueueAsync(command, ct), token);

    /// <summary>Opens the captured drive and prepares the first eligible track when the disc has a checked occurrence.</summary>
    /// <remarks>2026-12-29: Preserve the current queue on an unavailable disc for FR-PLAYQUEUE-001#ac-cd-album-mode.</remarks>
    /// <remarks>2026-12-29: Read the detected disc's saved track choices for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
    /// <remarks>2026-12-29: Reopen an all-unchecked disc stopped for FR-PLAYQUEUE-001#ac-checked-occurrence.</remarks>
    private async Task<Outcome<PlaybackState>> LoadOpticalQueueAsync(PlayAudioDisc command, CancellationToken token)
    {
        if (command.ExpectedQueueRevision != state.Queue.QueueRevision)
            return Conflict("stale-playback-queue", state.Queue.QueueRevision);
        if (opticalReader is null || Backend is not IOpticalPlaybackTarget)
            return Invalid("optical-playback-unavailable");
        if (string.IsNullOrWhiteSpace(command.DeviceId) || string.IsNullOrEmpty(command.LayoutDigest))
            return Invalid("disc-selection-required");

        var opened = await opticalReader.OpenAsync(command.DeviceId, token).ConfigureAwait(false);
        if (opened is not Outcome<IAudioDiscSession>.Success selected)
            return CopyFailure(opened);
        AudioDiscLayout layout;
        await using (selected.Value.ConfigureAwait(false))
            layout = selected.Value.Layout;
        if (!string.Equals(layout.LayoutDigest, command.LayoutDigest, StringComparison.Ordinal))
            return Conflict("disc-source-changed", state.Queue.QueueRevision);

        var identity = new Guid(Convert.FromHexString(layout.LayoutDigest).AsSpan(0,16));
        var optical = new OpticalAlbumQueue(command.DeviceId, layout.LayoutDigest,
            [.. layout.Tracks.Where(track => track.IsAudio).Select(track => new OpticalQueueTrack(QueueEntryId(identity, track.Number), track.Number))]);
        var saved = await ReadAlbumSourceChecksAsync(new AlbumSourceCheckScope.AudioDisc(layout.LayoutDigest), token).ConfigureAwait(false);
        if (saved is not Outcome<ImmutableDictionary<string, bool>>.Success choices)
            return CopyFailure(saved);
        var uncheckedEntries = state.Queue.UncheckedOpticalEntries;
        foreach (var track in optical.Tracks)
        {
            if (!choices.Value.TryGetValue(AlbumSourceCheckEdit.DiscChoice(track.Number), out var isChecked))
                continue;
            if (uncheckedEntries.Contains(track.EntryId) == isChecked)
                uncheckedEntries = isChecked ? uncheckedEntries.Remove(track.EntryId) : uncheckedEntries.Add(track.EntryId);
        }
        var entries = optical.Tracks.Select(track => new QueueEntry(track.EntryId, track.EntryId)
            { IsChecked = !uncheckedEntries.Contains(track.EntryId) }).ToImmutableArray();
        if (entries.IsEmpty)
            return Invalid("disc-unavailable");
        var queue = state.Queue with
        {
            QueueRevision = checked(state.Queue.QueueRevision + 1), Entries = entries, OpticalAlbum = optical,
            UncheckedOpticalEntries = uncheckedEntries,
            NativeAlbum = null, DirectCatalog = null, Shuffle = false, BackingPlaylist = null, BackingPlaylistName = null,
            AutoSave = false, SaveStatus = QueueSaveStatus.NotRequested, SaveReceipt = null, BatchSave = null
        };
        // 2026-12-30: Keep any fenced Manual rows during disc reopen for FR-PLAYQUEUE-001#ac-optical-reopen-same-session.
        var manual = playlistBinding is null && !state.Queue.IsAlbum && !state.Queue.Entries.IsEmpty
            ? state.Queue.Entries : retainedManualQueue;
        if (entries.FirstOrDefault(entry => entry.IsChecked) is not { } first)
            return await OpenStoppedQueueAsync(queue, manual, token).ConfigureAwait(false);
        var ready = await PrepareOpticalDeckAsync(optical, first, TimeSpan.Zero, token).ConfigureAwait(false);
        if (ready is not Outcome<DeckState>.Success prepared)
            return CopyFailure(ready);
        if (!MatchesDeck(prepared.Value, PrimaryDeck, first.TrackId) || prepared.Value.Status != TransportStatus.Playing)
            return InvalidDeckReceipt();

        retainedManualQueue = manual;
        playlistBinding = null;
        recordingOffer = null;
        playingOccurrences.Remove(PrimaryDeck);
        state = state with { Queue = queue, Recording = null };
        return await ApplyDeckResultAsync(ready, PrimaryDeck, first.TrackId, first.EntryId, true).ConfigureAwait(false);
    }

    /// <summary>Installs a stopped queue and releases the outgoing source's primary playback.</summary>
    /// <remarks>2026-12-29: Retain the stopped source and retry its checkpoint after applied audio changes for FR-PLAYQUEUE-001#ac-checked-occurrence and ac-mode-order.</remarks>
    private async Task<Outcome<PlaybackState>> OpenStoppedQueueAsync(QueueSnapshot queue, ImmutableArray<QueueEntry> manual, CancellationToken token)
    {
        var reset = await CancelAutomaticFadeAsync(token).ConfigureAwait(false);
        if (reset is not Outcome<PlaybackState>.Success)
            return reset;

        var next = state;
        var audioApplied = state.Status != TransportStatus.Stopped;
        if (audioApplied)
        {
            var primary = state.Decks.FirstOrDefault(candidate => candidate.DeckId == PrimaryDeck);
            if (TransportBackend is not { } target || primary?.TrackId is not Guid track)
                return Invalid("deck-not-prepared");
            var stopped = await target.ChangeAsync(PrimaryDeck, track, null, TransportStatus.Stopped, token).ConfigureAwait(false);
            if (stopped is not Outcome<DeckState>.Success { Value: var deck })
                return CopyFailure(stopped);
            if (!MatchesDeck(deck, PrimaryDeck, track) || deck.Status != TransportStatus.Stopped)
                return InvalidDeckReceipt();
            if (track != opticalDeckTrack)
                ObservePlaybackOccurrence(deck, track, state.ActiveQueueEntryId, TransportStatus.Stopped, false);
            next = WithDeck(next, deck);
        }

        var previousPlaylist = playlistBinding;
        var previousManual = retainedManualQueue;
        retainedManualQueue = manual;
        playlistBinding = null;
        var applied = await CommitAsync(next with
        {
            Queue = queue, Recording = null, ActiveTrackId = null, ActiveQueueEntryId = null,
            Position = TimeSpan.Zero, Duration = null, Status = TransportStatus.Stopped
        }, audioApplied, audioApplied ? CancellationToken.None : token).ConfigureAwait(false);
        if (audioApplied || applied is Outcome<PlaybackState>.Success)
        {
            recordingOffer = null;
            playingOccurrences.Remove(PrimaryDeck);
        }
        else
        {
            playlistBinding = previousPlaylist;
            retainedManualQueue = previousManual;
        }
        return applied;
    }

    /// <summary>Plays the exact checked disc occurrence without consulting a catalog or creating local listening history.</summary>
    /// <remarks>2026-12-29: Use native optical order for FR-PLAYQUEUE-001#ac-cd-album-mode.</remarks>
    private async Task<Outcome<PlaybackState>> StartOpticalEntryAsync(OpticalAlbumQueue album, QueueEntry entry, TimeSpan position,
        CancellationToken token)
    {
        var prepared = await PrepareOpticalDeckAsync(album, entry, position, token).ConfigureAwait(false);
        if (prepared is not Outcome<DeckState>.Success accepted)
            return CopyFailure(prepared);
        if (!MatchesDeck(accepted.Value, PrimaryDeck, entry.TrackId) || accepted.Value.Status != TransportStatus.Playing)
            return InvalidDeckReceipt();
        return await ApplyDeckResultAsync(prepared, PrimaryDeck, entry.TrackId, entry.EntryId, true).ConfigureAwait(false);
    }

    /// <summary>Transfers the verified native stream to the mixer and closes it if preparation is rejected.</summary>
    /// <remarks>2026-12-29: Recheck disc identity on each prepare for FR-PLAYQUEUE-001#ac-cd-album-mode.</remarks>
    private async Task<Outcome<DeckState>> PrepareOpticalDeckAsync(OpticalAlbumQueue album, QueueEntry entry, TimeSpan position,
        CancellationToken token)
    {
        if (opticalReader is null || Backend is not IOpticalPlaybackTarget target)
            return new Outcome<DeckState>.Invalid([new("optical-playback-unavailable")]);
        var track = album.Tracks.FirstOrDefault(track => track.EntryId == entry.EntryId);
        if (track.Number <= 0 || track.EntryId != entry.TrackId)
            return new Outcome<DeckState>.Invalid([new("disc-track-unavailable")]);
        var opened = await AudioDiscWaveStream.OpenAsync(opticalReader, album.DeviceId, album.LayoutDigest, track.Number, token).ConfigureAwait(false);
        if (opened is not Outcome<Stream>.Success source)
            return ConvertOpticalFailure(opened);
        var stream = source.Value;
        var retained = false;
        try
        {
            var reset = await CancelAutomaticFadeAsync(token).ConfigureAwait(false);
            if (reset is not Outcome<PlaybackState>.Success)
                return ConvertOpticalFailure(reset);
            var prepared = await target.PrepareOpticalAsync(PrimaryDeck, entry.TrackId, stream, position, TransportStatus.Playing, token).ConfigureAwait(false);
            retained = prepared is Outcome<DeckState>.Success;
            if (retained)
            {
                opticalDeckTrack = entry.TrackId;
                sharedDecks.Remove(PrimaryDeck);
            }
            return prepared;
        }
        finally
        {
            if (!retained)
                await stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Preserves the native outcome while changing the result payload type.</summary>
    /// <remarks>2026-12-29: Keep absent or changed media observable for FR-PLAYQUEUE-001#ac-cd-album-mode.</remarks>
    private static Outcome<DeckState> ConvertOpticalFailure<T>(Outcome<T> failure) => failure switch
    {
        Outcome<T>.Cancelled => new Outcome<DeckState>.Cancelled(),
        Outcome<T>.Conflict conflict => new Outcome<DeckState>.Conflict(conflict.Code, conflict.ActualRevision),
        Outcome<T>.Invalid invalid => new Outcome<DeckState>.Invalid(invalid.Issues),
        Outcome<T>.DependencyFailure dependency => new Outcome<DeckState>.DependencyFailure(dependency.Code, dependency.Retryable),
        _ => throw new InvalidOperationException("A successful optical preparation has no failure to copy.")
    };
}
