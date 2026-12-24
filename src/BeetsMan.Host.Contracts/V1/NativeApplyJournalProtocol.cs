namespace BeetsMan.Host.Contracts.V1;

/// <summary>Identifies the state of one pinned native approval.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation preserves pending intents, verified effects and competing effects across restart.</remarks>
public enum NativeApplyState { Prepared, Applied, Conflict, Resolved, Superseded }

/// <summary>Identifies the owner of the progress committed with a verified result.</summary>
/// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract distinguishes registered-host delivery, Direct receipts and host publication.</remarks>
public enum NativeApplyRoute { RegisteredHost = 1, DirectPeer = 2, HostPublication = 3, RegisteredLocalSettlement = 4 }

/// <summary>Contains readback of the exact approved file from its owning endpoint.</summary>
/// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract verifies file identity, path, digest, size and the operation that produced the effect.</remarks>
public sealed record NativeApplyFileVerification(NativeReplicaOperationKey? Operation, Guid FileId, string RelativePath, string Sha256, long Size);

/// <summary>Carries native and applicable file readback attributed to the pinned approval.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation retains assigned native keys and checks both owning effects before acknowledging.</remarks>
public sealed record NativeApplyVerification(NativeReplicaOperationKey Operation, string ApprovedIntentDigest,
    NativeMutationReadback Mutation, NativeApplyFileVerification? File = null);

/// <summary>Pins the expected and verified transport positions, independently of the native database revision.</summary>
/// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories commits the correct route's progress with the verified result.</remarks>
public sealed record NativeApplyCheckpoint(NativeApplyRoute Route, Guid RecipientInstanceId, Guid? SnapshotId, long ExpectedPosition, long Position);

/// <summary>Preserves independently observed competing state with the durable approval.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation keeps ambiguous outcomes available for explicit conflict review.</remarks>
public sealed record NativeApplyConflict(NativeReplicaOperationKey Operation, Guid ConflictId, string ApprovedIntentDigest,
    NativeReplicaOperationKey? CompetingOperation, NativeMutationReadback? ObservedNative, NativeApplyFileVerification? ObservedFile,
    long? ExpectedNativeRevision = null, long? ObservedNativeRevision = null);

/// <summary>Returns the detached approved operation, persisted state and any verified or competing result.</summary>
/// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract exposes the exact journal state used by restart recovery.</remarks>
public sealed record NativeApplyRecord(NativeApprovedOperation Approval, NativeApplyState State,
    NativeApplyVerification? Verification = null, NativeApplyCheckpoint? Checkpoint = null, NativeApplyConflict? Conflict = null,
    NativeReplicaOperationKey? ResolutionOperation = null);
