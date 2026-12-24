using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Native.Persistence;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Reopens the independently verified local conflict and exact original Host transport placement.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation and TR-RECORDS-ARCH-001#ac-litedb-repositories binds both metadata versions to the current receiver baseline.</remarks>
    internal Task<Outcome<ImmutableArray<RegisteredNativeEditConflict>>> ReadRegisteredNativeEditConflictsAsync(RegisteredNativeEditAuthority requested,
        CancellationToken token) => OnLaneAsync<ImmutableArray<RegisteredNativeEditConflict>>(() =>
        {
            var scope = CheckRegisteredNativeEditAuthority(requested);
            if (scope is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var authority })
                return NativeBaselineFailure<RegisteredNativeEditAuthority, ImmutableArray<RegisteredNativeEditConflict>>(scope);
            var access = authority.Access;
            var enrollment = access.Enrollment;
            var results = ImmutableArray.CreateBuilder<RegisteredNativeEditConflict>();
            var journal = new NativeApplyJournalStorage(database);
            foreach (var row in PendingRecords().Find(Query.And(Query.EQ("LibraryId", enrollment.LibraryId), Query.EQ("AgreementId", enrollment.AgreementId)))
                .Where(row => RegisteredRevocationText(row, "CommandType", RegisteredNativeEditCommand) && RegisteredRevocationText(row, "State", "Admitted")))
            {
                token.ThrowIfCancellationRequested();
                if (!row["OriginInstanceId"].IsGuid || !row["OperationId"].IsGuid || !row["Payload"].IsDocument)
                    return UnavailableRegisteredNativeConflict();
                var proof = row["Payload"].AsDocument;
                if (!proof["Version"].IsInt32 || proof["Version"].AsInt32 != 1 || !NativeBaselineGuid(proof["SnapshotId"], access.SnapshotId) ||
                    !NativeBaselineGuid(proof["RecipientInstanceId"], authority.Recipient) || !proof["HostPosition"].IsInt64 ||
                    !proof["OriginalApprovalDigest"].IsString || !IsNativeDigest(proof["OriginalApprovalDigest"].AsString))
                    return UnavailableRegisteredNativeConflict();
                var key = new NativeReplicaOperationKey(enrollment.LibraryId, enrollment.AgreementId, row["OriginInstanceId"].AsGuid, row["OperationId"].AsGuid);
                var saved = journal.Read(key);
                if (saved.Failure != NativeJournalFailure.None)
                    return NativeBaselineFailure<NativeApplyRecord?, ImmutableArray<RegisteredNativeEditConflict>>(NativeJournalOutcome(saved));
                if (saved.Value is not { } existing || !RegisteredRevocationText(row, "IntentDigest", existing.Approval.ApprovedIntentDigest) ||
                    existing.Approval.Intent.LocalCatalogId != access.LocalCatalogId)
                    return UnavailableRegisteredNativeConflict();
                if (existing.State == NativeApplyState.Prepared)
                    continue;
                var conflict = RegisteredNativeEditConflict.FromJournal(existing, proof["HostPosition"].AsInt64, proof["OriginalApprovalDigest"].AsString);
                if (conflict is null || conflict.Position <= authority.Position)
                    return UnavailableRegisteredNativeConflict();
                results.Add(conflict);
            }
            foreach (var row in PendingRecords().Find(Query.And(Query.EQ("LibraryId", enrollment.LibraryId), Query.EQ("AgreementId", enrollment.AgreementId)))
                .Where(row => RegisteredRevocationText(row, "CommandType", RegisteredMetadataSuccessorCommand) && RegisteredRevocationText(row, "State", "Held")))
            {
                token.ThrowIfCancellationRequested();
                if (!row["Payload"].IsDocument || !NativeBaselineGuid(row["Payload"]["SnapshotId"], access.SnapshotId) ||
                    !NativeBaselineGuid(row["Payload"]["RecipientInstanceId"], authority.Recipient) ||
                    !NativeBaselineGuid(row["Payload"]["LocalCatalogId"], authority.Binding.LocalCatalogId) ||
                    ReadRegisteredMetadataSuccessorConflict(row) is not { } held || held.Position != authority.Position + 1)
                    return UnavailableRegisteredNativeConflict();
                results.Add(held);
            }
            return new Outcome<ImmutableArray<RegisteredNativeEditConflict>>.Success([.. results.OrderBy(conflict => conflict.Position)]);
        }, token);

    private static Outcome<ImmutableArray<RegisteredNativeEditConflict>> UnavailableRegisteredNativeConflict() =>
        new Outcome<ImmutableArray<RegisteredNativeEditConflict>>.DependencyFailure("registered-native-edit-conflict-evidence-unavailable", false);
}
