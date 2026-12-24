using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Host.Adapters.Persistence;

public sealed partial class LiteDbHostPlaylistStore
{
    /// <inheritdoc />
    Task<HostOutcome<NativeReplicaEnrollmentDirectory>> IHostNativeReplicaEnrollment.ListAsync(Guid library, AuthenticatedHostInstance caller,
        CancellationToken token) => OnLaneAsync(() => ReadEnrollmentDirectory(library, caller), token);

    private HostOutcome<NativeReplicaEnrollmentDirectory> ReadEnrollmentDirectory(Guid library, AuthenticatedHostInstance caller)
    {
        if (ReadDirectoryRole(library, caller) is not { } role)
            return new HostOutcome<NativeReplicaEnrollmentDirectory>.Forbidden();

        var rows = EnrollmentReceipts(Query.EQ("LibraryId", library));
        if (role == NativeReplicaEnrollmentRole.Desktop)
            rows = rows.Where(row => GuidMatches(row["Receipt"].AsDocument["InstanceId"], caller.InstanceId));
        var ids = rows.Select(row => row["AgreementId"]).Where(value => value.IsGuid).Select(value => value.AsGuid).Distinct().ToArray();
        var reviews = new List<NativeReplicaEnrollmentSnapshot>();
        foreach (var agreement in ids)
        {
            if (ReadEnrollment(library, agreement) is not { } review || EnrollmentActor(review.Terms, caller) is null)
                continue;
            if (review.DesktopApproved && review.OperatorApproved && !DirectoryOwningApprovalMatches(review))
                return new HostOutcome<NativeReplicaEnrollmentDirectory>.Unavailable("native-replica-enrollment-owning-readback-unavailable");
            reviews.Add(WithEnrollmentExpiry(review));
        }

        var scope = reviews.Count == 0 ? 0L : reviews.Max(review => review.Terms.ScopeRevision);
        return new HostOutcome<NativeReplicaEnrollmentDirectory>.Success(new(library, caller.InstanceId, role,
            [.. reviews.OrderByDescending(review => review.Terms.ScopeRevision).ThenBy(review => review.Terms.AgreementId)],
            scope == long.MaxValue ? null : scope + 1));
    }

    private NativeReplicaEnrollmentRole? ReadDirectoryRole(Guid library, AuthenticatedHostInstance caller)
    {
        var instances = database.GetCollection<BsonDocument>("registered_instances");
        if (library == Guid.Empty || caller.LibraryId != library || caller.InstanceId == Guid.Empty ||
            instances.FindById(caller.InstanceId) is not { } row || !IsActiveDesktopRegistration(row, library))
            return null;

        if (caller.CanManageRegistrations)
            return NativeReplicaEnrollmentRole.Operator;
        return string.Equals(Text(row, "AccessRole"), nameof(DesktopRegistrationRole.Operator), StringComparison.Ordinal)
            ? null : NativeReplicaEnrollmentRole.Desktop;
    }

    private bool DirectoryOwningApprovalMatches(NativeReplicaEnrollmentSnapshot review) =>
        database.GetCollection<BsonDocument>(NativeReplicaAgreements)
            .FindById(NativeEnrollmentAgreementKey(review.Terms.LibraryId, review.Terms.AgreementId)) is { } owning &&
        OwningEnrollmentMatches(owning, review);
}
