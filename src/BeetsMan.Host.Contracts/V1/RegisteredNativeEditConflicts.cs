using System.Text.Json.Serialization;

namespace BeetsMan.Host.Contracts.V1;

/// <summary>Captures the exact held conflict and both metadata versions verified by the affected native owner.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation binds conflict review to its persisted baseline, positions and approval digests.</remarks>
public sealed record RegisteredNativeEditConflict(Guid ConflictId, Guid StableEntityId, NativeEntityKind EntityKind, long Position,
    string OriginalApprovalDigest, string OwningApprovalDigest, NativeEntityRecord? Before, NativeEntityRecord? Approved,
    NativeMutationReadback ObservedNative, long? ExpectedNativeRevision, long? ObservedNativeRevision)
{
    /// <summary>Creates the review value only from a valid retained native journal conflict and original source coordinates.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract never derives competing metadata from the author's expected result.</remarks>
    public static RegisteredNativeEditConflict? FromJournal(NativeApplyRecord record, long position, string originalApprovalDigest)
    {
        if (record is not { State: NativeApplyState.Conflict, Approval: { Intent: { } intent } approval,
            Conflict: { ObservedNative: { } actual } conflict } || conflict.Operation != intent.Key ||
            !string.Equals(conflict.ApprovedIntentDigest, approval.ApprovedIntentDigest, StringComparison.Ordinal) ||
            actual.Kind != intent.TargetKind || !NativeReplicaEnrollmentProtocol.IsScopeDigest(originalApprovalDigest) || position <= 0)
            return null;
        return new(conflict.ConflictId, intent.StableEntityId, intent.TargetKind, position, originalApprovalDigest, approval.ApprovedIntentDigest,
            intent.Before, intent.Accepted, actual, conflict.ExpectedNativeRevision, conflict.ObservedNativeRevision);
    }
}

/// <summary>Requests the verified Host conflict for one exact originating operation and approved baseline.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment refuses another author's approval, regardless of known operation ID.</remarks>
public sealed record ReadRegisteredNativeEditConflict(RegisteredNativeEditAccess Access, Guid OperationId, long Position, string OriginalApprovalDigest);

/// <summary>Returns the exact authorized reviewed conflict, or its verified absence, for one authored operation.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation preserves independent readback without changing author outbox or receiver progress.</remarks>
public sealed record RegisteredNativeEditConflictReadback(NativeReplicaOperationKey Operation, Guid SnapshotId, long Position, string OriginalApprovalDigest,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RegisteredNativeEditConflict? Conflict = null);

