using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Atomically persists queue edits and their pending playlist publications.</summary>
/// <remarks>2026-11-24: Bind the shared playback and operation collections for FR-PLAYER-001#ac-queue-autosave and FR-RECORDS-001#ac-offline.</remarks>
public sealed partial class LiteDbDesktopPlaylistStore : IQueuePlaylistSaveStore
{
    /// <inheritdoc />
    public Task<Outcome<PlaybackCheckpoint>> StageQueueSaveAsync(PlaybackCheckpoint checkpoint, long expectedRevision,
        PendingPlaylistSave operation, CancellationToken cancellationToken) => OnLaneAsync(() =>
        Transact(() => StageQueueSave(checkpoint, expectedRevision, operation, null), cancellationToken), cancellationToken);

    /// <summary>Stages the selected queue edit and its scoped publication together.</summary>
    /// <remarks>2026-11-30: Fence direct queue writes for FR-PLAYER-001#ac-queue-autosave.</remarks>
    internal Task<Outcome<PlaybackCheckpoint>> StageDirectQueueSaveAsync(DirectPeerCatalogTarget target, PlaybackCheckpoint checkpoint,
        long expectedRevision, PendingPlaylistSave operation, CancellationToken token) => InDirectCatalogAsync(target, true,
        (_, _, _) => StageQueueSave(checkpoint, expectedRevision, operation, target), token, CatalogEntityKind.Playlist);

    /// <summary>Stores the checkpoint and original ordered queue save in the same transaction.</summary>
    /// <remarks>2026-11-30: Scope operation and predecessor keys for FR-PLAYER-001#ac-queue-autosave.</remarks>
    private Outcome<PlaybackCheckpoint> StageQueueSave(PlaybackCheckpoint checkpoint, long expectedRevision, PendingPlaylistSave operation,
        DirectPeerCatalogTarget? directCatalog, RegisteredNativePlaylistScope? registered = null)
    {
        if (operation.QueueSource is not { } source || operation.BasePlaylist is not { } playlist ||
            source.SessionId != checkpoint.SessionId || source.QueueRevision != checkpoint.QueueRevision ||
            checkpoint.PlaylistBacking is not { } binding || binding.DirectCatalog != directCatalog || binding.RegisteredCatalog != registered || binding.Version != playlist || binding.Name != operation.Name ||
            binding.LastSave != operation.Key || operation.Status != PendingPlaylistSaveStatus.Pending ||
            operation.DraftId != Guid.Empty || operation.Key.OriginInstanceId == Guid.Empty || operation.Key.OperationId == Guid.Empty ||
            source.ExpectedRevisionPinned != (source.Predecessor is null) || !Corresponds(checkpoint.Queue, operation.Entries))
            return new Outcome<PlaybackCheckpoint>.Invalid([new("invalid-queue-save-intent")]);

        var operations = PendingRecords();
        var agreement = directCatalog?.AgreementId;
        if (operations.FindById(PlaylistOperationKey(operation.Key, agreement, registered)) is not null)
            return new Outcome<PlaybackCheckpoint>.Conflict("operation-intent-mismatch", null);
        if (source.Predecessor is { } key)
        {
            var prior = FindOperation(operations, key, agreement, registered);
            if (prior?.QueueSource is not { } from || from.SessionId != source.SessionId ||
                from.QueueRevision >= source.QueueRevision || prior.BasePlaylist?.PlaylistId != playlist.PlaylistId)
                return new Outcome<PlaybackCheckpoint>.Conflict("invalid-queue-save-predecessor", null);
        }

        var stored = SaveCheckpoint(checkpoint, expectedRevision);
        if (stored is Outcome<PlaybackCheckpoint>.Success)
            operations.Insert(WriteOperation(operation, agreement, registered));
        return stored;
    }

    /// <inheritdoc />
    public Task<Outcome<PendingPlaylistSave?>> ReadQueueSaveAsync(OperationKey key, CancellationToken cancellationToken) =>
        OnLaneAsync(() => new Outcome<PendingPlaylistSave?>.Success(FindOperation(PendingRecords(), key)), cancellationToken);

    /// <summary>Finds a queue receipt only in the selected agreement namespace.</summary>
    /// <remarks>2026-11-30: Restore exact shared receipts for FR-PLAYER-001#ac-queue-autosave.</remarks>
    internal Task<Outcome<PendingPlaylistSave?>> ReadDirectQueueSaveAsync(DirectPeerCatalogTarget target, OperationKey key, CancellationToken token) =>
        InDirectCatalogAsync<PendingPlaylistSave?>(target, false, (_, _, _) =>
            new Outcome<PendingPlaylistSave?>.Success(FindOperation(PendingRecords(), key, target.AgreementId)), token, CatalogEntityKind.Playlist);

    /// <inheritdoc />
    public Task<Outcome<ImmutableArray<PendingPlaylistSave>>> ReadPendingQueueSavesAsync(Guid sessionId, CancellationToken cancellationToken) =>
        OnLaneAsync(() => new Outcome<ImmutableArray<PendingPlaylistSave>>.Success(ReadQueueSaves(sessionId, null)), cancellationToken);

    /// <summary>Lists only queue operations belonging to the selected shared playlist owner.</summary>
    /// <remarks>2026-11-30: Recover pending queue saves by their original agreement for FR-RECORDS-001#ac-offline.</remarks>
    internal Task<Outcome<ImmutableArray<PendingPlaylistSave>>> ReadPendingDirectQueueSavesAsync(DirectPeerCatalogTarget target, Guid sessionId, CancellationToken token) =>
        InDirectCatalogAsync<ImmutableArray<PendingPlaylistSave>>(target, false, (_, _, _) =>
            new Outcome<ImmutableArray<PendingPlaylistSave>>.Success(ReadQueueSaves(sessionId, target.AgreementId)), token, CatalogEntityKind.Playlist);

