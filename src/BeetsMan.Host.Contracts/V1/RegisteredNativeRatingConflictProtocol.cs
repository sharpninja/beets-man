using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BeetsMan.Host.Contracts.V1;

/// <summary>The exact app-owned accepted rating and native Item revision. Null Accepted means the sidecar is absent.</summary>
public sealed record RegisteredNativeRatingOwner(NativeAcceptedTrackRating? Accepted, long ItemRevision);

/// <summary>Pins one outbound author slot, one inbound Host publication, or both when they concern the same Item.</summary>
public sealed record RegisteredNativeRatingConflictReference(Guid StableTrackId, NativeRatingDelivery? Author, RegisteredNativeRatingPublication? Incoming,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RegisteredNativeRatingResolutionPublication? Replacement = null)
{
    [JsonIgnore] public long? IncomingPosition => Incoming?.Receipt.HostPosition ?? Replacement?.Settlement.HostPosition;
    [JsonIgnore] public Guid? IncomingOperationId => Incoming?.Receipt.Operation.OperationId ?? Replacement?.Settlement.Decision.OperationId;
}

/// <summary>Requests a current Host observation for the same authorized baseline and exact competing operation.</summary>
public sealed record ReadRegisteredNativeRatingConflict(RegisteredNativeEditAccess Access, RegisteredNativeRatingConflictReference Original);

/// <summary>Retains the scoped and independently observed Host rating at review time.</summary>
public sealed record RegisteredNativeRatingCompetition(RegisteredNativeRatingConflictReference Original, Guid HostInstanceId,
    long ObservedHostPosition, RegisteredNativeRatingOwner Host);

/// <summary>Approves one exact app-owned rating choice under the current durable local and Host before editions.</summary>
public sealed record ResolveRegisteredNativeRatingCompetition(RegisteredNativeEditAccess Access, RegisteredNativeRatingCompetition Review,
    RegisteredNativeRatingOwner Local, Guid DecisionId, RegisteredNativeAppConflictChoice Choice);

/// <summary>Retains the independently verified outcome and original author/receiver positions without an ordinary apply acknowledgment.</summary>
public sealed record RegisteredNativeRatingSettlement(NativeReplicaOperationKey Decision, string DecisionDigest, long HostPosition,
    RegisteredNativeRatingOwner Accepted);

/// <summary>Supplies the exact verified replacement to other authorized owners at its distinct Host position.</summary>
public sealed record RegisteredNativeRatingResolutionPublication(Guid StableTrackId, Guid HostInstanceId, RegisteredNativeRatingOwner Before,
    RegisteredNativeRatingSettlement Settlement);

/// <summary>Addresses and validates the distinct Registered rating conflict evidence and approved settlement.</summary>
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(ReadRegisteredNativeRatingConflict))]
[JsonSerializable(typeof(RegisteredNativeRatingCompetition))]
[JsonSerializable(typeof(ResolveRegisteredNativeRatingCompetition))]
[JsonSerializable(typeof(RegisteredNativeRatingSettlement))]
[JsonSerializable(typeof(RegisteredNativeRatingResolutionPublication))]
[JsonSerializable(typeof(RegisteredNativeRatingConflictReference))]
public sealed partial class RegisteredNativeRatingConflictJson : JsonSerializerContext
{
    public const string ReadPattern = "/api/v1/libraries/{libraryId:guid}/native-replica-edits/rating/conflict";
    public const string ResolvePattern = "/api/v1/libraries/{libraryId:guid}/native-replica-edits/rating/resolve";
    public static string ReadPath(global::System.Guid libraryId) => $"api/v1/libraries/{libraryId:D}/native-replica-edits/rating/conflict";
    public static string ResolvePath(global::System.Guid libraryId) => $"api/v1/libraries/{libraryId:D}/native-replica-edits/rating/resolve";

    public static bool IsOwner(RegisteredNativeRatingOwner? owner) => owner is { ItemRevision: > 0 } &&
        (owner.Accepted is null || owner.Accepted.IsValid() && owner.Accepted.AcceptedTrackRevision <= owner.ItemRevision);

