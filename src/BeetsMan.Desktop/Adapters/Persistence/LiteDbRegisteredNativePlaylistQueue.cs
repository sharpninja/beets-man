using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Reopens a checkpoint only against its exact Registered backed-queue owner.</summary>
    /// <remarks>2026-12-05: FR-PLAYER-001#ac-queue-autosave never treats an older legacy or other snapshot's pending operation as current.</remarks>
    internal Task<Outcome<PlaybackCheckpoint?>> ReadRegisteredPlaylistCheckpointAsync(RegisteredNativePlaylistScope scope, Guid session, CancellationToken token) =>
        WithRegisteredPlaylistOwner<PlaybackCheckpoint?>(scope, false, _ =>
        {
            var row = database.GetCollection<BsonDocument>("playback_sessions").FindById(session);
            var checkpoint = row is null ? null : ReadCheckpoint(row);
            return new Outcome<PlaybackCheckpoint?>.Success(checkpoint?.PlaylistBacking is null ||
                checkpoint.PlaylistBacking.RegisteredCatalog == scope ? checkpoint : null);
        }, token);

    internal Task<Outcome<PlaybackCheckpoint>> SaveRegisteredPlaylistCheckpointAsync(RegisteredNativePlaylistScope scope,
        PlaybackCheckpoint checkpoint, long revision, CancellationToken token) =>
        WithRegisteredPlaylistOwner(scope, false, _ => checkpoint.PlaylistBacking is null || RegisteredQueueMatches(scope, checkpoint)
            ? SaveCheckpoint(checkpoint, revision) : RegisteredPlaylistDenied<PlaybackCheckpoint>(), token);

    internal Task<Outcome<PlaybackCheckpoint>> StageRegisteredPlaylistQueueAsync(RegisteredNativePlaylistScope scope,
        PlaybackCheckpoint checkpoint, long revision, PendingPlaylistSave operation, CancellationToken token) =>
        WithRegisteredPlaylistOwner(scope, true, _ => RegisteredQueueMatches(scope, checkpoint) && operation.Key.OriginInstanceId == scope.OriginInstanceId
            ? StageQueueSave(checkpoint, revision, operation, null, scope) : RegisteredPlaylistDenied<PlaybackCheckpoint>(), token);

    internal Task<Outcome<PendingPlaylistSave?>> ReadRegisteredPlaylistQueueSaveAsync(RegisteredNativePlaylistScope scope,
        OperationKey key, CancellationToken token) =>
        WithRegisteredPlaylistOwner<PendingPlaylistSave?>(scope, false, _ => key.OriginInstanceId == scope.OriginInstanceId
            ? new Outcome<PendingPlaylistSave?>.Success(FindOperation(PendingRecords(), key, registered: scope))
            : RegisteredPlaylistDenied<PendingPlaylistSave?>(), token);

    internal Task<Outcome<ImmutableArray<PendingPlaylistSave>>> ReadPendingRegisteredPlaylistQueueAsync(RegisteredNativePlaylistScope scope,
        Guid session, CancellationToken token) =>
        WithRegisteredPlaylistOwner<ImmutableArray<PendingPlaylistSave>>(scope, false, _ =>
            new Outcome<ImmutableArray<PendingPlaylistSave>>.Success([.. ReadQueueSaves(session, null, scope)
                .Where(operation => operation.Key.OriginInstanceId == scope.OriginInstanceId)]), token);

    internal Task<Outcome<PendingPlaylistSave>> RecordRegisteredPlaylistQueueSaveAsync(RegisteredNativePlaylistScope scope,
        PendingPlaylistSave operation, CancellationToken token) =>
        WithRegisteredPlaylistOwner(scope, true, _ => operation.Key.OriginInstanceId == scope.OriginInstanceId
            ? RecordQueueSave(operation, registered: scope) : RegisteredPlaylistDenied<PendingPlaylistSave>(), token);

    internal Task<Outcome<LibraryBatchStageReceipt>> StageRegisteredPlaylistQueueBatchAsync(RegisteredNativePlaylistScope scope,
        PlaybackCheckpoint checkpoint, long revision, Func<ILibraryBatchRepository, Outcome<LibraryBatchStageReceipt>> stage, CancellationToken token) =>
        WithRegisteredPlaylistOwner(scope, true, _ => RegisteredQueueMatches(scope, checkpoint)
            ? StageQueueBatchSave(checkpoint, revision, stage, null, scope) : RegisteredPlaylistDenied<LibraryBatchStageReceipt>(), token);

    private bool RegisteredQueueMatches(RegisteredNativePlaylistScope scope, PlaybackCheckpoint checkpoint) =>
        checkpoint.PlaylistBacking is { DirectCatalog: null, RegisteredCatalog: { } owner } && owner == scope &&
        !checkpoint.Queue.IsDefault && RegisteredOccurrencesResolve(scope, [.. checkpoint.Queue.Select(entry =>
            new PlaylistEntry(entry.EntryId, entry.TrackId, entry.AlbumContextId))]);
}
