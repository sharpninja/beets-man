using System.Collections.Immutable;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Connects favorite and playback actions to the selected native replica's app-owned records.</summary>
internal sealed class DirectNativeCatalogListening(LiteDbDesktopPlaylistStore store, LibraryBatchScope scope) : ILibraryListenerRecords
{
    public Task<Outcome<FavoriteState>> ReadFavoriteAsync(LibraryRecordScope recordScope, Guid track, CancellationToken token) =>
        store.ReadDirectNativeFavoriteAsync(scope, track, token);

    public Task<Outcome<ImmutableArray<RecordedPlay>>> ReadHistoryAsync(LibraryRecordScope recordScope, int limit, CancellationToken token) =>
        store.ReadDirectNativeHistoryAsync(scope, limit, token);

    public Task<Outcome<FavoriteState>> StageFavoriteAsync(LibraryRecordScope recordScope, Guid operation, SetFavorite command, CancellationToken token) =>
        store.WriteDirectNativeFavoriteAsync(scope, operation, command, token);

    public Task<Outcome<RecordedPlay>> StagePlayAsync(LibraryRecordScope recordScope, Guid operation, RecordPlay command, CancellationToken token) =>
        store.WriteDirectNativePlayAsync(scope, operation, command, token);
}

internal sealed record NativeDirectListenerDelivery(NativeReplicaOperationKey Key, Guid SnapshotId, Guid RecipientInstanceId, Guid LocalCatalogId,
    long ApprovalRevision, string ScopeDigest, long CatalogRevision, Guid TrackId, CatalogFeedChange? Before, CatalogFeedChange Change);

