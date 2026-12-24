using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Native.Persistence;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Transacts the desktop's scoped native apply journal and owning transport checkpoint.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation and TR-RECORDS-ARCH-001#ac-litedb-repositories put the verified result and cursor in the same store transaction.</remarks>
public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Reopens the pinned approval and any verified outcome on the desktop store lane.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract retains the complete scoped approval across restarts.</remarks>
    internal Task<Outcome<NativeApplyRecord?>> ReadNativeApplyAsync(NativeReplicaOperationKey key, CancellationToken token) =>
        OnLaneAsync(() => NativeJournalOutcome(new NativeApplyJournalStorage(database).Read(key)), token);

    /// <summary>Pins the complete approved intent before the external native or file effect.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation rejects reused operation identities with altered intent.</remarks>
    internal Task<Outcome<NativeApplyRecord>> PrepareNativeApplyAsync(NativeApprovedOperation approval, CancellationToken token) =>
        OnLaneAsync(() => Transact(() => NativeJournalOutcome(new NativeApplyJournalStorage(database).Prepare(approval,
            MatchesDesktopNativeApplyOwner)), token), token);

    /// <summary>Commits verified readback and advances the exact desktop transport cursor together.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories and FR-LIBRARYREPLICA-001#ac-durable-reconciliation withhold acknowledgment until owning state and cursor commit.</remarks>
    internal Task<Outcome<NativeApplyRecord>> CommitNativeApplyAsync(NativeApplyVerification verified, NativeApplyCheckpoint checkpoint,
        CancellationToken token) =>
        OnLaneAsync(() => Transact(() => NativeJournalOutcome(new NativeApplyJournalStorage(database).Commit(verified, checkpoint,
            (intent, _) => CommitDesktopNativeApplyEffects(intent, verified.Mutation, checkpoint))), token), token);

    /// <summary>Persists the competing owning state without advancing the cursor.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation retains both versions for explicit review.</remarks>
    internal Task<Outcome<NativeApplyRecord>> HoldNativeApplyConflictAsync(NativeApplyConflict conflict, CancellationToken token) =>
        OnLaneAsync(() => Transact(() => NativeJournalOutcome(new NativeApplyJournalStorage(database).HoldConflict(conflict)), token), token);

    /// <summary>Validates the exact current native map and binding before any prepared or completed journal state is written.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract compares the owning native revision under the Desktop LiteDB transaction.</remarks>
    private bool MatchesDesktopNativeApplyOwner(NativeApplyIntent intent)
    {
        var binding = database.GetCollection<BsonDocument>(NativeLibraryBindings).FindOne(Query.EQ("LocalCatalogId", intent.LocalCatalogId));
        if (binding is null || ReadNativeBinding(binding)?.LibraryId != intent.Key.LibraryId)
            return false;
        var row = database.GetCollection<BsonDocument>(NativeEntityKeys)
            .FindById(NativeEntityKeyId(intent.Key.LibraryId, intent.TargetKind, intent.StableEntityId));
        if (intent.Before is not { } before)
            return row is null;
        return row is not null && ReadNativeKey(row) is { } mapping && mapping.LocalCatalogId == intent.LocalCatalogId &&
            mapping.NativeKey == before.NativeKey && mapping.LastObservedRevision == intent.ExpectedNativeRevision &&
            string.Equals(mapping.NativeIdentityDigest, before.IdentityDigest, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Publishes the independently verified native mapping and its transport checkpoint together.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories rolls back identity, revision and cursor on any rejected owning effect.</remarks>
    private string? CommitDesktopNativeApplyEffects(NativeApplyIntent intent, NativeMutationReadback verified, NativeApplyCheckpoint checkpoint)
        => CommitDesktopNativeApplyMapping(intent, verified, out _) ??
            (AdvanceNativeDesktopCheckpoint(intent.Key, checkpoint) ? null : "native-apply-checkpoint-conflict");

    /// <summary>Advances one exact local native mapping after independently verified ownership.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories uses one mapping owner for direct approval and inbound replica recovery.</remarks>
    private string? CommitDesktopNativeApplyMapping(NativeApplyIntent intent, NativeMutationReadback verified, out long nextRevision)
    {
        nextRevision = (intent.ExpectedNativeRevision ?? 0) + 1;
        if (!MatchesDesktopNativeApplyOwner(intent))
            return "native-apply-owner-revision-changed";

        var observed = verified.WasRemoved ? intent.Before! : verified.Record!;
        var mapping = new NativeEntityKey(intent.Key.LibraryId, intent.TargetKind, intent.StableEntityId, intent.LocalCatalogId,
            observed.NativeKey, nextRevision, observed.IdentityDigest);
        var keys = database.GetCollection<BsonDocument>(NativeEntityKeys);
        if (intent.Before is null)
        {
            if (CheckNativeMappingOwner(keys, mapping, current: null) is not null)
                return "native-apply-owner-key-conflict";
            keys.Insert(WriteNativeKey(mapping));
        }
        else if (!keys.Update(WriteNativeKey(mapping)))
            return "native-apply-owner-key-conflict";

        ClearNativeImportAudioGeneration(intent);
        return null;
    }

    /// <summary>Validates and advances the exact currently active native operation feed.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract prevents cursor adoption across recipients, snapshots or agreements.</remarks>
    private bool AdvanceNativeDesktopCheckpoint(NativeReplicaOperationKey scope, NativeApplyCheckpoint checkpoint)
    {
        if (checkpoint.Route == NativeApplyRoute.RegisteredHost)
        {
            var current = CatalogCheckpoint(scope.LibraryId);
            if (current is not null && (!current["LibraryId"].IsGuid || current["LibraryId"].AsGuid != scope.LibraryId ||
                !current["AppliedRevision"].IsInt64 || current["OriginInstanceId"].IsGuid &&
                current["OriginInstanceId"].AsGuid != checkpoint.RecipientInstanceId || current["SnapshotRequired"].IsBoolean &&
                current["SnapshotRequired"].AsBoolean))
                return false;
            if ((current?["AppliedRevision"].AsInt64 ?? 0L) != checkpoint.ExpectedPosition)
                return false;
            return SaveReplicaCheckpoint(scope.LibraryId, checkpoint.RecipientInstanceId, checkpoint.Position,
                snapshotRequired: false, current) is Outcome<ReplicationState>.Success;
        }

        if (checkpoint.Route != NativeApplyRoute.DirectPeer || checkpoint.SnapshotId is not { } snapshot)
            return false;
        var cursors = database.GetCollection<BsonDocument>("direct_peer_checkpoints");
        var key = $"{scope.AgreementId:N}:{scope.OriginInstanceId:N}";
        var cursor = cursors.FindById(key);
        if (cursor is null || !cursor["AgreementId"].IsGuid || cursor["AgreementId"].AsGuid != scope.AgreementId ||
            !cursor["OriginInstanceId"].IsGuid || cursor["OriginInstanceId"].AsGuid != scope.OriginInstanceId ||
            !cursor["LibraryId"].IsGuid || cursor["LibraryId"].AsGuid != scope.LibraryId || !cursor["ActiveSnapshotId"].IsGuid ||
            cursor["ActiveSnapshotId"].AsGuid != snapshot || !cursor["ThroughSequence"].IsInt64 ||
            cursor["ThroughSequence"].AsInt64 != checkpoint.ExpectedPosition)
            return false;
        cursor["ThroughSequence"] = checkpoint.Position;
        return cursors.Update(cursor);
    }

    /// <summary>Translates detached journal results into the established desktop command outcomes.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract distinguishes caller input, conflicts, and damaged durable state.</remarks>
    private static Outcome<T> NativeJournalOutcome<T>(NativeJournalResult<T> result) => result.Failure switch
    {
        NativeJournalFailure.None => new Outcome<T>.Success(result.Value!),
        NativeJournalFailure.Invalid => new Outcome<T>.Invalid([new(result.Code!)]),
        NativeJournalFailure.Conflict => new Outcome<T>.Conflict(result.Code!, null),
        _ => new Outcome<T>.DependencyFailure(result.Code!, false)
    };
}
