using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.Replication;

/// <summary>Routes registered complete replica consent for this Desktop and retains exact revocation before reporting completion.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment leaves data activation to the independently verified baseline.</remarks>
public sealed class RegisteredNativeReplicaEnrollmentHandlers(Guid library, Guid desktopInstance, IRegisteredNativeReplicaEnrollmentHost? host,
    IRegisteredNativeReplicaRevocationStore store) :
    IQueryHandler<ListRegisteredNativeReplicaEnrollments, NativeReplicaEnrollmentDirectory>,
    IQueryHandler<GetRegisteredNativeReplicaEnrollment, NativeReplicaEnrollmentSnapshot>,
    ICommandHandler<OfferRegisteredNativeReplicaEnrollment, NativeReplicaEnrollmentSnapshot>,
    ICommandHandler<DecideRegisteredNativeReplicaEnrollment, NativeReplicaEnrollmentSnapshot>,
    ICommandHandler<RevokeRegisteredNativeReplicaEnrollment, NativeReplicaEnrollmentSnapshot>
{
    /// <summary>Registers the separate complete-replica lifecycle in the ordinary registered workspace.</summary>
    public RequestDispatcher.Builder Register(RequestDispatcher.Builder builder) => builder
        .RegisterQuery<ListRegisteredNativeReplicaEnrollments, NativeReplicaEnrollmentDirectory>(this)
        .RegisterQuery<GetRegisteredNativeReplicaEnrollment, NativeReplicaEnrollmentSnapshot>(this)
        .RegisterCommand<OfferRegisteredNativeReplicaEnrollment, NativeReplicaEnrollmentSnapshot>(this)
        .RegisterCommand<DecideRegisteredNativeReplicaEnrollment, NativeReplicaEnrollmentSnapshot>(this)
        .RegisterCommand<RevokeRegisteredNativeReplicaEnrollment, NativeReplicaEnrollmentSnapshot>(this);

    /// <inheritdoc />
    public async Task<Outcome<NativeReplicaEnrollmentDirectory>> HandleAsync(ListRegisteredNativeReplicaEnrollments query, RequestContext context,
        CancellationToken token)
    {
        if (!MatchesCaller(context))
            return new Outcome<NativeReplicaEnrollmentDirectory>.Invalid([new("invalid-registered-native-replica-enrollment")]);
        if (host is not IRegisteredNativeReplicaEnrollmentDirectoryHost directoryHost)
            return new Outcome<NativeReplicaEnrollmentDirectory>.DependencyFailure("native-replica-host-unconfigured", true);
        var outcome = await directoryHost.ListAsync(token).ConfigureAwait(false);
        if (outcome is not Outcome<NativeReplicaEnrollmentDirectory>.Success { Value: var directory })
            return outcome;
        if (!RegisteredNativeReplicaEnrollmentResponse.MatchesDirectory(directory, library, desktopInstance))
            return new Outcome<NativeReplicaEnrollmentDirectory>.DependencyFailure("native-replica-enrollment-directory-response-mismatch", true);
        foreach (var review in directory.Agreements.Where(review => review.State == NativeReplicaEnrollmentState.Revoked &&
            review.Terms.DesktopInstanceId == desktopInstance))
        {
            outcome = await ObserveRevocationAsync(outcome, review).ConfigureAwait(false);
            if (outcome is not Outcome<NativeReplicaEnrollmentDirectory>.Success)
                break;
        }
        return outcome;
    }

    /// <inheritdoc />
    public Task<Outcome<NativeReplicaEnrollmentSnapshot>> HandleAsync(GetRegisteredNativeReplicaEnrollment query, RequestContext context,
        CancellationToken token) => IsLocal(query.ExpectedTerms, context)
        ? ObserveAsync(host?.ReadAsync(query.ExpectedTerms, token), query.ExpectedTerms, static _ => true)
        : InvalidAsync();

    /// <inheritdoc />
    public Task<Outcome<NativeReplicaEnrollmentSnapshot>> HandleAsync(OfferRegisteredNativeReplicaEnrollment command, CommandContext context,
        CancellationToken token)
    {
        if (!IsLocal(command.Terms, context.Request) || context.OperationId == Guid.Empty || command.ExpiresAtUtc == default)
            return InvalidAsync();
        var expires = command.ExpiresAtUtc.ToUniversalTime();
        var offered = new NativeReplicaEnrollmentOffer(command.Terms, expires, context.OperationId) { ExpectedActorInstanceId = desktopInstance };
        return ObserveAsync(host?.OfferAsync(offered, token), command.Terms, reply => reply.ExpiresAtUtc == expires);
    }

    /// <inheritdoc />
    public Task<Outcome<NativeReplicaEnrollmentSnapshot>> HandleAsync(DecideRegisteredNativeReplicaEnrollment command, CommandContext context,
        CancellationToken token)
    {
        var reviewed = command.Reviewed;
        if (reviewed is null || !IsReviewed(reviewed, context) || reviewed.State != NativeReplicaEnrollmentState.Pending ||
            command.Approve && AlreadyApproved(reviewed))
            return InvalidAsync();
        var decision = new NativeReplicaEnrollmentDecision(context.OperationId, reviewed.AgreementRevision, reviewed.ScopeDigest, command.Approve)
            { ExpectedActorInstanceId = desktopInstance };
        return ObserveAsync(host?.DecideAsync(reviewed.Terms, decision, token), reviewed.Terms,
            reply => IsDecisionOutcome(reviewed, reply, command.Approve));
    }

    /// <inheritdoc />
    public Task<Outcome<NativeReplicaEnrollmentSnapshot>> HandleAsync(RevokeRegisteredNativeReplicaEnrollment command, CommandContext context,
        CancellationToken token)
    {
        var reviewed = command.Reviewed;
        if (reviewed is null || !IsReviewed(reviewed, context) ||
            reviewed.State is not (NativeReplicaEnrollmentState.Pending or NativeReplicaEnrollmentState.Active))
            return InvalidAsync();
        var revocation = new NativeReplicaEnrollmentRevocation(context.OperationId, reviewed.AgreementRevision, reviewed.ScopeDigest)
            { ExpectedActorInstanceId = desktopInstance };
        return ObserveAsync(host?.RevokeAsync(reviewed.Terms, revocation, token), reviewed.Terms,
            reply => reply.State == NativeReplicaEnrollmentState.Revoked && Follows(reviewed, reply) &&
                SameApprovals(reviewed, reply) && reply.AgreementRevision == reviewed.AgreementRevision + 1);
    }

    private async Task<Outcome<NativeReplicaEnrollmentSnapshot>> ObserveAsync(Task<Outcome<NativeReplicaEnrollmentSnapshot>>? operation,
        NativeReplicaEnrollmentTerms expected, Func<NativeReplicaEnrollmentSnapshot, bool> permits)
    {
        if (operation is null)
            return new Outcome<NativeReplicaEnrollmentSnapshot>.DependencyFailure("native-replica-host-unconfigured", true);
        var outcome = await operation.ConfigureAwait(false);
        if (outcome is not Outcome<NativeReplicaEnrollmentSnapshot>.Success { Value: var reply })
            return outcome;
        if (!RegisteredNativeReplicaEnrollmentResponse.Matches(reply, expected) || !permits(reply))
            return new Outcome<NativeReplicaEnrollmentSnapshot>.DependencyFailure("native-replica-enrollment-response-mismatch", true);
        if (reply.State != NativeReplicaEnrollmentState.Revoked || reply.Terms.DesktopInstanceId != desktopInstance)
            return outcome;

        return await ObserveRevocationAsync(outcome, reply).ConfigureAwait(false);
    }

    private async Task<Outcome<T>> ObserveRevocationAsync<T>(Outcome<T> outcome, NativeReplicaEnrollmentSnapshot reply)
    {
        // Once the Host confirms revocation, retain that safety fence even if the requesting view closes.
        return await store.RecordRegisteredNativeReplicaRevocationAsync(reply, CancellationToken.None).ConfigureAwait(false) switch
        {
            Outcome<bool>.Success { Value: true } => outcome,
            Outcome<bool>.Conflict conflict => new Outcome<T>.Conflict(conflict.Code, conflict.ActualRevision),
            Outcome<bool>.Invalid invalid => new Outcome<T>.Invalid(invalid.Issues),
            Outcome<bool>.DependencyFailure failure => new Outcome<T>.DependencyFailure(failure.Code, failure.Retryable),
            _ => new Outcome<T>.DependencyFailure("native-replica-revocation-not-retained", true)
        };
    }

    private bool MatchesCaller(RequestContext context) => library != Guid.Empty && desktopInstance != Guid.Empty &&
        context.DirectCatalog is null && context.OriginInstanceId == desktopInstance;

    private bool IsLocal(NativeReplicaEnrollmentTerms terms, RequestContext context) => MatchesCaller(context) &&
        NativeReplicaEnrollmentProtocol.IsComplete(terms) && terms.LibraryId == library && terms.SourceNativeCatalogId == library &&
        (terms.DesktopInstanceId == desktopInstance || terms.OperatorInstanceId == desktopInstance);

    private bool IsReviewed(NativeReplicaEnrollmentSnapshot reviewed, CommandContext context) => context.OperationId != Guid.Empty &&
        IsLocal(reviewed.Terms, context.Request) && RegisteredNativeReplicaEnrollmentResponse.Matches(reviewed, reviewed.Terms);

    private bool AlreadyApproved(NativeReplicaEnrollmentSnapshot review) =>
        review.Terms.DesktopInstanceId == desktopInstance ? review.DesktopApproved : review.OperatorApproved;

    private bool IsDecisionOutcome(NativeReplicaEnrollmentSnapshot reviewed, NativeReplicaEnrollmentSnapshot reply, bool approve)
    {
        if (!Follows(reviewed, reply))
            return false;
        if (!approve)
            return reply.State == NativeReplicaEnrollmentState.Refused && SameApprovals(reviewed, reply) &&
                reply.AgreementRevision == reviewed.AgreementRevision + 1;
        return AlreadyApproved(reply) && (!reviewed.DesktopApproved || reply.DesktopApproved) &&
            (!reviewed.OperatorApproved || reply.OperatorApproved) &&
            reply.State is NativeReplicaEnrollmentState.Pending or NativeReplicaEnrollmentState.Active or NativeReplicaEnrollmentState.Refused;
    }

    private static bool Follows(NativeReplicaEnrollmentSnapshot reviewed, NativeReplicaEnrollmentSnapshot reply) =>
        reply.ExpiresAtUtc == reviewed.ExpiresAtUtc && reply.AgreementRevision > reviewed.AgreementRevision;

    private static bool SameApprovals(NativeReplicaEnrollmentSnapshot reviewed, NativeReplicaEnrollmentSnapshot reply) =>
        reply.DesktopApproved == reviewed.DesktopApproved && reply.OperatorApproved == reviewed.OperatorApproved;

    private static Task<Outcome<NativeReplicaEnrollmentSnapshot>> InvalidAsync() =>
        Task.FromResult<Outcome<NativeReplicaEnrollmentSnapshot>>(new Outcome<NativeReplicaEnrollmentSnapshot>.Invalid(
            [new("invalid-registered-native-replica-enrollment")]));
}
