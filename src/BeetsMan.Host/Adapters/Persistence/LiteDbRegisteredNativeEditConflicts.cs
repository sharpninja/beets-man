using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Native.Persistence;
using LiteDB;

namespace BeetsMan.Host.Adapters.Persistence;

public sealed partial class LiteDbHostPlaylistStore
{
    /// <summary>Reads only the original caller's held Host metadata conflict and independently observed current record.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment and ac-durable-reconciliation check the exact baseline, scope, outbox position and original approval.</remarks>
    Task<HostOutcome<RegisteredNativeEditConflictReadback>> IHostRegisteredNativeEditStore.ReadNativeEditConflictAsync(
        ReadRegisteredNativeEditConflict query, AuthenticatedHostInstance caller, CancellationToken token) =>
        ExecuteAsync<RegisteredNativeEditConflictReadback>(_ =>
        {
            if (query is not { OperationId: var operation, Position: > 0 } || operation == Guid.Empty ||
                !NativeReplicaEnrollmentProtocol.IsScopeDigest(query.OriginalApprovalDigest))
                return new HostOutcome<RegisteredNativeEditConflictReadback>.Rejected("registered-native-edit-conflict-request-invalid");
            var authority = CheckRegisteredNativeEditAccess(query.Access, caller);
            if (authority is not HostOutcome<bool>.Success)
                return authority.PropagateFailure<RegisteredNativeEditConflictReadback>();
            var access = query.Access;
            var key = new NativeReplicaOperationKey(access.Enrollment.LibraryId, access.Enrollment.AgreementId, caller.InstanceId, query.OperationId);
            var readback = new RegisteredNativeEditConflictReadback(key, access.SnapshotId, query.Position, query.OriginalApprovalDigest);
            var row = database.GetCollection<BsonDocument>("native_apply_journal").FindById(RegisteredNativeEditJournalKey(key));
            if (row is null)
                return new HostOutcome<RegisteredNativeEditConflictReadback>.Success(readback);
            if (!row[RegisteredNativeEditProof].IsDocument)
                return new HostOutcome<RegisteredNativeEditConflictReadback>.Rejected("registered-native-edit-conflict-source-mismatch", Conflict: true);
            var proof = row[RegisteredNativeEditProof].AsDocument;
            if (!proof["AuthorPosition"].IsInt64 || proof["AuthorPosition"].AsInt64 != query.Position ||
                !proof["SnapshotId"].IsGuid || proof["SnapshotId"].AsGuid != access.SnapshotId ||
                !string.Equals(Text(proof, "OriginalApprovalDigest"), query.OriginalApprovalDigest, StringComparison.Ordinal))
                return new HostOutcome<RegisteredNativeEditConflictReadback>.Rejected("registered-native-edit-conflict-source-mismatch", Conflict: true);

            var journal = new NativeApplyJournalStorage(database, isHost: true).Read(key);
            if (journal.Failure != NativeJournalFailure.None)
                return NativeJournalOutcome(journal).PropagateFailure<RegisteredNativeEditConflictReadback>();
            if (journal.Value is not { State: NativeApplyState.Conflict } held)
                return new HostOutcome<RegisteredNativeEditConflictReadback>.Success(readback);
            var conflict = RegisteredNativeEditConflict.FromJournal(held, query.Position, query.OriginalApprovalDigest);
            return conflict is null ? new HostOutcome<RegisteredNativeEditConflictReadback>.Unavailable("registered-native-edit-conflict-evidence-unavailable") :
                new HostOutcome<RegisteredNativeEditConflictReadback>.Success(readback with { Conflict = conflict });
        }, token);
}
