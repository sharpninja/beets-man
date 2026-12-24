using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.Replication;

/// <summary>Offers full native replication through the registered desktop's existing host connection.</summary>
public sealed record OfferRegisteredNativeReplicaEnrollment(NativeReplicaEnrollmentTerms Terms, DateTimeOffset ExpiresAtUtc)
    : ICommand<NativeReplicaEnrollmentSnapshot>;

/// <summary>Reads the status of a known agreement using its exact originally reviewed identity.</summary>
public sealed record GetRegisteredNativeReplicaEnrollment(NativeReplicaEnrollmentTerms ExpectedTerms)
    : IQuery<NativeReplicaEnrollmentSnapshot>;

/// <summary>Finds the current native agreements for the authenticated Registered caller.</summary>
public sealed record ListRegisteredNativeReplicaEnrollments : IQuery<NativeReplicaEnrollmentDirectory>;

/// <summary>Submits an explicit accept or refuse decision for the last reviewed agreement revision.</summary>
public sealed record DecideRegisteredNativeReplicaEnrollment(NativeReplicaEnrollmentSnapshot Reviewed, bool Approve)
    : ICommand<NativeReplicaEnrollmentSnapshot>;

/// <summary>Revokes a known pending or active agreement without changing the local library or legacy registration.</summary>
public sealed record RevokeRegisteredNativeReplicaEnrollment(NativeReplicaEnrollmentSnapshot Reviewed)
    : ICommand<NativeReplicaEnrollmentSnapshot>;

/// <summary>Uses the registered host connection for the exact complete replica enrollment lifecycle.</summary>
public interface IRegisteredNativeReplicaEnrollmentHost
{
    Task<Outcome<NativeReplicaEnrollmentSnapshot>> OfferAsync(NativeReplicaEnrollmentOffer offer, CancellationToken token);
    Task<Outcome<NativeReplicaEnrollmentSnapshot>> ReadAsync(NativeReplicaEnrollmentTerms expected, CancellationToken token);
    Task<Outcome<NativeReplicaEnrollmentSnapshot>> DecideAsync(NativeReplicaEnrollmentTerms expected,
        NativeReplicaEnrollmentDecision decision, CancellationToken token);
    Task<Outcome<NativeReplicaEnrollmentSnapshot>> RevokeAsync(NativeReplicaEnrollmentTerms expected,
        NativeReplicaEnrollmentRevocation revocation, CancellationToken token);
}

/// <summary>Reads the native enrollment directory without known agreement terms.</summary>
public interface IRegisteredNativeReplicaEnrollmentDirectoryHost
{
    Task<Outcome<NativeReplicaEnrollmentDirectory>> ListAsync(CancellationToken token);
}

/// <summary>Durably fences revoked registered authority in the owning application state.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment preserves accepted local records and audio while stopping future exchange.</remarks>
public interface IRegisteredNativeReplicaRevocationStore
{
    Task<Outcome<bool>> RecordRegisteredNativeReplicaRevocationAsync(NativeReplicaEnrollmentSnapshot revoked, CancellationToken token);
}

/// <summary>Validates V1 responses before they are displayed or used by the owning replica data boundary.</summary>
/// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract rejects wrong identities and an impossible transition to active authority.</remarks>
public static class RegisteredNativeReplicaEnrollmentResponse
{
    /// <summary>Checks the same scope for every directory row and the next revision derived from those exact terms.</summary>
    public static bool MatchesDirectory(NativeReplicaEnrollmentDirectory? reply, Guid library, Guid instance)
    {
        if (reply is null || library == Guid.Empty || instance == Guid.Empty || reply.LibraryId != library || reply.ActorInstanceId != instance ||
            !Enum.IsDefined(reply.Role) || reply.Agreements.IsDefault)
            return false;
        var ids = new HashSet<Guid>();
        var scope = 0L;
        foreach (var agreement in reply.Agreements)
        {
            if (agreement?.Terms is not { } terms || !Matches(agreement, terms) || terms.LibraryId != library || terms.SourceNativeCatalogId != library ||
                instance != terms.DesktopInstanceId && (reply.Role != NativeReplicaEnrollmentRole.Operator || instance != terms.OperatorInstanceId) ||
                !ids.Add(terms.AgreementId))
                return false;
            scope = Math.Max(scope, terms.ScopeRevision);
        }
        return reply.NextScopeRevision == (scope == long.MaxValue ? (long?)null : scope + 1);
    }

    /// <summary>Matches independently reviewed terms, their digest and the possible state for the recorded role decisions.</summary>
    public static bool Matches(NativeReplicaEnrollmentSnapshot? reply, NativeReplicaEnrollmentTerms expected)
    {
        if (reply is null || !NativeReplicaEnrollmentProtocol.IsComplete(expected) || reply.Terms != expected ||
            reply.ExpiresAtUtc == default || reply.ExpiresAtUtc.Offset != TimeSpan.Zero ||
            !string.Equals(reply.ScopeDigest, NativeReplicaEnrollmentProtocol.ComputeScopeDigest(expected), StringComparison.Ordinal))
            return false;
        var approvals = (reply.DesktopApproved ? 1 : 0) + (reply.OperatorApproved ? 1 : 0);
        return reply.State switch
        {
            NativeReplicaEnrollmentState.Pending or NativeReplicaEnrollmentState.Expired =>
                approvals < 2 && reply.AgreementRevision == 1 + approvals,
            NativeReplicaEnrollmentState.Active => approvals == 2 && reply.AgreementRevision == 3,
            NativeReplicaEnrollmentState.Refused => approvals < 2 && reply.AgreementRevision == 2 + approvals,
            NativeReplicaEnrollmentState.Revoked => reply.AgreementRevision == 2 + approvals,
            _ => false
        };
    }
}