    private ImmutableArray<PendingPlaylistSave> ReadQueueSaves(Guid session, Guid? agreement, RegisteredNativePlaylistScope? registered = null) =>
        [.. PendingRecords().Find(Query.EQ("QueueSessionId", session)).Where(row =>
            row["State"].AsString == nameof(PendingPlaylistSaveStatus.Pending) && IsPlaylistAgreement(row, agreement, registered))
            .Select(ReadOperation).OrderBy(operation => operation.QueueSource!.QueueRevision)];

    /// <inheritdoc />
    public Task<Outcome<PendingPlaylistSave>> RecordQueueSaveAsync(PendingPlaylistSave operation, CancellationToken cancellationToken) =>
        OnLaneAsync(() => Transact(() => RecordQueueSave(operation), cancellationToken), cancellationToken);

    /// <summary>Records the result or pins the predecessor revision in the selected queue journal.</summary>
    /// <remarks>2026-11-30: Preserve direct queue intent through recovery for FR-RECORDS-001#ac-offline.</remarks>
    internal Task<Outcome<PendingPlaylistSave>> RecordDirectQueueSaveAsync(DirectPeerCatalogTarget target, PendingPlaylistSave operation, CancellationToken token) =>
        InDirectCatalogAsync(target, false, (_, _, _) => RecordQueueSave(operation, target.AgreementId), token, CatalogEntityKind.Playlist);

    /// <summary>Records a queue save result or replays the exact accepted standalone result.</summary>
    /// <remarks>2026-11-30: Share the queue receipt transaction with standalone commits for FR-PLAYER-001#ac-queue-autosave.</remarks>
    private Outcome<PendingPlaylistSave> RecordQueueSave(PendingPlaylistSave operation, Guid? agreement = null, RegisteredNativePlaylistScope? registered = null)
    {
        var operations = database.GetCollection<BsonDocument>("pending_operations");
        if (FindOperation(operations, operation.Key, agreement, registered) is not { } current || current.QueueSource is not { } source ||
            operation.QueueSource is not { } next ||
            next with { ExpectedRevisionPinned = source.ExpectedRevisionPinned } != source ||
            current.Name != operation.Name || !current.Entries.SequenceEqual(operation.Entries) ||
            current.BasePlaylist?.PlaylistId != operation.BasePlaylist?.PlaylistId)
            return new Outcome<PendingPlaylistSave>.Conflict("queue-save-intent-changed", null);

        if (current.Status != PendingPlaylistSaveStatus.Pending)
            return (standalone || agreement is not null || registered is not null) && current.Status == PendingPlaylistSaveStatus.Accepted && operation.Status == current.Status &&
                current.Receipt == operation.Receipt && source == next && current.BasePlaylist == operation.BasePlaylist
                ? new Outcome<PendingPlaylistSave>.Success(current)
                : new Outcome<PendingPlaylistSave>.Conflict("queue-save-intent-changed", null);

        if (source.ExpectedRevisionPinned &&
            (!next.ExpectedRevisionPinned || current.BasePlaylist != operation.BasePlaylist))
            return new Outcome<PendingPlaylistSave>.Conflict("queue-save-revision-changed", null);
        if (!source.ExpectedRevisionPinned && next.ExpectedRevisionPinned)
        {
            var prior = source.Predecessor is { } key ? FindOperation(operations, key, agreement, registered) : null;
            if (prior?.Receipt is not { } published || operation.BasePlaylist != new PlaylistVersion(published.PlaylistId, published.Revision))
                return new Outcome<PendingPlaylistSave>.Conflict("queue-save-predecessor-unresolved", null);
        }

        if (operation.Status == PendingPlaylistSaveStatus.Accepted &&
            (!next.ExpectedRevisionPinned || operation.Receipt is not { } receipt || operation.BasePlaylist is not { } playlist ||
            receipt.QueueSessionId != next.SessionId || receipt.PlaylistId != playlist.PlaylistId || receipt.Revision <= playlist.Revision))
            return new Outcome<PendingPlaylistSave>.Invalid([new("invalid-queue-save-receipt")]);

        return operations.Update(WriteOperation(operation, agreement, registered))
            ? new Outcome<PendingPlaylistSave>.Success(operation)
            : new Outcome<PendingPlaylistSave>.Conflict("queue-save-intent-changed", null);
    }

    private static PendingPlaylistSave? FindOperation(ILiteCollection<BsonDocument> operations, OperationKey key, Guid? agreement = null,
        RegisteredNativePlaylistScope? registered = null) =>
        operations.FindById(PlaylistOperationKey(key, agreement, registered)) is { } row && row["QueueSessionId"].IsGuid &&
            IsPlaylistAgreement(row, agreement, registered) ? ReadOperation(row) : null;

    private static bool Corresponds(ImmutableArray<QueueEntry> queue, ImmutableArray<PlaylistEntry> playlist) =>
        !queue.IsDefault && !playlist.IsDefault && queue.Length == playlist.Length &&
        queue.Zip(playlist).All(pair => pair.First.EntryId == pair.Second.EntryId && pair.First.TrackId == pair.Second.TrackId &&
            pair.First.AlbumContextId == pair.Second.AlbumContextId);
}