    public static bool IsReference(RegisteredNativeRatingConflictReference? reference) => reference is not null &&
        reference.StableTrackId != global::System.Guid.Empty && (reference.Author is not null || reference.Incoming is not null || reference.Replacement is not null) &&
        (reference.Incoming is null || reference.Replacement is null) &&
        (reference.Author is null || reference.Author.StableTrackId == reference.StableTrackId && NativeRatingDeliveryProtocol.IsValid(reference.Author)) &&
        (reference.Incoming is null || reference.Incoming is { Receipt: { } receipt, Author: { } author } &&
            receipt.StableTrackId == reference.StableTrackId && NativeRatingDeliveryProtocol.IsReceipt(author, receipt)) &&
        (reference.Replacement is null || reference.Replacement is { Settlement.Decision: { } decision, Settlement.HostPosition: var position } replacement &&
            replacement.StableTrackId == reference.StableTrackId && IsPublication(replacement, decision.LibraryId, position));

    public static bool IsReview(RegisteredNativeRatingCompetition? review) => review is not null && review.HostInstanceId != global::System.Guid.Empty &&
        review.ObservedHostPosition >= 0 && IsOwner(review.Host) && IsReference(review.Original) &&
        (review.Original.IncomingPosition is null || review.Original.IncomingPosition <= review.ObservedHostPosition);

    public static bool IsDecision(ResolveRegisteredNativeRatingCompetition? request) =>
        request is { Access.Enrollment: not null, Review: { }, Local: { } } && request.DecisionId != global::System.Guid.Empty &&
        IsReview(request.Review) && IsOwner(request.Local) && (request.Choice is
            global::BeetsMan.Host.Contracts.V1.RegisteredNativeAppConflictChoice.KeepHost or
            global::BeetsMan.Host.Contracts.V1.RegisteredNativeAppConflictChoice.KeepLocal) &&
        request.DecisionId != request.Review.Original.Author?.Operation.OperationId &&
        request.DecisionId != request.Review.Original.IncomingOperationId;

    public static string Fingerprint(RegisteredNativeRatingCompetition review) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(review, Default.RegisteredNativeRatingCompetition)));

    public static string Fingerprint(ResolveRegisteredNativeRatingCompetition request) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(request, Default.ResolveRegisteredNativeRatingCompetition)));

    public static bool IsSettlement(ResolveRegisteredNativeRatingCompetition request, global::System.Guid recipient, RegisteredNativeRatingSettlement? settlement)
    {
        if (!IsDecision(request) || settlement is null || !IsOwner(settlement.Accepted) || settlement.Decision != new NativeReplicaOperationKey(
            request.Access.Enrollment.LibraryId, request.Access.Enrollment.AgreementId, recipient, request.DecisionId) ||
            !string.Equals(settlement.DecisionDigest, Fingerprint(request), StringComparison.Ordinal) || settlement.HostPosition < request.Review.ObservedHostPosition)
            return false;
        if (request.Choice == global::BeetsMan.Host.Contracts.V1.RegisteredNativeAppConflictChoice.KeepHost)
            return settlement.Accepted == request.Review.Host;
        return settlement.HostPosition > request.Review.ObservedHostPosition && settlement.Accepted.ItemRevision > request.Review.Host.ItemRevision &&
            (request.Local.Accepted is null ? settlement.Accepted.Accepted is null : settlement.Accepted.Accepted is { } rating &&
                rating.Rating == request.Local.Accepted.Rating && rating.AcceptedTrackRevision == settlement.Accepted.ItemRevision);
    }

    public static bool IsPublication(RegisteredNativeRatingResolutionPublication? publication, global::System.Guid library, long position) =>
        publication is { Settlement: { Decision: { } decision } receipt } && decision.LibraryId == library &&
        publication.StableTrackId != global::System.Guid.Empty && publication.HostInstanceId != global::System.Guid.Empty &&
        receipt.HostPosition == position && decision.AgreementId != global::System.Guid.Empty && decision.OriginInstanceId != global::System.Guid.Empty &&
        decision.OperationId != global::System.Guid.Empty && NativeReplicaEnrollmentProtocol.IsScopeDigest(receipt.DecisionDigest) &&
        IsOwner(publication.Before) && IsOwner(receipt.Accepted) && receipt.Accepted.ItemRevision > publication.Before.ItemRevision;
}
