using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;

namespace BeetsMan.Desktop.Application.Playback;

/// <summary>Coordinates playlist backing, ordered queue edits, and durable auto-save receipts.</summary>
/// <remarks>2026-11-24: Implement FR-PLAYER-001#ac-queue-autosave and preserve retries under FR-RECORDS-001#ac-offline.</remarks>
/// <remarks>2026-11-24: Present and recover local queue saves for FR-LIBRARY-002#ac-batch-local and ac-batch-revert.</remarks>
public sealed partial class PlaybackSessionHandlers : ICommandHandler<LoadPlaylistQueue, PlaybackState>,
    ICommandHandler<EditQueue, PlaybackState>, ICommandHandler<SetQueueAutoSave, PlaybackState>,
    ICommandHandler<ReturnToManualQueue, PlaybackState>
{
    private PlaylistQueueBinding? playlistBinding;
    private ImmutableArray<QueueEntry> retainedManualQueue = [];

    private QueuePlaylistPublication? QueuePublication(DirectPeerCatalogTarget? catalog) => catalog is { } shared
        ? sharedPlaylistPublication?.Invoke(shared) : playlistPublication;

    private bool MatchesQueueCatalog(RequestContext request) => request.DirectCatalog is null || request.DirectCatalog == state.Queue.DirectCatalog;

    /// <summary>Rejects a transport action for a previously selected queue.</summary>
    /// <remarks>2026-11-30: Fence explicit queue commands for TR-PEERSYNC-ARCH-001#ac-scoped-effects.</remarks>
    private Task<Outcome<PlaybackState>> RejectedQueueScope() => Task.FromResult(Conflict("queue-catalog-selection-changed", state.Queue.QueueRevision));

    private static Outcome<T> SharedMediaUnavailable<T>() => new Outcome<T>.DependencyFailure("shared-media-unavailable", true);

    /// <inheritdoc />
    public Task<Outcome<PlaybackState>> HandleAsync(LoadPlaylistQueue command, CommandContext context, CancellationToken token) =>
        RunCommandAsync(command.SessionId, command, context, ct => LoadQueueAsync(command, context.Request.DirectCatalog, ct), token);

    /// <inheritdoc />
    public Task<Outcome<PlaybackState>> HandleAsync(ReturnToManualQueue command, CommandContext context, CancellationToken token) =>
        RunCommandAsync(command.SessionId, command, context, ct => RestoreManualQueueAsync(command, context.Request, ct), token);

    /// <inheritdoc />
    public Task<Outcome<PlaybackState>> HandleAsync(EditQueue command, CommandContext context, CancellationToken token) =>
        RunCommandAsync(command.SessionId, command, context, ct => EditQueueAsync(command, context, ct), token);

    /// <inheritdoc />
    public Task<Outcome<PlaybackState>> HandleAsync(SetQueueAutoSave command, CommandContext context, CancellationToken token) =>
        RunCommandAsync(command.SessionId, command, context, _ => Task.FromResult(MatchesQueueCatalog(context.Request)
            ? ToggleAutoSave(command) : Conflict("queue-catalog-selection-changed", state.Queue.QueueRevision)), token);

    /// <summary>Replays pending saves through the playlist owner when a known host becomes available.</summary>
    /// <remarks>2026-11-25: Release the playback lane before publication so FR-PLAYER-001#ac-transport can run while ac-queue-autosave awaits the host.</remarks>
    public async Task<Outcome<PlaybackState>> ReplayQueuePlaylistSavesAsync(Guid sessionId, RequestContext context, CancellationToken token)
    {
        var ready = await RunAsync(sessionId, _ => Task.FromResult<Outcome<PlaybackState>>(new Outcome<PlaybackState>.Success(state)), token)
            .ConfigureAwait(false);
        if (ready is not Outcome<PlaybackState>.Success { Value: var snapshot })
            return ready;

        try
        {
            if (context.DirectCatalog is null && playlistPublication is not null)
                await playlistPublication.ReplayAsync(sessionId, context, token).ConfigureAwait(false);
            if ((context.DirectCatalog ?? snapshot.Queue.DirectCatalog) is { } target && QueuePublication(target) is { } selected)
                await selected.ReplayAsync(sessionId, context, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return new Outcome<PlaybackState>.Cancelled(); }

        return await RunAsync(sessionId, async ct =>
        {
            await RefreshSaveStatusAsync(ct).ConfigureAwait(false);
            return new Outcome<PlaybackState>.Success(state);
        }, token).ConfigureAwait(false);
    }

    /// <summary>Loads the saved order and binds the queue to the verified playlist version and name.</summary>
    /// <remarks>2026-11-25: Include the loaded playlist name for FR-PLAYER-001#ac-queue-autosave.</remarks>
    /// <remarks>2026-11-30: Keep cached and selected shared playlist versions distinct for FR-PLAYER-001#ac-queue-autosave.</remarks>
    private async Task<Outcome<PlaybackState>> LoadQueueAsync(LoadPlaylistQueue command, DirectPeerCatalogTarget? catalog, CancellationToken token)
    {
        if (QueuePublication(catalog) is not { } publication)
            return Invalid("queue-playlists-unavailable");
        var result = await publication.ReadPlaylistAsync(command.PlaylistId, token).ConfigureAwait(false);
        if (result is not Outcome<PublishedPlaylist>.Success found)
            return CopyFailure(result);
        var playlist = found.Value;
        if (playlist.Version != new PlaylistVersion(command.PlaylistId, command.ExpectedPlaylistRevision))
            return Conflict("stale-saved-playlist", playlist.Version.Revision);
        var sameCatalog = playlistBinding?.DirectCatalog == catalog && playlistBinding?.RegisteredCatalog == playlist.RegisteredCatalog;
        if (sameCatalog && playlistBinding?.Version is { } known && known.PlaylistId == playlist.Version.PlaylistId && known.Revision > playlist.Version.Revision)
            return Conflict("stale-saved-playlist", known.Revision);
        if (string.IsNullOrWhiteSpace(playlist.Name) || playlist.Entries.IsDefault ||
            playlist.Entries.Any(entry => entry.TrackId == Guid.Empty || entry.EntryId == Guid.Empty || entry.AlbumContextId == Guid.Empty) ||
            playlist.Entries.Select(entry => entry.EntryId).Distinct().Count() != playlist.Entries.Length)
            return Invalid("invalid-cached-playlist");

        var binding = new PlaylistQueueBinding(playlist.Version, playlist.Name)
        {
            DirectCatalog = catalog, RegisteredCatalog = playlist.RegisteredCatalog,
            NativeCatalog = playlist.RegisteredCatalog is { } registered ? new(registered.LibraryId, registered.LocalCatalogId)
                : catalog is null ? recordingSources?.ActiveCatalog : null
        };
        if (sameCatalog && playlistBinding is { LastSave: { } key } prior && prior.Version == playlist.Version)
        {
            var last = await publication.Store.ReadQueueSaveAsync(key, token).ConfigureAwait(false);
            if (last is not Outcome<PendingPlaylistSave?>.Success save)
                return CopyFailure(last);
            // 2026-11-25: A receipt can arrive during the cached read for FR-PLAYER-001#ac-queue-autosave.
            if (save.Value?.Receipt is { } receipt && receipt.Revision > playlist.Version.Revision)
                return Conflict("stale-saved-playlist", receipt.Revision);
            if (save.Value?.Status == PendingPlaylistSaveStatus.Pending)
                binding = binding with { LastSave = key };
        }
        if (playlistBinding is null || !sameCatalog)
        {
            var reset = await CancelAutomaticFadeAsync(token).ConfigureAwait(false);
            if (reset is not Outcome<PlaybackState>.Success)
                return reset;
        }
        var queue = state.Queue with
        {
            QueueRevision = checked(state.Queue.QueueRevision + 1), BackingPlaylist = playlist.Version,
            BackingPlaylistName = binding.Name, DirectCatalog = catalog, NativeAlbum = null, OpticalAlbum = null,
            Entries = [.. playlist.Entries.Select(entry => new QueueEntry(entry.EntryId, entry.TrackId, entry.AlbumContextId))],
            AutoSave = sameCatalog && playlistBinding?.Version.PlaylistId == playlist.Version.PlaylistId ? state.Queue.AutoSave : initialAutoSave,
            SaveStatus = QueueSaveStatus.NotRequested, SaveReceipt = null, BatchSave = null
        };
        var next = WithQueue(queue) with { Revision = checked(state.Revision + 1) };
        var manual = playlistBinding is null && !state.Queue.IsAlbum ? state.Queue.Entries : retainedManualQueue;
        var checkpoint = MakeCheckpoint(next, binding) with { RetainedManualQueue = manual };
        var write = await publication.Store.SaveCheckpointAsync(checkpoint, checkpointRevision, token).ConfigureAwait(false);
        if (write is not Outcome<PlaybackCheckpoint>.Success saved)
            return CopyFailure(write);
        playlistBinding = binding;
        retainedManualQueue = manual;
        checkpointRevision = saved.Value.CheckpointRevision;
        state = next;
        return new Outcome<PlaybackState>.Success(state);
    }

    /// <summary>Reopens the manual queue without altering any saved playlist or starting transport.</summary>
    /// <remarks>2026-12-29: Restore the exact Manual occurrences stopped for FR-PLAYQUEUE-001#ac-mode-order and ac-checked-occurrence.</remarks>
    private async Task<Outcome<PlaybackState>> RestoreManualQueueAsync(ReturnToManualQueue command, RequestContext request, CancellationToken token)
    {
        if (!MatchesQueueCatalog(request))
            return await RejectedQueueScope().ConfigureAwait(false);
        if (command.ExpectedQueueRevision != state.Queue.QueueRevision)
            return Conflict("stale-playback-queue", state.Queue.QueueRevision);
        if (playlistBinding is null && !state.Queue.IsAlbum)
            return Success();
        if (!retainedManualQueue.IsEmpty && !MatchesManualCatalog(manualCatalog, manualCatalogUnresolved))
            return Conflict("playback-manual-catalog-unresolved", state.Queue.QueueRevision);
        var queue = state.Queue with
        {
            QueueRevision = checked(state.Queue.QueueRevision + 1), Entries = retainedManualQueue, AutoSave = false,
            BackingPlaylist = null, BackingPlaylistName = null, DirectCatalog = null, NativeAlbum = null, OpticalAlbum = null,
            SaveStatus = QueueSaveStatus.NotRequested, SaveReceipt = null, BatchSave = null
        };
        return await OpenStoppedQueueAsync(queue, [], token).ConfigureAwait(false);
    }

    /// <summary>Allows a Manual queue to resolve occurrences only in its recorded native catalog.</summary>
    /// <remarks>2026-12-29: Fence unresolved and foreign catalogs before lookup for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
    private bool MatchesManualCatalog(RecordingCatalogScope? expected, bool unresolved) =>
        !unresolved && expected == recordingSources?.ActiveCatalog;

    /// <summary>Checkpoints a manual or Album projection before publishing the new queue source.</summary>
    /// <remarks>2026-12-29: Keep queue source transitions atomic for FR-PLAYQUEUE-001#ac-mode-order.</remarks>
    private async Task<Outcome<PlaybackState>> StoreUnbackedQueueAsync(QueueSnapshot queue, ImmutableArray<QueueEntry> manual, CancellationToken token)
    {
        var next = WithQueue(queue) with { Revision = checked(state.Revision + 1) };
        if (checkpointStore is not null)
        {
            var checkpoint = MakeCheckpoint(next, null) with { RetainedManualQueue = manual };
            var saved = await checkpointStore.SaveCheckpointAsync(checkpoint, checkpointRevision, token).ConfigureAwait(false);
            if (saved is not Outcome<PlaybackCheckpoint>.Success accepted)
                return CopyFailure(saved);
            checkpointRevision = accepted.Value.CheckpointRevision;
        }
        retainedManualQueue = manual;
        playlistBinding = null;
        state = next;
        return Success();
    }

    private Outcome<PlaybackState> ToggleAutoSave(SetQueueAutoSave command)
    {
        if (playlistBinding is null)
            return Invalid("queue-has-no-playlist");
        if (command.ExpectedQueueRevision != state.Queue.QueueRevision)
            return Conflict("stale-playback-queue", state.Queue.QueueRevision);
        if (state.Queue.AutoSave != command.Enabled)
            state = state with { Revision = checked(state.Revision + 1), Queue = state.Queue with { AutoSave = command.Enabled } };
        return new Outcome<PlaybackState>.Success(state);
    }

    private async Task<Outcome<PlaybackState>> EditQueueAsync(EditQueue command, CommandContext context, CancellationToken token)
    {
        if (state.Queue.IsAlbum)
            return Conflict("queue-album-order-fixed", state.Queue.QueueRevision);
        if (!MatchesQueueCatalog(context.Request))
            return Conflict("queue-catalog-selection-changed", state.Queue.QueueRevision);
        var intent = command.Edit switch
        {
            QueueEdit.Reorder { OrderedEntryIds.IsDefault: false } reorder =>
                HashIntent(new { Kind = nameof(QueueEdit.Reorder), command.ExpectedQueueRevision, command.ExpectedPlaylistRevision, Ids = reorder.OrderedEntryIds }),
            QueueEdit.Remove { EntryIds.IsDefault: false } remove =>
                HashIntent(new { Kind = nameof(QueueEdit.Remove), command.ExpectedQueueRevision, command.ExpectedPlaylistRevision, Ids = remove.EntryIds }),
            _ => null
        };
        if (intent is null)
            return Invalid("invalid-queue-entry-edit");
        var replay = await ReplayKnownQueueSaveAsync(context, intent, token).ConfigureAwait(false);
        if (replay is not null)
            return replay;
        if (command.ExpectedQueueRevision != state.Queue.QueueRevision)
            return Conflict("stale-playback-queue", state.Queue.QueueRevision);
        if (command.ExpectedPlaylistRevision != state.Queue.BackingPlaylist?.Revision)
            return Conflict("stale-saved-playlist", state.Queue.BackingPlaylist?.Revision);
        var edited = ApplyEdit(state.Queue.Entries, command.Edit);
        if (edited.IsDefault)
            return Invalid("invalid-queue-entry-edit");
        if (edited.SequenceEqual(state.Queue.Entries))
            return new Outcome<PlaybackState>.Success(state);
        var queue = state.Queue with { QueueRevision = checked(state.Queue.QueueRevision + 1), Entries = edited };
        return await CommitQueueEditAsync(WithQueue(queue), context, intent, token).ConfigureAwait(false);
    }

    private async Task<Outcome<PlaybackState>> CommitQueueEditAsync(PlaybackState next, CommandContext context, string intent, CancellationToken token)
    {
        if (playlistBinding is not { } binding || !next.Queue.AutoSave)
            return await CommitAsync(next with { Queue = next.Queue with { SaveStatus = QueueSaveStatus.NotRequested, SaveReceipt = null, BatchSave = null } },
                false, token).ConfigureAwait(false);
        if (QueuePublication(binding.DirectCatalog) is not { } publication)
            return Invalid("queue-playlists-unavailable");
        var key = publication.Key(context);
        if (key.OperationId == Guid.Empty || key.OriginInstanceId == Guid.Empty)
            return Invalid("invalid-operation-id");

        var source = new QueuePlaylistSaveSource(next.SessionId, next.Queue.QueueRevision, intent, binding.LastSave, binding.LastSave is null);
        var operation = new PendingPlaylistSave(key, Guid.Empty, 0, binding.Version, binding.Name,
            [.. next.Queue.Entries.Select(entry => new PlaylistEntry(entry.EntryId, entry.TrackId, entry.AlbumContextId))], PendingPlaylistSaveStatus.Pending, QueueSource: source);
        var result = await publication.StageQueueSaveAsync(MakeCheckpoint(next, binding), checkpointRevision, operation, context, token)
            .ConfigureAwait(false);
        if (result is not Outcome<PlaybackCheckpoint>.Success committed)
            return CopyFailure(result);
        checkpointRevision = committed.Value.CheckpointRevision;
        playlistBinding = committed.Value.PlaylistBacking;
        var batch = playlistBinding?.StagedSave;
        state = next with { Revision = checked(state.Revision + 1), Queue = next.Queue with
            { SaveStatus = batch is null ? QueueSaveStatus.Pending : QueueSaveStatus.StagedInBatch, SaveReceipt = null, BatchSave = batch } };
        return batch is null ? await PublishPendingQueueChangesAsync(context.Request, token).ConfigureAwait(false) : new Outcome<PlaybackState>.Success(state);
    }

    private async Task<Outcome<PlaybackState>?> ReplayKnownQueueSaveAsync(CommandContext context, string intent, CancellationToken token)
    {
        if (QueuePublication(playlistBinding?.DirectCatalog) is not { } publication)
            return null;
        var key = publication.Key(context);
        var batched = await publication.ReadBatchSaveAsync(key, token).ConfigureAwait(false);
        if (batched is Outcome<LibraryBatchHandlers.StagedMutation?>.Conflict { Code: "library-batch-closed" })
        {
            var committed = await publication.ReadPublishedQueueSaveAsync(key, token).ConfigureAwait(false);
            if (committed is not Outcome<PublishedBatchQueueSave?>.Success { Value: var saved })
                return CopyFailure(committed);
            if (saved is not null)
                return saved.Source.SessionId == state.SessionId && saved.Source.IntentHash == intent
                    ? new Outcome<PlaybackState>.Success(state) : Conflict("operation-intent-mismatch", null);
        }
        if (batched is not Outcome<LibraryBatchHandlers.StagedMutation?>.Success { Value: var staged })
            return CopyFailure(batched);
        if (staged is not null)
            return staged.Change is LibraryBatchChange.Playlist { QueueSource: { } stagedSource } &&
                stagedSource.SessionId == state.SessionId && stagedSource.IntentHash == intent
                ? new Outcome<PlaybackState>.Success(state) : Conflict("operation-intent-mismatch", null);
        var known = await publication.Store.ReadQueueSaveAsync(key, token).ConfigureAwait(false);
        if (known is not Outcome<PendingPlaylistSave?>.Success read)
            return CopyFailure(known);
        if (read.Value is null)
            return null;
        return read.Value.QueueSource is { } source && source.SessionId == state.SessionId && source.IntentHash == intent
            ? await PublishPendingQueueChangesAsync(context.Request, token).ConfigureAwait(false)
            : Conflict("operation-intent-mismatch", null);
    }

    private async Task<Outcome<PlaybackState>> PublishPendingQueueChangesAsync(RequestContext context, CancellationToken token)
    {
        if (QueuePublication(playlistBinding?.DirectCatalog) is { } publication)
        {
            await publication.ReplayAsync(state.SessionId, context, token).ConfigureAwait(false);
            await RefreshSaveStatusAsync(CancellationToken.None).ConfigureAwait(false);
        }
        return new Outcome<PlaybackState>.Success(state);
    }

    private async Task RefreshSaveStatusAsync(CancellationToken token)
    {
        if (QueuePublication(playlistBinding?.DirectCatalog) is not { } publication)
            return;
        if (playlistBinding is { StagedSave: { } staged } active &&
            await RefreshBatchSaveStatusAsync(publication, active, staged, token).ConfigureAwait(false))
            return;
        if (playlistBinding is not { LastSave: { } key } binding)
            return;
        var result = await publication.Store.ReadQueueSaveAsync(key, token).ConfigureAwait(false);
        if (result is not Outcome<PendingPlaylistSave?>.Success { Value: { QueueSource: { } source } operation })
            return;
        var committedRevision = operation.Receipt?.Revision ??
            (source.ExpectedRevisionPinned ? operation.BasePlaylist?.Revision : null);
        if (committedRevision > binding.Version.Revision)
            playlistBinding = binding = binding with { Version = new(binding.Version.PlaylistId, committedRevision.Value) };
        var queue = state.Queue with { BackingPlaylist = binding.Version };
        if (queue.QueueRevision == source.QueueRevision)
        {
            var status = operation.Status switch
            {
                PendingPlaylistSaveStatus.Accepted => QueueSaveStatus.Saved,
                PendingPlaylistSaveStatus.Conflicted => QueueSaveStatus.Conflict,
                PendingPlaylistSaveStatus.Rejected => QueueSaveStatus.Failed,
                _ => QueueSaveStatus.Pending
            };
            queue = queue with { SaveStatus = status, SaveReceipt = operation.Receipt, BatchSave = null };
        }
        if (queue != state.Queue)
            state = state with { Revision = checked(state.Revision + 1), Queue = queue };
    }

    private async Task<bool> RefreshBatchSaveStatusAsync(QueuePlaylistPublication publication, PlaylistQueueBinding binding, LibraryBatchStageReceipt receipt, CancellationToken token)
    {
        var current = await publication.ReadBatchSaveAsync(receipt.OperationId, token).ConfigureAwait(false);
        if (current is Outcome<LibraryBatchHandlers.StagedMutation?>.Success
            { Value: { Change: LibraryBatchChange.Playlist { QueueSource: { } source } } } &&
            source.SessionId == state.SessionId && source.QueueRevision <= state.Queue.QueueRevision)
        {
            if (source.QueueRevision == state.Queue.QueueRevision)
                ApplyQueueSaveStatus(QueueSaveStatus.StagedInBatch, receipt);
            return true;
        }
        if (current is Outcome<LibraryBatchHandlers.StagedMutation?>.Conflict { Code: "library-batch-closed" })
        {
            var result = await publication.ReadPublishedQueueSaveAsync(receipt.OperationId, token).ConfigureAwait(false);
            if (result is not Outcome<PublishedBatchQueueSave?>.Success { Value: var committed })
                return true;
            if (committed is not null && ApplyPublishedBatchQueueSave(binding, committed))
                return true;
        }
        if (current is Outcome<LibraryBatchHandlers.StagedMutation?>.Success or Outcome<LibraryBatchHandlers.StagedMutation?>.Conflict { Code: "library-batch-closed" })
        {
            playlistBinding = binding with { StagedSave = null };
            ApplyQueueSaveStatus(QueueSaveStatus.NotRequested, null);
            return false;
        }
        return true;
    }

    /// <summary>Rebinds the queue while preserving playback order and the operation link across restart.</summary>
    /// <remarks>2026-11-24: Adopt the authoritative playlist version for FR-LIBRARY-002#ac-batch-commit and FR-PLAYER-001#ac-queue-autosave.</remarks>
    private bool ApplyPublishedBatchQueueSave(PlaylistQueueBinding binding, PublishedBatchQueueSave committed)
    {
        if (committed.Source.SessionId != state.SessionId || committed.Source.QueueRevision > state.Queue.QueueRevision ||
            committed.Version.PlaylistId != binding.Version.PlaylistId || committed.Version.Revision < binding.Version.Revision)
            return false;

        playlistBinding = binding with { Version = committed.Version, LastSave = null };
        var queue = state.Queue with { BackingPlaylist = committed.Version, BatchSave = null };
        if (queue.QueueRevision == committed.Source.QueueRevision)
        {
            queue = queue with { SaveStatus = QueueSaveStatus.Saved,
                SaveReceipt = new(Guid.Empty, committed.Version.PlaylistId, committed.Version.Revision, QueueSessionId: state.SessionId) };
        }
        if (queue != state.Queue)
            state = state with { Revision = checked(state.Revision + 1), Queue = queue };
        return true;
    }

    private void ApplyQueueSaveStatus(QueueSaveStatus status, LibraryBatchStageReceipt? receipt)
    {
        var queue = state.Queue with { SaveStatus = status, SaveReceipt = null, BatchSave = receipt };
        if (queue != state.Queue)
            state = state with { Revision = checked(state.Revision + 1), Queue = queue };
    }

    private PlaybackState WithQueue(QueueSnapshot queue) => state with
    {
        Queue = queue,
        ActiveQueueEntryId = queue.DirectCatalog == state.Queue.DirectCatalog && queue.NativeAlbum == state.Queue.NativeAlbum &&
            queue.OpticalAlbum == state.Queue.OpticalAlbum &&
            queue.Entries.Any(entry => entry.EntryId == state.ActiveQueueEntryId && entry.TrackId == state.ActiveTrackId)
            ? state.ActiveQueueEntryId : null
    };

    /// <summary>Captures queue order and durable eligibility without keeping transient playlist checks.</summary>
    /// <remarks>2026-12-29: A reopened playlist starts checked for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
    /// <remarks>2026-12-30: Store explicit Manual edits under the current catalog and retain the fenced owner for an optical checkpoint.</remarks>
    private PlaybackCheckpoint MakeCheckpoint(PlaybackState next, PlaylistQueueBinding? binding) =>
        new(next.SessionId, checked(checkpointRevision + 1), next.Queue.QueueRevision,
            binding is null ? next.Queue.Entries : [.. next.Queue.Entries.Select(entry => entry with { IsChecked = true })], next.ActiveQueueEntryId,
            next.ActiveQueueEntryId.HasValue ? next.Position : TimeSpan.Zero, next.Queue.Shuffle, next.Queue.Repeat, binding, ActivePlaybackOccurrence(next),
            next.ActiveQueueEntryId.HasValue && next.Status == TransportStatus.Playing)
        {
            RetainedManualQueue = binding is null && !next.Queue.IsAlbum ? [] : retainedManualQueue,
            ManualCatalog = binding is null && !next.Queue.IsAlbum
                ? next.Queue.Entries.IsEmpty ? null : recordingSources?.ActiveCatalog
                : manualCatalog,
            NativeAlbum = next.Queue.NativeAlbum,
            UncheckedAlbumMembers = next.Queue.UncheckedAlbumMembers,
            OpticalLayoutDigest = next.Queue.OpticalAlbum?.LayoutDigest,
            OpticalTracks = next.Queue.OpticalAlbum?.Tracks ?? [],
            UncheckedOpticalEntries = next.Queue.UncheckedOpticalEntries
        };

    private static string HashIntent<T>(T intent) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(intent)));

    private static Outcome<PlaybackState> Conflict(string code, long? actualRevision) => new Outcome<PlaybackState>.Conflict(code, actualRevision);

    private static ImmutableArray<QueueEntry> ApplyEdit(ImmutableArray<QueueEntry> entries, QueueEdit edit)
    {
        var ids = edit is QueueEdit.Reorder reorder ? reorder.OrderedEntryIds : ((QueueEdit.Remove)edit).EntryIds;
        var entriesById = entries.ToDictionary(entry => entry.EntryId);
        var chosen = ids.ToHashSet();
        if (chosen.Count != ids.Length || ids.Any(id => !entriesById.ContainsKey(id)))
            return default;
        if (edit is QueueEdit.Reorder)
            return ids.Length == entries.Length ? [.. ids.Select(id => entriesById[id])] : default;
        return ids.Length == 0 ? default : [.. entries.Where(entry => !chosen.Contains(entry.EntryId))];
    }
}