public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string NativeDirectListenerWrite = "DirectNativeListenerDelivery";

    /// <summary>Reads a favorite from the exact local replica and overlays only this desktop's active batch.</summary>
    internal Task<Outcome<FavoriteState>> ReadDirectNativeFavoriteAsync(LibraryBatchScope scope, Guid track, CancellationToken token) =>
        UseDirectNativePlaylistsAsync<FavoriteState>(scope, false, (owner, _) =>
        {
            if (!NativeListenerTrackExists(owner, track))
                return NativePlaylistDenied<FavoriteState>();
            var current = NativeFavorite(scope.LibraryId, track);
            return WithBatchRepository<Outcome<FavoriteState>>(repository =>
            {
                if (repository.Read(scope).BatchId is not { } batchId)
                    return new Outcome<FavoriteState>.Success(current);
                var pending = repository.ReadEntries(scope, batchId).Select(entry => entry.Change).OfType<LibraryBatchChange.Favorite>()
                    .LastOrDefault(edit => edit.TrackId == track);
                return new Outcome<FavoriteState>.Success(pending is null ? current : current with { IsFavorite = pending.IsFavorite, PendingSync = true });
            });
        }, token);

    /// <summary>Reads recent accepted plays from the replica's own Library.</summary>
    internal Task<Outcome<ImmutableArray<RecordedPlay>>> ReadDirectNativeHistoryAsync(LibraryBatchScope scope, int limit, CancellationToken token) =>
        UseDirectNativePlaylistsAsync(scope, false, (_, _) =>
        {
            var history = CatalogProjectionTable(CatalogEntityKind.Play).Find(Query.EQ("LibraryId", scope.LibraryId))
                .Where(row => row["Kind"].AsString == nameof(CatalogEntityKind.Play) && !RecordFlag(row, "Deleted") && row["PlayedAtUtcTicks"].IsInt64)
                .Select(row => new RecordedPlay(row["_id"].AsGuid, row["TrackId"].AsGuid, new(row["PlayedAtUtcTicks"].AsInt64, TimeSpan.Zero), false))
                .OrderByDescending(play => play.PlayedAtUtc).ThenBy(play => play.PlayId).Take(limit).ToImmutableArray();
            return new Outcome<ImmutableArray<RecordedPlay>>.Success(history);
        }, token);

    /// <summary>Accepts a favorite and its exact scoped outbound edition atomically.</summary>
    internal Task<Outcome<FavoriteState>> WriteDirectNativeFavoriteAsync(LibraryBatchScope scope, Guid operation, SetFavorite command,
        CancellationToken token) => UseDirectNativePlaylistsAsync<FavoriteState>(scope, true, (owner, agreement) =>
    {
        if (!NativeListenerTrackExists(owner, command.TrackId) || operation == Guid.Empty)
            return NativePlaylistDenied<FavoriteState>();
        var id = LibraryRecordIdentity.Favorite(scope.LibraryId, command.TrackId);
        var accepted = FavoriteProjection(id, command.TrackId, command.IsFavorite);
        var key = new NativeReplicaOperationKey(scope.LibraryId, agreement.Transcript.ProposalId, owner.LocalInstanceId, operation);
        var delivery = PendingRecords().FindById(NativeListenerDeliveryId(key, accepted));
        if (delivery is not null)
        {
            var retained = ReadDirectNativeListenerDelivery(delivery, owner, agreement);
            return retained is not null && retained.Change == accepted && delivery["ExpectedRevision"].AsInt64 == command.ExpectedRevision
                ? new Outcome<FavoriteState>.Success(new(command.TrackId, command.IsFavorite, retained.CatalogRevision, false))
                : new Outcome<FavoriteState>.Conflict("native-favorite-operation-reused", null);
        }
        var current = NativeFavorite(scope.LibraryId, command.TrackId);
        if (current.Revision != command.ExpectedRevision)
            return new Outcome<FavoriteState>.Conflict("stale-local-favorite", current.Revision);
        var revision = AdvanceLocalCatalogRevision(scope.LibraryId, current.Revision);
        var stored = ApplyOwnNativeListener(owner, agreement, operation, revision, command.TrackId, accepted, command.ExpectedRevision);
        return stored is Outcome<bool>.Success ? new Outcome<FavoriteState>.Success(new(command.TrackId, command.IsFavorite, revision, false))
            : DirectCatalogFailure<bool, FavoriteState>(stored);
    }, token);

    /// <summary>Records an observed play once within the same owning library as its selected track.</summary>
    internal Task<Outcome<RecordedPlay>> WriteDirectNativePlayAsync(LibraryBatchScope scope, Guid operation, RecordPlay play, CancellationToken token) =>
        UseDirectNativePlaylistsAsync(scope, true, (owner, agreement) => RecordNativeDirectPlay(owner, agreement, operation, play), token);

    private Outcome<RecordedPlay> RecordNativeDirectPlay(SelectedDirectNativeCatalog owner, DirectPeerAgreementState agreement, Guid operation,
        RecordPlay play, bool allowNew = true)
    {
        if (operation == Guid.Empty || play.PlayId == Guid.Empty || play.PlayedAtUtc.Offset != TimeSpan.Zero ||
            play.PlayedAtUtc.UtcTicks <= 0 || !NativeListenerTrackExists(owner, play.TrackId))
            return NativePlaylistDenied<RecordedPlay>();
        var library = owner.Binding.LibraryId;
        var change = new CatalogFeedChange(CatalogEntityKind.Play, CatalogEntityOperation.Upsert, play.PlayId, new ReplicaPlay(play.TrackId, play.PlayedAtUtc));
        if (ReadNativeListenerEdition(library, change.Kind, change.RecordId) is { } before)
            return before == change ? new Outcome<RecordedPlay>.Success(new(play.PlayId, play.TrackId, play.PlayedAtUtc, false))
                : new Outcome<RecordedPlay>.Conflict("play-identity-mismatch", null);
        if (!allowNew)
            return new Outcome<RecordedPlay>.Conflict("stale-playback-checkpoint", null);
        var revision = AdvanceLocalCatalogRevision(library, 0);
        var accepted = ApplyOwnNativeListener(owner, agreement, operation, revision, play.TrackId, change, 0);
        return accepted is Outcome<bool>.Success ? new Outcome<RecordedPlay>.Success(new(play.PlayId, play.TrackId, play.PlayedAtUtc, false))
            : DirectCatalogFailure<bool, RecordedPlay>(accepted);
    }

    private FavoriteState NativeFavorite(Guid library, Guid track)
    {
        var id = LibraryRecordIdentity.Favorite(library, track);
        var row = CatalogProjectionTable(CatalogEntityKind.Favorite).FindById(id);
        return row is not null && NativeBaselineGuid(row["LibraryId"], library) && row["Kind"].AsString == nameof(CatalogEntityKind.Favorite)
            ? new(track, !RecordFlag(row, "Deleted"), row["SourceRevision"].AsInt64, false) : new(track, false, 0, false);
    }

    private bool NativeListenerTrackExists(SelectedDirectNativeCatalog owner, Guid track) =>
        NativeListenerTrackExists(owner.Binding.LibraryId, owner.Binding.LocalCatalogId, track);

    private bool NativeListenerTrackExists(Guid library, Guid localCatalog, Guid track) => track != Guid.Empty &&
        database.GetCollection<BsonDocument>(NativeEntityKeys).FindById(NativeEntityKeyId(library, NativeEntityKind.Item, track)) is { } row &&
        ReadNativeKey(row) is { } mapped && mapped.LocalCatalogId == localCatalog;

    private Outcome<bool> ApplyOwnNativeListener(SelectedDirectNativeCatalog owner, DirectPeerAgreementState agreement, Guid operation,
        long revision, Guid track, CatalogFeedChange change, long expectedRevision)
    {
        var library = owner.Binding.LibraryId;
        var key = new NativeReplicaOperationKey(library, agreement.Transcript.ProposalId, owner.LocalInstanceId, operation);
        var prior = ReadNativeListenerEdition(library, change.Kind, change.RecordId);
        if (!ApplyCatalogChange(library, revision, change) ||
            ReadNativeListenerEdition(library, change.Kind, change.RecordId) != (change.Operation == CatalogEntityOperation.Delete ? null : change))
            return new Outcome<bool>.Conflict("native-listener-ownership-readback-failed", null);
        var delivery = new NativeDirectListenerDelivery(key, owner.SnapshotId, PlaylistRecipient(owner, agreement), owner.Binding.LocalCatalogId,
            agreement.Revision, agreement.TermsDigest, revision, track, prior, change);
        var id = NativeListenerDeliveryId(key, change);
        var outbox = PendingRecords();
        if (outbox.FindById(id) is not null)
            return new Outcome<bool>.Conflict("native-listener-operation-reused", null);
        var row = new BsonDocument
        {
            ["_id"] = id, ["LibraryId"] = library, ["DirectAgreementId"] = key.AgreementId, ["OriginInstanceId"] = key.OriginInstanceId,
            ["OperationId"] = key.OperationId, ["CommandType"] = NativeDirectListenerWrite, ["State"] = "Deliverable",
            ["ExpectedRevision"] = expectedRevision, ["Payload"] = JsonSerializer.Serialize(delivery, DirectNativePlaylistJson.Default.NativeDirectListenerDelivery)
        };
        outbox.Insert(row);
        return outbox.FindById(id) is { } saved && saved.Equals(row)
            ? new Outcome<bool>.Success(true)
            : new Outcome<bool>.DependencyFailure("native-listener-delivery-readback-failed", true);
    }

    private CatalogFeedChange? ReadNativeListenerEdition(Guid library, CatalogEntityKind kind, Guid id)
    {
        var row = CatalogProjectionTable(kind).FindById(id);
        if (row is null || !NativeBaselineGuid(row["LibraryId"], library) || !RegisteredRevocationText(row, "Kind", kind.ToString()) ||
            RecordFlag(row, "Deleted") || !row["TrackId"].IsGuid)
            return null;
        return kind switch
        {
            CatalogEntityKind.Favorite => new(kind, CatalogEntityOperation.Upsert, id, new ReplicaFavorite(row["TrackId"].AsGuid)),
            CatalogEntityKind.Play when row["PlayedAtUtcTicks"].IsInt64 =>
                new(kind, CatalogEntityOperation.Upsert, id, new ReplicaPlay(row["TrackId"].AsGuid, new(row["PlayedAtUtcTicks"].AsInt64, TimeSpan.Zero))),
            _ => null
        };
    }

    private static NativeDirectListenerDelivery? ReadDirectNativeListenerDelivery(BsonDocument row, SelectedDirectNativeCatalog owner,
        DirectPeerAgreementState agreement)
    {
        if (!row["Payload"].IsString || !row["ExpectedRevision"].IsInt64 || row["ExpectedRevision"].AsInt64 < 0 ||
            !RegisteredRevocationText(row, "CommandType", NativeDirectListenerWrite) || !RegisteredRevocationText(row, "State", "Deliverable") ||
            !NativeBaselineGuid(row["LibraryId"], owner.Binding.LibraryId) || !NativeBaselineGuid(row["DirectAgreementId"], agreement.Transcript.ProposalId) ||
            !NativeBaselineGuid(row["OriginInstanceId"], owner.LocalInstanceId))
            return null;
        NativeDirectListenerDelivery? delivery;
        try { delivery = JsonSerializer.Deserialize(row["Payload"].AsString, DirectNativePlaylistJson.Default.NativeDirectListenerDelivery); }
        catch (System.Text.Json.JsonException) { return null; }
        if (delivery is not { Key: { } key, Change: { } change } || key.LibraryId != owner.Binding.LibraryId ||
            key.AgreementId != agreement.Transcript.ProposalId || key.OriginInstanceId != owner.LocalInstanceId ||
            !NativeBaselineGuid(row["OperationId"], key.OperationId) || delivery.SnapshotId != owner.SnapshotId ||
            delivery.RecipientInstanceId != PlaylistRecipient(owner, agreement) || delivery.LocalCatalogId != owner.Binding.LocalCatalogId ||
            delivery.ApprovalRevision != agreement.Revision || delivery.ScopeDigest != agreement.TermsDigest ||
            !ValidNativeListenerDelivery(delivery) ||
            !RegisteredRevocationText(row, "_id", NativeListenerDeliveryId(key, change)))
            return null;
        return delivery;
    }

    private static string NativeListenerDeliveryId(NativeReplicaOperationKey key, CatalogFeedChange change) =>
        FormattableString.Invariant($"direct-native-record/{key.LibraryId:N}/{key.AgreementId:N}/{key.OriginInstanceId:N}/{key.OperationId:N}/{(int)change.Kind}/{change.RecordId:N}");
}
