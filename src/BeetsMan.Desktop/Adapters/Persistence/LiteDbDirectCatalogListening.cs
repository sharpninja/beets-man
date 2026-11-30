using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Connects the normal listener commands to their selected direct library.</summary>
/// <remarks>2026-11-30: Publish reverse listener records without using the primary catalog for FR-PEERSYNC-001#ac-committed-records.</remarks>
internal sealed class DirectCatalogListening(LiteDbDesktopPlaylistStore store, DirectPeerCatalogTarget target) : ILibraryListenerRecords
{
    /// <inheritdoc />
    public Task<Outcome<FavoriteState>> ReadFavoriteAsync(LibraryRecordScope scope, Guid track, CancellationToken token) =>
        store.ReadDirectFavoriteAsync(target, BatchScope(scope), track, token);

    /// <inheritdoc />
    public Task<Outcome<ImmutableArray<RecordedPlay>>> ReadHistoryAsync(LibraryRecordScope scope, int limit, CancellationToken token) =>
        store.ReadDirectHistoryAsync(target, limit, token);

    /// <inheritdoc />
    public Task<Outcome<FavoriteState>> StageFavoriteAsync(LibraryRecordScope scope, Guid operation, SetFavorite command, CancellationToken token) =>
        store.WriteDirectFavoriteAsync(target, BatchScope(scope), operation, command, token);

    /// <inheritdoc />
    public Task<Outcome<RecordedPlay>> StagePlayAsync(LibraryRecordScope scope, Guid operation, RecordPlay command, CancellationToken token) =>
        store.WriteDirectPlayAsync(target, BatchScope(scope), operation, command, token);

    private static LibraryBatchScope BatchScope(LibraryRecordScope scope) => new(scope.LibraryId, scope.OriginInstanceId) { IsDirectPeer = true };
}

