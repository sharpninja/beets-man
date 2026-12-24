using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Native.Persistence;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Records a terminal native child under the original sealed Direct review.</summary>
    /// <remarks>2026-12-06: FR-LIBRARYREPLICA-001#ac-durable-reconciliation keeps earlier local readbacks private while the original conflict is held.</remarks>
    internal Task<Outcome<bool>> HoldDirectNativeBatchChildAsync(LibraryBatchScope scope, LibraryBatchReview review, Guid operation,
        NativeEditOutboxEntry child, string code, NativeMutationReadback? observed, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<bool>(_ => HoldDirectNativeBatchChild(scope, review, operation, child, code, observed), token), token);

    private Outcome<bool> HoldDirectNativeBatchChild(LibraryBatchScope scope, LibraryBatchReview review, Guid operation,
        NativeEditOutboxEntry child, string code, NativeMutationReadback? observed)
    {
        var pending = PendingRecords();
        if (scope.NativeDirectCatalog is not { } selected || pending.FindById(NativeDirectPlaylistBatchId(scope, operation)) is not { } row ||
            !MatchesPreparedBatchReview(scope, review, operation, row) || !row["State"].IsString || row["State"].AsString != "Prepared" ||
            FindHeldNativeChild(scope, operation, child.Key.OperationId, row) is not { } stored ||
            stored.Key != child.Key || stored.Approval.ApprovedIntentDigest != child.Approval.ApprovedIntentDigest)
            return new Outcome<bool>.DependencyFailure("native-playlist-batch-hold-scope-changed", false);

        var intent = stored.Approval.Intent;
        var keys = database.GetCollection<BsonDocument>(NativeEntityKeys);
        var nativeKey = keys.FindById(NativeEntityKeyId(scope.LibraryId, intent.TargetKind, intent.StableEntityId));
        var revision = nativeKey is not null && ReadNativeKey(nativeKey) is { } mapping && mapping.LocalCatalogId == selected.LocalCatalogId
            ? mapping.LastObservedRevision : (long?)null;
        row["NativeHold"] = new BsonDocument
        {
            ["Version"] = 1, ["NativeOperationId"] = stored.Key.OperationId, ["StableEntityId"] = intent.StableEntityId,
            ["ApprovedIntentDigest"] = stored.Approval.ApprovedIntentDigest, ["Code"] = code,
            ["ExpectedRevision"] = intent.ExpectedNativeRevision is { } expected ? new BsonValue(expected) : BsonValue.Null,
            ["ObservedRevision"] = revision is { } current ? new BsonValue(current) : BsonValue.Null,
            ["ObservedNative"] = NativeApplyJournalStorage.WriteMutation(observed)
        };
        row["State"] = "Held";
        return pending.Update(row) ? new Outcome<bool>.Success(true) : new Outcome<bool>.DependencyFailure("native-playlist-batch-hold-unavailable", false);
    }

    /// <summary>Returns the held conflict on resume before opening the native worker or re-planning mutable owners.</summary>
    private Outcome<PreparedDirectNativePlaylistBatch> ReadHeldDirectNativeBatch(LibraryBatchScope scope, LibraryBatchReview review,
        Guid operation, BsonDocument row)
    {
        if (!MatchesPreparedBatchReview(scope, review, operation, row) || !row["NativeHold"].IsDocument)
            return new Outcome<PreparedDirectNativePlaylistBatch>.DependencyFailure("native-playlist-batch-hold-scope-changed", false);
        var hold = row["NativeHold"].AsDocument;
        if (!hold["Version"].IsInt32 || hold["Version"].AsInt32 != 1 || !hold["NativeOperationId"].IsGuid ||
            !hold["Code"].IsString || string.IsNullOrWhiteSpace(hold["Code"].AsString) ||
            FindHeldNativeChild(scope, operation, hold["NativeOperationId"].AsGuid, row) is not { } child ||
            !NativeBaselineGuid(hold["StableEntityId"], child.Approval.Intent.StableEntityId) || !hold["ApprovedIntentDigest"].IsString ||
            !string.Equals(hold["ApprovedIntentDigest"].AsString, child.Approval.ApprovedIntentDigest, StringComparison.Ordinal))
            return new Outcome<PreparedDirectNativePlaylistBatch>.DependencyFailure("native-playlist-batch-hold-invalid", false);
        return new Outcome<PreparedDirectNativePlaylistBatch>.DependencyFailure(hold["Code"].AsString, false);
    }

    private bool MatchesPreparedBatchReview(LibraryBatchScope scope, LibraryBatchReview review, Guid operation, BsonDocument row)
    {
        if (scope.NativeDirectCatalog is not { } selected || review.ReviewId is not { } reviewId || review.Entries.IsDefaultOrEmpty ||
            !row["CommandType"].IsString || row["CommandType"].AsString != NativeDirectPlaylistBatchCommand || !row["Payload"].IsDocument ||
            !NativeBaselineGuid(row["LibraryId"], scope.LibraryId) || !NativeBaselineGuid(row["DirectAgreementId"], selected.AgreementId) ||
            !NativeBaselineGuid(row["OriginInstanceId"], scope.OriginInstanceId) || !NativeBaselineGuid(row["OperationId"], operation))
            return false;

        var payload = row["Payload"].AsDocument;
        return NativeBaselineGuid(payload["LocalCatalogId"], selected.LocalCatalogId) && NativeBaselineGuid(payload["BatchId"], review.Version.BatchId) &&
            payload["BatchRevision"].IsInt64 && payload["BatchRevision"].AsInt64 == review.Version.Revision &&
            NativeBaselineGuid(payload["ReviewId"], reviewId) && payload["ReviewDigest"].IsString &&
            string.Equals(payload["ReviewDigest"].AsString, NativeDirectReviewDigest(review.Entries), StringComparison.Ordinal) &&
            WithBatchRepository(repository => NativeSealMatches(repository.Read(scope), review.Version, reviewId, operation));
    }

    private NativeEditOutboxEntry? FindHeldNativeChild(LibraryBatchScope scope, Guid operation, Guid childOperation, BsonDocument batch)
    {
        if (scope.NativeDirectCatalog is not { } selected || childOperation == Guid.Empty) return null;
        var key = new NativeEditOutboxKey(scope.LibraryId, scope.OriginInstanceId, childOperation);
        var outbox = database.GetCollection<BsonDocument>(NativeEditOutboxCollection);
        if (outbox.FindById(NativeOutboxId(key)) is not { } row) return null;
        var child = ReadNativeOutboxEntry(row);
        var payload = batch["Payload"].AsDocument;
        return child.AcceptedNativeRevision is null && child.ApprovalOperationId == operation &&
            child.Approval.Intent.LocalCatalogId == selected.LocalCatalogId && child.Approval.Intent.Key.AgreementId == selected.AgreementId &&
            NativeBaselineGuid(payload["BatchId"], child.BatchId) && NativeBaselineGuid(payload["ReviewId"], child.ReviewId) ? child : null;
    }
}
