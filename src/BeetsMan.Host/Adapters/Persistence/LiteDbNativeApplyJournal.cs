using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Native.Persistence;
using LiteDB;

namespace BeetsMan.Host.Adapters.Persistence;

/// <summary>Transacts the Host's scoped native apply journal and its operation receipt.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation and TR-RECORDS-ARCH-001#ac-litedb-repositories commit independent native and file readback with the exact Host receipt.</remarks>
public sealed partial class LiteDbHostPlaylistStore
{
    private const string NativeApplyReceiptType = "NativeApply";
    private const string NativeRatingKeyCollection = "native_entity_keys";

    /// <summary>Reopens one complete approval and any durable readback or conflict on the Host store lane.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract recovers the exact scoped Host approval without resending it.</remarks>
    internal Task<HostOutcome<NativeApplyRecord?>> ReadNativeApplyAsync(NativeReplicaOperationKey key, CancellationToken token) =>
        OnLaneAsync(() => NativeJournalOutcome(new NativeApplyJournalStorage(database, isHost: true).Read(key)), token);

    /// <summary>Pins verified approval before the external native or file effect.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation binds the full immutable approval to the reusable operation identity.</remarks>
    internal Task<HostOutcome<NativeApplyRecord>> PrepareNativeApplyAsync(NativeApprovedOperation approval, CancellationToken token) =>
        ExecuteAsync(_ => NativeJournalOutcome(new NativeApplyJournalStorage(database, isHost: true).Prepare(approval,
            MatchesHostNativeApplyOwner)), token);

    /// <summary>Commits verified owning readback and the Host operation receipt in one transaction.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories and FR-LIBRARYREPLICA-001#ac-durable-reconciliation withhold acknowledgment until both durable records are committed.</remarks>
    internal Task<HostOutcome<NativeApplyRecord>> CommitNativeApplyAsync(NativeApplyVerification verified, NativeApplyCheckpoint checkpoint,
        CancellationToken token) =>
        ExecuteAsync(_ => NativeJournalOutcome(new NativeApplyJournalStorage(database, isHost: true).Commit(verified, checkpoint,
            (intent, outcome) => CommitHostNativeApplyEffects(intent, verified, checkpoint, outcome))), token);

    /// <summary>Stores observed competing effects for explicit review while leaving the Host receipt uncommitted.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation retains the approval and competing readback after an interrupted external effect.</remarks>
    internal Task<HostOutcome<NativeApplyRecord>> HoldNativeApplyConflictAsync(NativeApplyConflict conflict, CancellationToken token) =>
        ExecuteAsync(_ => NativeJournalOutcome(new NativeApplyJournalStorage(database, isHost: true).HoldConflict(conflict)), token);

