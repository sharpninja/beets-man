using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Reads a checkpoint only when it belongs to the selected verified Direct native queue.</summary>
    /// <remarks>2026-12-05: FR-PLAYER-001#ac-queue-autosave keeps the selected catalog and individual occurrences on restart.</remarks>
    internal Task<Outcome<PlaybackCheckpoint?>> ReadDirectNativeQueueCheckpointAsync(LibraryBatchScope scope, Guid session, CancellationToken token) =>
        UseDirectNativePlaylistsAsync<PlaybackCheckpoint?>(scope, false, (_, _) =>
        {
            var row = database.GetCollection<BsonDocument>("playback_sessions").FindById(session);
            var checkpoint = row is null ? null : ReadCheckpoint(row);
            return new Outcome<PlaybackCheckpoint?>.Success(checkpoint?.PlaylistBacking?.DirectCatalog == scope.NativeDirectCatalog ? checkpoint : null);
        }, token);

    internal Task<Outcome<PlaybackCheckpoint>> SaveDirectNativeQueueCheckpointAsync(LibraryBatchScope scope, PlaybackCheckpoint checkpoint,
        long expectedRevision, CancellationToken token) => UseDirectNativePlaylistsAsync(scope, false, (owner, _) =>
        NativeQueueMatches(scope, owner, checkpoint) ? SaveCheckpoint(checkpoint, expectedRevision) : NativePlaylistDenied<PlaybackCheckpoint>(), token);

    internal Task<Outcome<PlaybackCheckpoint>> StageDirectNativeQueueSaveAsync(LibraryBatchScope scope, PlaybackCheckpoint checkpoint,
        long expectedRevision, PendingPlaylistSave operation, CancellationToken token) => UseDirectNativePlaylistsAsync(scope, true, (owner, _) =>
        NativeQueueMatches(scope, owner, checkpoint) && operation.Key.OriginInstanceId == scope.OriginInstanceId
            ? StageQueueSave(checkpoint, expectedRevision, operation, scope.NativeDirectCatalog) : NativePlaylistDenied<PlaybackCheckpoint>(), token);

    internal Task<Outcome<PendingPlaylistSave?>> ReadDirectNativeQueueSaveAsync(LibraryBatchScope scope, OperationKey key,
        CancellationToken token) => UseDirectNativePlaylistsAsync<PendingPlaylistSave?>(scope, false, (_, _) =>
        key.OriginInstanceId == scope.OriginInstanceId
            ? new Outcome<PendingPlaylistSave?>.Success(FindOperation(PendingRecords(), key, scope.NativeDirectCatalog!.Value.AgreementId))
            : NativePlaylistDenied<PendingPlaylistSave?>(), token);

    internal Task<Outcome<ImmutableArray<PendingPlaylistSave>>> ReadPendingDirectNativeQueueSavesAsync(LibraryBatchScope scope, Guid session,
        CancellationToken token) => UseDirectNativePlaylistsAsync<ImmutableArray<PendingPlaylistSave>>(scope, false, (_, _) =>
        new Outcome<ImmutableArray<PendingPlaylistSave>>.Success([.. ReadQueueSaves(session, scope.NativeDirectCatalog!.Value.AgreementId)
            .Where(operation => operation.Key.OriginInstanceId == scope.OriginInstanceId)]), token);

    internal Task<Outcome<PendingPlaylistSave>> RecordDirectNativeQueueSaveAsync(LibraryBatchScope scope, PendingPlaylistSave operation,
        CancellationToken token) => UseDirectNativePlaylistsAsync(scope, false, (_, _) =>
        operation.Key.OriginInstanceId == scope.OriginInstanceId
            ? RecordQueueSave(operation, scope.NativeDirectCatalog!.Value.AgreementId) : NativePlaylistDenied<PendingPlaylistSave>(), token);

    internal Task<Outcome<LibraryBatchStageReceipt>> StageDirectNativeQueueBatchSaveAsync(LibraryBatchScope scope, PlaybackCheckpoint checkpoint,
        long expectedRevision, Func<ILibraryBatchRepository, Outcome<LibraryBatchStageReceipt>> stage, CancellationToken token) =>
        UseDirectNativePlaylistsAsync(scope, true, (owner, _) => NativeQueueMatches(scope, owner, checkpoint)
            ? StageQueueBatchSave(checkpoint, expectedRevision, stage, scope.NativeDirectCatalog)
            : NativePlaylistDenied<LibraryBatchStageReceipt>(), token);

    private bool NativeQueueMatches(LibraryBatchScope scope, SelectedDirectNativeCatalog owner, PlaybackCheckpoint checkpoint) =>
        checkpoint.PlaylistBacking?.DirectCatalog == scope.NativeDirectCatalog && !checkpoint.Queue.IsDefault &&
        NativePlaylistOccurrencesResolve(owner, [.. checkpoint.Queue.Select(entry => new PlaylistEntry(entry.EntryId, entry.TrackId, entry.AlbumContextId))]);
}
