using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BeetsMan.Host.Contracts.V1;

/// <summary>Pins an authenticated Host position and complete published playlist group.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation recognizes both authored publications and authenticated recipient replacements.</remarks>
public sealed record RegisteredNativePlaylistRecipientSource(NativeReplicaOperationKey Operation, Guid HostInstanceId,
    long HostPosition, string PublicationDigest);

public sealed record ReadRegisteredNativePlaylistRecipientConflict(RegisteredNativeEditAccess Access,
    RegisteredNativePlaylistRecipientSource Original);

/// <summary>Returns the live Host incumbents in the order of the exact held publication.</summary>
public sealed record RegisteredNativePlaylistRecipientReview(RegisteredNativePlaylistRecipientSource Original,
    long ObservedHostPosition, RegisteredPlaylistIncumbent[] Host);

/// <summary>Approves the full receiver decision with its independent attached catalog and enrollment.</summary>
public sealed record ResolveRegisteredNativePlaylistRecipientConflict(RegisteredNativeEditAccess Access, Guid RecipientInstanceId,
    RegisteredNativePlaylistRecipientReview Review, RegisteredPlaylistIncumbent[] Local, Guid DecisionId,
    RegisteredNativeAppConflictChoice Choice);

/// <summary>Records one verified recipient decision and its optional replacement without allocating an author position.</summary>
public sealed record RegisteredNativePlaylistRecipientReceipt(NativeReplicaOperationKey Decision, string DecisionDigest,
    long HostPosition, RegisteredPlaylistIncumbent[] Accepted, RegisteredNativePlaylistChange[] Published);

/// <summary>Publishes a Keep Local replacement under its real decision and one new Host feed position.</summary>
public sealed record RegisteredNativePlaylistRecipientPublication(RegisteredNativePlaylistRecipientSource Original,
    RegisteredNativePlaylistRecipientReceipt Receipt);

/// <summary>Validates exact Registered playlist competition evidence and separately identifies the resulting Host publication.</summary>
/// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract preserves the ordinary native playlist feed and scopes receiver resolution independently.</remarks>
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(RegisteredNativePlaylistRecipientSource))]
[JsonSerializable(typeof(RegisteredNativePlaylistChange[]))]
[JsonSerializable(typeof(RegisteredPlaylistIncumbent[]))]
[JsonSerializable(typeof(ReadRegisteredNativePlaylistRecipientConflict))]
[JsonSerializable(typeof(RegisteredNativePlaylistRecipientReview))]
[JsonSerializable(typeof(ResolveRegisteredNativePlaylistRecipientConflict))]
[JsonSerializable(typeof(RegisteredNativePlaylistRecipientReceipt))]
[JsonSerializable(typeof(RegisteredNativePlaylistRecipientPublication))]
public sealed partial class RegisteredNativePlaylistRecipientJson : JsonSerializerContext
{
    public const string ReadPattern = "/api/v1/libraries/{libraryId:guid}/native-replica-edits/playlists/recipient-conflict";
    public const string ResolvePattern = "/api/v1/libraries/{libraryId:guid}/native-replica-edits/playlists/recipient-resolve";
    public static string ReadPath(global::System.Guid library) => $"api/v1/libraries/{library:D}/native-replica-edits/playlists/recipient-conflict";
    public static string ResolvePath(global::System.Guid library) => $"api/v1/libraries/{library:D}/native-replica-edits/playlists/recipient-resolve";

    public static RegisteredNativePlaylistRecipientSource Identify(RegisteredNativePlaylistPublication publication) => new(
        publication.Receipt.Operation with { OperationId = publication.Resolution?.Request.DecisionId ?? publication.Receipt.Operation.OperationId },
        publication.Delivery.HostInstanceId, publication.Receipt.HostPosition, Digest(publication, RegisteredNativePlaylistJson.Default.RegisteredNativePlaylistPublication));

    public static RegisteredNativePlaylistRecipientSource Identify(RegisteredNativePlaylistRecipientPublication publication) => new(
        publication.Receipt.Decision, publication.Original.HostInstanceId, publication.Receipt.HostPosition,
        Digest(publication, Default.RegisteredNativePlaylistRecipientPublication));

    public static bool IsSource(RegisteredNativePlaylistRecipientSource? source) =>
        source is { Operation: { } operation, HostPosition: > 0 } && IsOperation(operation) &&
        source.HostInstanceId != global::System.Guid.Empty && source.HostInstanceId != operation.OriginInstanceId &&
        NativeReplicaEnrollmentProtocol.IsScopeDigest(source.PublicationDigest);

    public static bool IsReview(RegisteredNativePlaylistRecipientReview? review) =>
        review is { Original: { } source, Host.Length: > 0 } && IsSource(source) &&
        review.ObservedHostPosition >= source.HostPosition && ValidIncumbents(review.Host) &&
        review.Host.All(value => value.Edition is not null);