    /// <summary>Checks the exact host Item or Album mapping on the owning journal transaction.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract compares the authoritative published revision and observed native key within the scoped library.</remarks>
    private bool MatchesHostNativeApplyOwner(NativeApplyIntent intent)
    {
        var kind = intent.TargetKind.ToString();
        var row = database.GetCollection<BsonDocument>(NativeRatingKeyCollection).FindById(HostNativeApplyMappingId(intent));
        if (intent.Before is not { } before)
            return row is null;
        return row is not null && row["LibraryId"].IsGuid && row["LibraryId"].AsGuid == intent.Key.LibraryId &&
            Text(row, "EntityKind") == kind && row["StableEntityId"].IsGuid && row["StableEntityId"].AsGuid == intent.StableEntityId &&
            row["NativeKey"].IsInt64 && row["NativeKey"].AsInt64 == before.NativeKey && row["PublishedRevision"].IsInt64 &&
            row["PublishedRevision"].AsInt64 == intent.ExpectedNativeRevision &&
            string.Equals(Text(row, "NativeIdentityDigest"), before.IdentityDigest, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Publishes the verified native mapping and original receipt together on the Host owner transaction.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories retains assigned native IDs and never releases a removed Item or Album reservation.</remarks>
    private string? CommitHostNativeApplyEffects(NativeApplyIntent intent, NativeApplyVerification verified, NativeApplyCheckpoint checkpoint,
        BsonDocument outcome)
    {
        if (!MatchesHostNativeApplyOwner(intent))
            return "native-apply-owner-revision-changed";

        var observed = verified.Mutation.WasRemoved ? intent.Before! : verified.Mutation.Record!;
        var mapping = WriteHostNativeApplyMapping(intent, observed);
        var keys = database.GetCollection<BsonDocument>(NativeRatingKeyCollection);
        if (intent.Before is null)
        {
            if (keys.Find(Query.EQ("NativeKey", observed.NativeKey)).Any(row => row["LibraryId"].IsGuid &&
                    row["LibraryId"].AsGuid == intent.Key.LibraryId && Text(row, "EntityKind") == observed.Kind.ToString()))
                return "native-apply-owner-key-conflict";
            keys.Insert(mapping);
        }
        else if (!keys.Update(mapping))
            return "native-apply-owner-key-conflict";

        return CommitNativeHostReceipt(verified, checkpoint, outcome) ? null : "native-apply-checkpoint-conflict";
    }

    /// <summary>Writes the exact Host C4 native key and advances its independent scoped revision.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities preserves the actual native identity from verified readback.</remarks>
    private static BsonDocument WriteHostNativeApplyMapping(NativeApplyIntent intent, NativeEntityRecord verified) => new()
    {
        ["_id"] = HostNativeApplyMappingId(intent), ["LibraryId"] = intent.Key.LibraryId,
        ["EntityKind"] = intent.TargetKind.ToString(), ["StableEntityId"] = intent.StableEntityId, ["NativeKey"] = verified.NativeKey,
        ["PublishedRevision"] = (intent.ExpectedNativeRevision ?? 0) + 1, ["NativeIdentityDigest"] = verified.IdentityDigest
    };

    /// <summary>Builds the exact scoped Native Item or Album identity in approved compound order.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities scopes the owning mapping independently of the originating operation.</remarks>
    private static BsonDocument HostNativeApplyMappingId(NativeApplyIntent intent) => new()
    {
        ["LibraryId"] = intent.Key.LibraryId, ["EntityKind"] = intent.TargetKind.ToString(), ["StableEntityId"] = intent.StableEntityId
    };

    /// <summary>Writes the exact Host receipt and its applicable publication position on the active transaction lane.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities links the verified journal outcome to the Host operation receipt.</remarks>
    private bool CommitNativeHostReceipt(NativeApplyVerification verification, NativeApplyCheckpoint checkpoint, BsonDocument outcome)
    {
        if (checkpoint.Route != NativeApplyRoute.HostPublication)
            return false;
        var key = verification.Operation;
        var receiptId = OperationId(new HostOperationKey(key.OriginInstanceId, key.OperationId));
        var receipts = database.GetCollection<BsonDocument>("operation_receipts");
        if (receipts.FindById(receiptId) is not null)
            return false;
        receipts.Insert(new BsonDocument
        {
            ["_id"] = receiptId, ["LibraryId"] = key.LibraryId, ["AgreementId"] = key.AgreementId,
            ["OriginInstanceId"] = key.OriginInstanceId, ["OperationId"] = key.OperationId,
            ["IntentFingerprint"] = verification.ApprovedIntentDigest,
            ["Receipt"] = new BsonDocument { ["Type"] = NativeApplyReceiptType, ["Version"] = 1, ["Result"] = outcome }
        });
        return true;
    }

    /// <summary>Translates detached journal results into the established Host command outcomes.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract exposes invalid input, stale ownership and damaged evidence distinctly.</remarks>
    private static HostOutcome<T> NativeJournalOutcome<T>(NativeJournalResult<T> result) => result.Failure switch
    {
        NativeJournalFailure.None => new HostOutcome<T>.Success(result.Value!),
        NativeJournalFailure.Invalid => new HostOutcome<T>.Rejected(result.Code!),
        NativeJournalFailure.Conflict => new HostOutcome<T>.Rejected(result.Code!, Conflict: true),
        _ => new HostOutcome<T>.Unavailable(result.Code!)
    };
}