public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string SharedFavoriteWrite = "SetDirectPeerFavorite";
    private const string SharedPlayWrite = "RecordDirectPeerPlay";

    /// <summary>Reads the current shared favorite under the originating desktop's private overlay.</summary>
    /// <remarks>2026-11-30: Keep reversible favorite edits in the selected batch for FR-LIBRARY-002#ac-batch-local.</remarks>
    internal Task<Outcome<FavoriteState>> ReadDirectFavoriteAsync(DirectPeerCatalogTarget target, LibraryBatchScope scope, Guid track, CancellationToken token) =>
        InDirectCatalogAsync<FavoriteState>(target, false, (repository, _, progress) =>
        {
            var manifest = progress.Manifest!;
            var record = DirectPeerRecordJournal.ReadSelectedRecordInTransaction(repository, manifest, DirectFavoriteKey(manifest, track));
            return WithBatchRepository<Outcome<FavoriteState>>(batch =>
            {
                var current = new FavoriteState(track, record.Change?.Entity is ReplicaFavorite, DirectFavoriteRevision(record), false);
                if (batch.Read(scope).BatchId is not { } batchId)
                    return new Outcome<FavoriteState>.Success(current);
                var local = batch.ReadEntries(scope, batchId).Select(entry => entry.Change).OfType<LibraryBatchChange.Favorite>()
                    .LastOrDefault(change => change.TrackId == track);
                return new Outcome<FavoriteState>.Success(local is null ? current : current with { IsFavorite = local.IsFavorite, PendingSync = true });
            });
        }, token, CatalogEntityKind.Favorite);

    /// <summary>Commits favorite presence or removal and its exact result in the selected library.</summary>
    /// <remarks>2026-11-30: Publish the agreement's canonical favorite ID, with the same existing receipt fields for FR-PEERSYNC-001#ac-committed-records.</remarks>
    internal Task<Outcome<FavoriteState>> WriteDirectFavoriteAsync(DirectPeerCatalogTarget target, LibraryBatchScope scope, Guid operation,
        SetFavorite command, CancellationToken token) => InDirectCatalogAsync<FavoriteState>(target, true, (repository, local, progress) =>
    {
        var operations = PendingRecords();
        var intent = JsonSerializer.Serialize(new { target, command });
        if (operations.FindById(OperationId(new(scope.OriginInstanceId, operation))) is { } prior)
            return ReadRatingReceipt<FavoriteState>(prior, scope, SharedFavoriteWrite, intent);
        var manifest = progress.Manifest!;
        var key = DirectFavoriteKey(manifest, command.TrackId);
        var current = DirectPeerRecordJournal.ReadSelectedRecordInTransaction(repository, manifest, key);
        var revision = DirectFavoriteRevision(current);
        if (revision != command.ExpectedRevision)
            return new Outcome<FavoriteState>.Conflict("stale-local-favorite", revision);
        if (current.HasConflict)
            return new Outcome<FavoriteState>.Conflict("direct-peer-record-review-required", revision);
        var change = FavoriteProjection(key.RecordId, command.TrackId, command.IsFavorite);
        var appended = DirectPeerRecordJournal.AppendInTransaction(repository, target.AgreementId, local, operation, change);
        if (appended is not Outcome<DirectPeerRecordOperation>.Success)
            return DirectCatalogFailure<DirectPeerRecordOperation, FavoriteState>(appended);
        var accepted = new FavoriteState(command.TrackId, command.IsFavorite, checked(current.Revision + 1), false);
        SaveRatingReceipt(operations, scope, operation, SharedFavoriteWrite, intent, accepted);
        return new Outcome<FavoriteState>.Success(accepted);
    }, token, CatalogEntityKind.Favorite);

    /// <summary>Records an exact shared play once for its stable playback occurrence ID.</summary>
    /// <remarks>2026-11-30: A replay with a new command key retains the accepted play for FR-RECORDS-001#ac-offline.</remarks>
    internal Task<Outcome<RecordedPlay>> WriteDirectPlayAsync(DirectPeerCatalogTarget target, LibraryBatchScope scope, Guid operation,
        RecordPlay command, CancellationToken token) => InDirectCatalogAsync(target, true,
        (repository, local, progress) => RecordDirectPlay(repository, local, progress, target, scope, operation, command), token, CatalogEntityKind.Play);

    /// <summary>Appends and receipts an observed play within the caller's direct record transaction.</summary>
    /// <remarks>2026-11-30: Share the play write between explicit listening events and the checkpoint for FR-RECORDS-001#ac-offline.</remarks>
    private Outcome<RecordedPlay> RecordDirectPlay(IDirectPeerRecordRepository repository, DirectPeerPublicIdentity local,
        DirectPeerBaselineProgress progress, DirectPeerCatalogTarget target, LibraryBatchScope scope, Guid operation, RecordPlay command)
    {
        var operations = PendingRecords();
        var intent = JsonSerializer.Serialize(new { target, command });
        if (operations.FindById(OperationId(new(scope.OriginInstanceId, operation))) is { } prior)
            return ReadRatingReceipt<RecordedPlay>(prior, scope, SharedPlayWrite, intent);
        var key = new DirectPeerRecordKey(CatalogEntityKind.Play, command.PlayId);
        var current = DirectPeerRecordJournal.ReadSelectedRecordInTransaction(repository, progress.Manifest!, key);
        var play = new ReplicaPlay(command.TrackId, command.PlayedAtUtc);
        if (current.HasConflict || current.Change is not null && current.Change.Entity != play)
            return new Outcome<RecordedPlay>.Conflict("play-identity-mismatch", null);
        if (current.Change is null)
        {
            var change = new CatalogFeedChange(key.Kind, CatalogEntityOperation.Upsert, key.RecordId, play);
            var appended = DirectPeerRecordJournal.AppendInTransaction(repository, target.AgreementId, local, operation, change);
            if (appended is not Outcome<DirectPeerRecordOperation>.Success)
                return DirectCatalogFailure<DirectPeerRecordOperation, RecordedPlay>(appended);
        }
        var accepted = new RecordedPlay(command.PlayId, command.TrackId, command.PlayedAtUtc, false);
        SaveRatingReceipt(operations, scope, operation, SharedPlayWrite, intent, accepted);
        return new Outcome<RecordedPlay>.Success(accepted);
    }

    /// <summary>Reads recent shared history across the activated baseline and committed listener editions.</summary>
    /// <remarks>2026-11-30: Return one effective play per stable ID in the selected catalog for FR-PEERSYNC-001#ac-committed-records.</remarks>
    internal Task<Outcome<ImmutableArray<RecordedPlay>>> ReadDirectHistoryAsync(DirectPeerCatalogTarget target, int limit, CancellationToken token) =>
        InDirectCatalogAsync<ImmutableArray<RecordedPlay>>(target, false, (repository, _, progress) =>
        {
            var manifest = progress.Manifest!;
            var keys = repository.ListBaselineOffsets(manifest).Keys.Union(repository.ListModifiedRecords(manifest))
                .Where(key => key.Kind == CatalogEntityKind.Play);
            var plays = new List<RecordedPlay>();
            foreach (var key in keys)
            {
                token.ThrowIfCancellationRequested();
                var current = DirectPeerRecordJournal.ReadSelectedRecordInTransaction(repository, manifest, key);
                if (current.Change?.Entity is ReplicaPlay play)
                    plays.Add(new(key.RecordId, play.TrackId, play.PlayedAtUtc, false));
            }
            return new Outcome<ImmutableArray<RecordedPlay>>.Success([.. plays.OrderByDescending(play => play.PlayedAtUtc).ThenBy(play => play.PlayId).Take(limit)]);
        }, token, CatalogEntityKind.Play);

    private static DirectPeerRecordKey DirectFavoriteKey(DirectPeerBaselineManifest manifest, Guid track) =>
        new(CatalogEntityKind.Favorite, LibraryRecordIdentity.Favorite(manifest.LibraryId, track));

    private static long DirectFavoriteRevision(DirectPeerSelectedRecord record) => record is { Revision: 1, Change: null } ? 0 : record.Revision;
}
