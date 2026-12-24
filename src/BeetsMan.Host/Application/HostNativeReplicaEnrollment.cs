using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Host.Application;

/// <summary>Owns authenticated registered-replica approval and revocation in the Host store.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment separates legacy registration from complete native replica authority.</remarks>
public interface IHostNativeReplicaEnrollment
{
    Task<HostOutcome<NativeReplicaEnrollmentDirectory>> ListAsync(Guid library, AuthenticatedHostInstance caller, CancellationToken token);
    Task<HostOutcome<NativeReplicaEnrollmentSnapshot>> ReadAsync(Guid library, Guid agreement, AuthenticatedHostInstance caller,
        CancellationToken token);
    Task<HostOutcome<NativeReplicaEnrollmentSnapshot>> OfferAsync(Guid library, Guid agreement, AuthenticatedHostInstance caller,
        NativeReplicaEnrollmentOffer offer, CancellationToken token);
    Task<HostOutcome<NativeReplicaEnrollmentSnapshot>> DecideAsync(Guid library, Guid agreement, AuthenticatedHostInstance caller,
        NativeReplicaEnrollmentDecision decision, CancellationToken token);
    Task<HostOutcome<NativeReplicaEnrollmentSnapshot>> RevokeAsync(Guid library, Guid agreement, AuthenticatedHostInstance caller,
        NativeReplicaEnrollmentRevocation revocation, CancellationToken token);
    Task<HostOutcome<NativeReplicaEnrollmentSnapshot>> AuthorizeDesktopAsync(NativeReplicaEnrollmentAccess access,
        AuthenticatedHostInstance caller, CancellationToken token);
}
