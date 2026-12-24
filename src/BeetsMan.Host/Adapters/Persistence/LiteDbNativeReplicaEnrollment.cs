using System.Text.Json;
using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Host.Adapters.Persistence;

public sealed partial class LiteDbHostPlaylistStore : IHostNativeReplicaEnrollment
{
    private const string NativeEnrollmentMutation = "NativeReplicaEnrollmentDecision";
    private const string NativeReplicaAgreements = "native_replica_agreements";

    /// <inheritdoc />
    Task<HostOutcome<NativeReplicaEnrollmentSnapshot>> IHostNativeReplicaEnrollment.ReadAsync(Guid library, Guid agreement,
        AuthenticatedHostInstance caller, CancellationToken token) => OnLaneAsync<NativeReplicaEnrollmentSnapshot>(() =>
    {
        var pending = ReadEnrollment(library, agreement);
        return pending is not null && EnrollmentActor(pending.Terms, caller) is not null
            ? new HostOutcome<NativeReplicaEnrollmentSnapshot>.Success(WithEnrollmentExpiry(pending))
            : new HostOutcome<NativeReplicaEnrollmentSnapshot>.Forbidden();
    }, token);

    /// <inheritdoc />
    Task<HostOutcome<NativeReplicaEnrollmentSnapshot>> IHostNativeReplicaEnrollment.OfferAsync(Guid library, Guid agreement,
        AuthenticatedHostInstance caller, NativeReplicaEnrollmentOffer offer, CancellationToken token) =>
        ExecuteAsync(_ => OfferEnrollment(library, agreement, caller, offer), token);

    /// <inheritdoc />
    Task<HostOutcome<NativeReplicaEnrollmentSnapshot>> IHostNativeReplicaEnrollment.DecideAsync(Guid library, Guid agreement,
        AuthenticatedHostInstance caller, NativeReplicaEnrollmentDecision decision, CancellationToken token) =>
        ExecuteAsync(_ => ChangeEnrollment(library, agreement, caller, decision.OperationId, decision.ExpectedAgreementRevision,
            decision.ScopeDigest, decision.Approve ? EnrollmentAction.Approve : EnrollmentAction.Refuse, decision.ExpectedActorInstanceId), token);