    public static bool IsDecision(ResolveRegisteredNativePlaylistRecipientConflict? request) =>
        request is { Access.Enrollment: { } enrollment, Review: { } review, Local: { } local } && IsReview(review) &&
        review.Original.Operation.LibraryId == enrollment.LibraryId && review.Original.HostPosition > request.Access.StartingCheckpoint &&
        request.RecipientInstanceId != global::System.Guid.Empty && request.RecipientInstanceId != review.Original.Operation.OriginInstanceId &&
        request.RecipientInstanceId != review.Original.HostInstanceId && request.DecisionId != global::System.Guid.Empty &&
        request.DecisionId != review.Original.Operation.OperationId && Enum.IsDefined(request.Choice) && ValidIncumbents(local) &&
        local.Select(value => value.PlaylistId).SequenceEqual(review.Host.Select(value => value.PlaylistId)) &&
        (request.Choice == global::BeetsMan.Host.Contracts.V1.RegisteredNativeAppConflictChoice.KeepHost || local.All(value => value.Edition is not null));

    public static bool IsSettlement(ResolveRegisteredNativePlaylistRecipientConflict request, RegisteredNativePlaylistRecipientReceipt? result) =>
        IsDecision(request) && result is { Published: not null } && result.Decision ==
            new NativeReplicaOperationKey(request.Access.Enrollment.LibraryId, request.Access.Enrollment.AgreementId, request.RecipientInstanceId, request.DecisionId) &&
        string.Equals(result.DecisionDigest, Fingerprint(request), StringComparison.Ordinal) && ValidIncumbents(result.Accepted) &&
        (request.Choice == global::BeetsMan.Host.Contracts.V1.RegisteredNativeAppConflictChoice.KeepHost
            ? result.HostPosition >= request.Review.ObservedHostPosition && result.Published.Length == 0 &&
                RegisteredNativePlaylistConflictProtocol.SameEditions(request.Review.Host, result.Accepted)
            : IsPublication(new(request.Review.Original, result), request.Access.Enrollment.LibraryId, result.HostPosition) &&
                result.HostPosition > request.Review.ObservedHostPosition && result.Published.Length == request.Local.Length &&
                result.Published.Zip(request.Review.Host).Zip(request.Local).All(group =>
                {
                    var ((published, host), local) = group;
                    return local.Edition is { } approvedLocal && published.Accepted.PlaylistId == local.PlaylistId &&
                        RegisteredNativePlaylistConflictProtocol.MatchesBefore(host.Edition, published) &&
                        string.Equals(published.Accepted.Name, approvedLocal.Name, StringComparison.Ordinal) &&
                        published.Accepted.Entries.SequenceEqual(approvedLocal.Entries);
                }));

    public static bool IsPublication(RegisteredNativePlaylistRecipientPublication? publication, global::System.Guid library, long position) =>
        publication is { Original: { } original, Receipt: { Decision: { } decision, Published.Length: > 0 } result } &&
        IsSource(original) && IsOperation(decision) && decision.LibraryId == library && decision.LibraryId == original.Operation.LibraryId &&
        decision.OriginInstanceId != original.Operation.OriginInstanceId && decision.OriginInstanceId != original.HostInstanceId &&
        decision.OperationId != original.Operation.OperationId && result.HostPosition == position && position > original.HostPosition &&
        NativeReplicaEnrollmentProtocol.IsScopeDigest(result.DecisionDigest) && ValidIncumbents(result.Accepted) &&
        result.Published.Length == result.Accepted.Length && result.Published.Zip(result.Accepted).All(pair =>
            pair.First is { Accepted: { } accepted } && RegisteredNativePlaylistProtocol.ValidEdition(accepted) &&
            pair.Second.PlaylistId == accepted.PlaylistId && RegisteredNativePlaylistConflictProtocol.ExactEdition(pair.Second.Edition, accepted) &&
            (accepted.Revision == 1 ? pair.First.PreviousDigest is null : NativeReplicaEnrollmentProtocol.IsScopeDigest(pair.First.PreviousDigest)));

    public static string Fingerprint(ResolveRegisteredNativePlaylistRecipientConflict request) =>
        Digest(request, Default.ResolveRegisteredNativePlaylistRecipientConflict);

    private static bool IsOperation(NativeReplicaOperationKey operation) => operation.LibraryId != global::System.Guid.Empty &&
        operation.AgreementId != global::System.Guid.Empty && operation.OriginInstanceId != global::System.Guid.Empty && operation.OperationId != global::System.Guid.Empty;

    private static bool ValidIncumbents(RegisteredPlaylistIncumbent[]? values) => values is { Length: > 0 } &&
        values.All(value => value is not null && value.PlaylistId != global::System.Guid.Empty &&
            (value.Edition is null || RegisteredNativePlaylistProtocol.ValidEdition(value.Edition) && value.Edition.PlaylistId == value.PlaylistId)) &&
        values.Select(value => value.PlaylistId).Distinct().Count() == values.Length;

    private static string Digest<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, type)));
}
