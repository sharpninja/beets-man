using System.Collections.Immutable;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Host.Application;

/// <summary>Retains the immutable receipt for one private baseline snapshot and its exact verified byte ranges.</summary>
internal sealed record HostNativeBaselinePin(NativeReplicaOperationKey Scope, Guid RecipientInstanceId, long AgreementRevision,
    string ScopeDigest, long StartingCheckpoint, long Length, string Digest, ImmutableArray<string> RangeDigests);

/// <summary>Retains the authorized source scope and starting feed position before the external catalog read.</summary>
internal sealed record HostNativeBaselineFence(NativeReplicaEnrollmentSnapshot Enrollment, long StartingCheckpoint);

/// <summary>Owns Registered Host baseline authorization, native mappings, accepted listener state and durable snapshot receipts.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume rechecks the same approval and checkpoint on the Host storage lane.</remarks>
internal interface IHostNativeReplicaBaselineStore
{
    Task<HostOutcome<HostNativeBaselinePin?>> ReadNativeBaselinePinAsync(NativeReplicaEnrollmentAccess access, Guid snapshotId,
        AuthenticatedHostInstance caller, CancellationToken token);
    Task<HostOutcome<HostNativeBaselineFence>> ReadNativeBaselineFenceAsync(NativeReplicaEnrollmentAccess access,
        AuthenticatedHostInstance caller, CancellationToken token);
    Task<HostOutcome<NativeReplicaBaselineManifest>> CaptureNativeBaselineAsync(NativeReplicaEnrollmentAccess access, Guid snapshotId,
        AuthenticatedHostInstance caller, HostNativeBaselineFence fence, NativeCatalogInspection catalog, CancellationToken token);
    Task<HostOutcome<HostNativeBaselinePin>> SaveNativeBaselinePinAsync(NativeReplicaEnrollmentAccess access,
        AuthenticatedHostInstance caller, HostNativeBaselinePin pin, CancellationToken token);
}