    /// <inheritdoc />
    async Task<HostOutcome<NativeReplicaEnrollmentSnapshot>> IHostNativeReplicaEnrollment.RevokeAsync(Guid library, Guid agreement,
        AuthenticatedHostInstance caller, NativeReplicaEnrollmentRevocation revocation, CancellationToken token)
    {
        try
        {
            using var authority = await EnterRegisteredNativeEffectAsync(token).ConfigureAwait(false);
            return await ExecuteAsync(_ => ChangeEnrollment(library, agreement, caller, revocation.OperationId, revocation.ExpectedAgreementRevision,
                revocation.ScopeDigest, EnrollmentAction.Revoke, revocation.ExpectedActorInstanceId), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new HostOutcome<NativeReplicaEnrollmentSnapshot>.Cancelled();
        }
    }

    /// <inheritdoc />
    Task<HostOutcome<NativeReplicaEnrollmentSnapshot>> IHostNativeReplicaEnrollment.AuthorizeDesktopAsync(NativeReplicaEnrollmentAccess access,
        AuthenticatedHostInstance caller, CancellationToken token) => OnLaneAsync(() => CheckNativeReplicaAccess(access, caller), token);

    /// <summary>Checks current complete-replica authority on the store's lane before data reads or effects.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment requires both current approvals and their owning projection.</remarks>
    private HostOutcome<NativeReplicaEnrollmentSnapshot> CheckNativeReplicaAccess(NativeReplicaEnrollmentAccess access,
        AuthenticatedHostInstance caller)
    {
        var review = ReadEnrollment(access.LibraryId, access.AgreementId);
        if (review is not { State: NativeReplicaEnrollmentState.Active, DesktopApproved: true, OperatorApproved: true } ||
            EnrollmentActor(review.Terms, caller) != EnrollmentParty.Desktop || review.AgreementRevision != access.AgreementRevision ||
            !string.Equals(review.ScopeDigest, access.ScopeDigest, StringComparison.Ordinal))
            return new HostOutcome<NativeReplicaEnrollmentSnapshot>.Forbidden();

        var agreement = database.GetCollection<BsonDocument>(NativeReplicaAgreements)
            .FindById(NativeEnrollmentAgreementKey(access.LibraryId, access.AgreementId));
        return agreement is not null && OwningEnrollmentMatches(agreement, review)
            ? new HostOutcome<NativeReplicaEnrollmentSnapshot>.Success(review)
            : new HostOutcome<NativeReplicaEnrollmentSnapshot>.Forbidden();
    }

    /// <summary>Stages full reviewed terms without creating any grant in the authoritative agreements collection.</summary>
    private HostOutcome<NativeReplicaEnrollmentSnapshot> OfferEnrollment(Guid library, Guid agreement,
        AuthenticatedHostInstance caller, NativeReplicaEnrollmentOffer offer)
    {
        var terms = offer.Terms;
        if (!NativeReplicaEnrollmentProtocol.IsComplete(terms) || terms.LibraryId != library || terms.SourceNativeCatalogId != library ||
            terms.AgreementId != agreement ||
            offer.OperationId == Guid.Empty)
            return new HostOutcome<NativeReplicaEnrollmentSnapshot>.Rejected("invalid-native-replica-offer");
        if (!ActorMatchesRequest(caller, offer.ExpectedActorInstanceId) || EnrollmentActor(terms, caller) is null)
            return new HostOutcome<NativeReplicaEnrollmentSnapshot>.Forbidden();

        var current = ReadEnrollment(library, agreement);
        var digest = NativeReplicaEnrollmentProtocol.ComputeScopeDigest(terms);
        var expiry = offer.ExpiresAtUtc.ToUniversalTime();
        var fingerprint = HashKey(FormattableString.Invariant($"native-enrollment-offer/v1/{digest}/{expiry:O}"));
        var replay = ReadEnrollmentReplay(caller.InstanceId, offer.OperationId, fingerprint, current, isRevocation: false);
        if (replay is not null)
            return replay;
        if (current is not null || database.GetCollection<BsonDocument>(NativeReplicaAgreements)
            .Exists(Query.EQ("_id", NativeEnrollmentAgreementKey(library, agreement))))
            return EnrollmentRejected("native-replica-agreement-id-reused", current?.AgreementRevision);
        if (expiry <= activityClock.GetUtcNow())
            return EnrollmentRejected("native-replica-offer-expired");
        if (IsOlderEnrollmentScope(terms))
            return EnrollmentRejected("native-replica-scope-stale");

        var proposed = new NativeReplicaEnrollmentSnapshot(terms, digest, 1, NativeReplicaEnrollmentState.Pending, expiry, false, false);
        CommitEnrollment(null, proposed, caller.InstanceId, offer.OperationId, fingerprint);
        return new HostOutcome<NativeReplicaEnrollmentSnapshot>.Success(proposed);
    }

    /// <summary>Resolves fresh role decisions and revocation against the exact reviewed offer on one owning transaction.</summary>
    private HostOutcome<NativeReplicaEnrollmentSnapshot> ChangeEnrollment(Guid library, Guid agreement, AuthenticatedHostInstance caller,
        Guid operation, long expectedRevision, string digest, EnrollmentAction action, Guid? expectedActor)
    {
        if (operation == Guid.Empty || expectedRevision <= 0 || !NativeReplicaEnrollmentProtocol.IsScopeDigest(digest))
            return new HostOutcome<NativeReplicaEnrollmentSnapshot>.Rejected("invalid-native-replica-decision");
        var existing = ReadEnrollment(library, agreement);
        if (!ActorMatchesRequest(caller, expectedActor) || existing is null || EnrollmentActor(existing.Terms, caller) is not { } party)
            return new HostOutcome<NativeReplicaEnrollmentSnapshot>.Forbidden();

        var current = WithEnrollmentExpiry(existing);
        var fingerprint = HashKey(FormattableString.Invariant($"native-enrollment/{action}/v1/{library:N}/{agreement:N}/{expectedRevision}/{digest}"));
        var replay = ReadEnrollmentReplay(caller.InstanceId, operation, fingerprint, current, action == EnrollmentAction.Revoke);
        if (replay is not null)
            return replay;
        if (!string.Equals(current.ScopeDigest, digest, StringComparison.Ordinal) || current.AgreementRevision != expectedRevision)
            return EnrollmentRejected("native-replica-agreement-changed", current.AgreementRevision);
        if (current.AgreementRevision == long.MaxValue ||
            current.State != NativeReplicaEnrollmentState.Pending && !(action == EnrollmentAction.Revoke && current.State == NativeReplicaEnrollmentState.Active))
            return EnrollmentRejected("native-replica-agreement-closed", current.AgreementRevision);

        var next = current with { AgreementRevision = current.AgreementRevision + 1 };
        if (action == EnrollmentAction.Revoke)
            next = next with { State = NativeReplicaEnrollmentState.Revoked };
        else if (action == EnrollmentAction.Refuse)
            next = next with { State = NativeReplicaEnrollmentState.Refused };
        else
        {
            if (IsOlderEnrollmentScope(current.Terms))
                return EnrollmentRejected("native-replica-scope-stale", current.AgreementRevision);
            if (party == EnrollmentParty.Operator ? current.OperatorApproved : current.DesktopApproved)
                return EnrollmentRejected("native-replica-role-already-approved", current.AgreementRevision);

            next = party == EnrollmentParty.Operator ? next with { OperatorApproved = true } : next with { DesktopApproved = true };
            if (next.DesktopApproved && next.OperatorApproved)
                next = next with { State = NativeReplicaEnrollmentState.Active };
        }
        CommitEnrollment(existing, next, caller.InstanceId, operation, fingerprint);
        return new HostOutcome<NativeReplicaEnrollmentSnapshot>.Success(next);
    }

    /// <summary>Commits the exact review, original operation identity and any change in transfer authority together.</summary>
    private void CommitEnrollment(NativeReplicaEnrollmentSnapshot? old, NativeReplicaEnrollmentSnapshot next, Guid actor, Guid operation,
        string fingerprint)
    {
        var terms = next.Terms;
        var operations = database.GetCollection<BsonDocument>("operation_receipts");
        if (next.State == NativeReplicaEnrollmentState.Active || old?.State == NativeReplicaEnrollmentState.Active)
        {
            var id = NativeEnrollmentAgreementKey(terms.LibraryId, terms.AgreementId);
            var agreements = database.GetCollection<BsonDocument>(NativeReplicaAgreements);
            var previous = agreements.FindById(id);
            if (old?.State == NativeReplicaEnrollmentState.Active ? previous is null || !OwningEnrollmentMatches(previous, old) : previous is not null)
                throw new IOException("The native replica agreement projection changed during enrollment.");
            agreements.Upsert(new BsonDocument
            {
                ["_id"] = id, ["LibraryId"] = terms.LibraryId, ["AgreementId"] = terms.AgreementId, ["InstanceId"] = terms.DesktopInstanceId,
                ["ScopeDigest"] = next.ScopeDigest, ["AgreementRevision"] = next.AgreementRevision, ["State"] = next.State.ToString()
            });
            if (agreements.FindById(id) is not { } stored || !OwningEnrollmentMatches(stored, next))
                throw new IOException("The saved native replica agreement projection could not be verified.");
        }

        operations.Insert(new BsonDocument
        {
            ["_id"] = OperationId(new HostOperationKey(actor, operation)), ["LibraryId"] = terms.LibraryId, ["AgreementId"] = terms.AgreementId,
            ["OriginInstanceId"] = actor, ["OperationId"] = operation, ["IntentFingerprint"] = fingerprint,
            ["Receipt"] = new BsonDocument
            {
                ["Type"] = NativeEnrollmentMutation, ["Version"] = 1, ["InstanceId"] = terms.DesktopInstanceId,
                ["SourceNativeCatalogId"] = terms.SourceNativeCatalogId,
                ["Result"] = JsonSerializer.Serialize(next, NativeReplicaEnrollmentJson.Default.NativeReplicaEnrollmentSnapshot)
            }
        });
        if (ReadEnrollment(terms.LibraryId, terms.AgreementId) != next)
            throw new IOException("The saved native replica enrollment could not be verified.");
    }

    private NativeReplicaEnrollmentSnapshot? ReadEnrollment(Guid library, Guid agreement)
    {
        var history = EnrollmentReceipts(Query.And(Query.EQ("LibraryId", library), Query.EQ("AgreementId", agreement)))
            .Select(row => (Actor: row["OriginInstanceId"], Review: ReadStoredEnrollment(row, library, agreement)))
            .OrderBy(entry => entry.Review.AgreementRevision).ToArray();
        if (history.Length == 0)
            return null;
        var first = history[0].Review;
        if (first.AgreementRevision != 1 || first.State != NativeReplicaEnrollmentState.Pending || first.DesktopApproved || first.OperatorApproved)
            throw new IOException("The native replica approval history does not begin with an unapproved offer.");
        for (var index = 1; index < history.Length; index++)
        {
            var current = history[index];
            var previous = history[index - 1].Review;
            if (current.Review.AgreementRevision != index + 1L || current.Review.Terms != first.Terms ||
                current.Review.ExpiresAtUtc != first.ExpiresAtUtc || !IsEnrollmentStep(previous, current.Review, current.Actor.AsGuid))
                throw new IOException("The native replica approval history skips a required independent decision.");
        }
        return history[^1].Review;
    }

    private static bool IsEnrollmentStep(NativeReplicaEnrollmentSnapshot previous, NativeReplicaEnrollmentSnapshot current, Guid actor)
    {
        if (current.State is NativeReplicaEnrollmentState.Refused or NativeReplicaEnrollmentState.Revoked)
            return (previous.State == NativeReplicaEnrollmentState.Pending ||
                current.State == NativeReplicaEnrollmentState.Revoked && previous.State == NativeReplicaEnrollmentState.Active) &&
                previous.DesktopApproved == current.DesktopApproved && previous.OperatorApproved == current.OperatorApproved;
        return previous.State == NativeReplicaEnrollmentState.Pending && (actor == current.Terms.DesktopInstanceId
            ? !previous.DesktopApproved && current.DesktopApproved && previous.OperatorApproved == current.OperatorApproved
            : !previous.OperatorApproved && current.OperatorApproved && previous.DesktopApproved == current.DesktopApproved);
    }

    private IEnumerable<BsonDocument> EnrollmentReceipts(BsonExpression filter) =>
        database.GetCollection<BsonDocument>("operation_receipts").Find(filter).Where(row =>
            row["Receipt"].IsDocument && string.Equals(Text(row["Receipt"].AsDocument, "Type"), NativeEnrollmentMutation, StringComparison.Ordinal));

    private static NativeReplicaEnrollmentSnapshot ReadStoredEnrollment(BsonDocument row, Guid library, Guid agreement)
    {
        var receipt = row["Receipt"].AsDocument;
        if (!GuidMatches(row["LibraryId"], library) || !GuidMatches(row["AgreementId"], agreement) ||
            !row["OriginInstanceId"].IsGuid || !row["OperationId"].IsGuid ||
            !string.Equals(Text(row, "_id"), OperationId(new(row["OriginInstanceId"].AsGuid, row["OperationId"].AsGuid)), StringComparison.Ordinal) ||
            !receipt["Version"].IsInt32 || receipt["Version"].AsInt32 != 1 || !receipt["Result"].IsString)
            throw new IOException("The native replica enrollment receipt does not match its stored identity.");
        try
        {
            var review = JsonSerializer.Deserialize(receipt["Result"].AsString, NativeReplicaEnrollmentJson.Default.NativeReplicaEnrollmentSnapshot);
            if (review is null || !NativeReplicaEnrollmentProtocol.IsComplete(review.Terms) || review.Terms.LibraryId != library ||
                review.Terms.SourceNativeCatalogId != library ||
                review.Terms.AgreementId != agreement || !GuidMatches(receipt["InstanceId"], review.Terms.DesktopInstanceId) ||
                !GuidMatches(receipt["SourceNativeCatalogId"], review.Terms.SourceNativeCatalogId) || review.AgreementRevision <= 0 ||
                row["OriginInstanceId"].AsGuid != review.Terms.DesktopInstanceId && row["OriginInstanceId"].AsGuid != review.Terms.OperatorInstanceId ||
                review.ExpiresAtUtc.Offset != TimeSpan.Zero || !Enum.IsDefined(review.State) || review.State == NativeReplicaEnrollmentState.Expired ||
                !string.Equals(review.ScopeDigest, NativeReplicaEnrollmentProtocol.ComputeScopeDigest(review.Terms), StringComparison.Ordinal) ||
                review.State == NativeReplicaEnrollmentState.Active && (!review.DesktopApproved || !review.OperatorApproved) ||
                review.State is NativeReplicaEnrollmentState.Pending or NativeReplicaEnrollmentState.Refused &&
                    review.DesktopApproved && review.OperatorApproved)
                throw new IOException("The native replica review contains invalid terms or approvals.");
            return review;
        }
        catch (JsonException exception) { throw new IOException("The native replica enrollment payload is invalid.", exception); }
    }

    private HostOutcome<NativeReplicaEnrollmentSnapshot>? ReadEnrollmentReplay(Guid actor, Guid operation, string fingerprint,
        NativeReplicaEnrollmentSnapshot? current, bool isRevocation)
    {
        var prior = database.GetCollection<BsonDocument>("operation_receipts").FindById(OperationId(new HostOperationKey(actor, operation)));
        if (prior is null)
            return null;
        if (current is null || !GuidMatches(prior["LibraryId"], current.Terms.LibraryId) ||
            !GuidMatches(prior["AgreementId"], current.Terms.AgreementId) || !GuidMatches(prior["OriginInstanceId"], actor) ||
            !GuidMatches(prior["OperationId"], operation) || !prior["Receipt"].IsDocument ||
            !string.Equals(Text(prior["Receipt"].AsDocument, "Type"), NativeEnrollmentMutation, StringComparison.Ordinal) ||
            !prior["Receipt"].AsDocument["Version"].IsInt32 || prior["Receipt"].AsDocument["Version"].AsInt32 != 1 ||
            !string.Equals(Text(prior, "IntentFingerprint"), fingerprint, StringComparison.Ordinal))
            return EnrollmentRejected("native-replica-operation-id-reused");
        var latest = WithEnrollmentExpiry(current);
        if (!isRevocation && latest.State is NativeReplicaEnrollmentState.Revoked or NativeReplicaEnrollmentState.Expired)
            return EnrollmentRejected("native-replica-agreement-closed", latest.AgreementRevision);
        return new HostOutcome<NativeReplicaEnrollmentSnapshot>.Success(latest);
    }

    private bool IsOlderEnrollmentScope(NativeReplicaEnrollmentTerms terms) =>
        EnrollmentReceipts(Query.EQ("LibraryId", terms.LibraryId)).Any(row =>
            GuidMatches(row["Receipt"].AsDocument["InstanceId"], terms.DesktopInstanceId) &&
            GuidMatches(row["Receipt"].AsDocument["SourceNativeCatalogId"], terms.SourceNativeCatalogId) &&
            row["AgreementId"].IsGuid && ReadStoredEnrollment(row, terms.LibraryId, row["AgreementId"].AsGuid) is
                { DesktopApproved: true, OperatorApproved: true } accepted && accepted.Terms.ScopeRevision > terms.ScopeRevision);

    private EnrollmentParty? EnrollmentActor(NativeReplicaEnrollmentTerms terms, AuthenticatedHostInstance caller)
    {
        var instances = database.GetCollection<BsonDocument>("registered_instances");
        if (caller.LibraryId != terms.LibraryId || !IsActiveInstance(instances, terms.LibraryId, terms.DesktopInstanceId) ||
            !string.Equals(Text(instances.FindById(terms.DesktopInstanceId), "Role"), "Desktop", StringComparison.Ordinal))
            return null;
        if (caller.InstanceId == terms.DesktopInstanceId)
            return EnrollmentParty.Desktop;
        return caller.CanManageRegistrations && caller.InstanceId == terms.OperatorInstanceId ? EnrollmentParty.Operator : null;
    }

    private NativeReplicaEnrollmentSnapshot WithEnrollmentExpiry(NativeReplicaEnrollmentSnapshot review) =>
        review.State == NativeReplicaEnrollmentState.Pending && review.ExpiresAtUtc <= activityClock.GetUtcNow()
            ? review with { State = NativeReplicaEnrollmentState.Expired } : review;

    private static bool OwningEnrollmentMatches(BsonDocument row, NativeReplicaEnrollmentSnapshot review) =>
        GuidMatches(row["LibraryId"], review.Terms.LibraryId) && GuidMatches(row["AgreementId"], review.Terms.AgreementId) &&
        GuidMatches(row["InstanceId"], review.Terms.DesktopInstanceId) && row["AgreementRevision"].IsInt64 &&
        row["AgreementRevision"].AsInt64 == review.AgreementRevision &&
        string.Equals(Text(row, "State"), review.State.ToString(), StringComparison.Ordinal) &&
        string.Equals(Text(row, "ScopeDigest"), review.ScopeDigest, StringComparison.Ordinal);

    private static bool GuidMatches(BsonValue value, Guid expected) => value.IsGuid && value.AsGuid == expected;

    private static bool ActorMatchesRequest(AuthenticatedHostInstance caller, Guid? expectedActor) =>
        expectedActor is null || expectedActor != Guid.Empty && expectedActor == caller.InstanceId;

    private static BsonDocument NativeEnrollmentAgreementKey(Guid library, Guid agreement) => new()
        { ["LibraryId"] = library, ["AgreementId"] = agreement };

    private static HostOutcome<NativeReplicaEnrollmentSnapshot> EnrollmentRejected(string code, long? revision = null) =>
        new HostOutcome<NativeReplicaEnrollmentSnapshot>.Rejected(code, revision, Conflict: true);

    private enum EnrollmentParty { Desktop, Operator }
    private enum EnrollmentAction { Approve, Refuse, Revoke }
}
