using BeetsMan.Host.Contracts.V1;
using BeetsMan.Native.Persistence;
using LiteDB;

namespace BeetsMan.Host.Adapters.Persistence;

public sealed partial class LiteDbHostPlaylistStore
{
    /// <summary>Finds only exact applied Item deletions still owned by the pinned Host feed and scoped native reservation.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume preserves retired playlist membership without treating a missing stock row as an approved deletion.</remarks>
    private HashSet<Guid> ReadHostRetiredPlaylistReferences(Guid library, long through, NativeReplicaBaselineEntry[] live, CancellationToken token)
    {
        var present = live.Select(entry => entry.StableEntityId).ToHashSet();
        var retired = new HashSet<Guid>();
        var journal = new NativeApplyJournalStorage(database, isHost: true);
        foreach (var row in database.GetCollection<BsonDocument>("native_apply_journal").Find(Query.EQ("LibraryId", library)))
        {
            token.ThrowIfCancellationRequested();
            if (!string.Equals(Text(row, "State"), nameof(NativeApplyState.Applied), StringComparison.Ordinal) ||
                !row["AgreementId"].IsGuid || !row["OriginInstanceId"].IsGuid || !row["OperationId"].IsGuid)
                continue;
            var key = new NativeReplicaOperationKey(library, row["AgreementId"].AsGuid, row["OriginInstanceId"].AsGuid, row["OperationId"].AsGuid);
            if (journal.Read(key) is not { Failure: NativeJournalFailure.None, Value: { State: NativeApplyState.Applied,
                    Approval: { } approval, Verification: { Mutation: { } proof },
                    Checkpoint: { Route: NativeApplyRoute.HostPublication } position } } || position.Position > through ||
                approval.Intent is not { TargetKind: NativeEntityKind.Item, Before: { } before, Accepted: null } intent || intent.LocalCatalogId != library ||
                present.Contains(intent.StableEntityId) || !NativeMetadataReplicaValues.IsCatalogOnlyIntent(intent) ||
                NativeApplyJournalStorage.NativeEffectFailure(approval, new(key, approval.ApprovedIntentDigest, proof)) is not null)
                continue;
            var mapped = ReadRegisteredHostNativeMapping(library, NativeEntityKind.Item, intent.StableEntityId);
            if (mapped is { } current && current.NativeKey == before.NativeKey && current.Revision == intent.ExpectedNativeRevision + 1 &&
                string.Equals(current.IdentityDigest, before.IdentityDigest, StringComparison.Ordinal))
                retired.Add(intent.StableEntityId);
        }
        return retired;
    }
}
