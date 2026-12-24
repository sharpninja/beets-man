using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BeetsMan.Host.Contracts.V1;

/// <summary>Identifies the reviewed Host edition, including a playlist absent in the Host catalog.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation pins both complete competing editions before approving a decision.</remarks>
public sealed record RegisteredPlaylistIncumbent(Guid PlaylistId, RegisteredNativePlaylistEdition? Edition);

/// <summary>Reads the current Host values against the exact original immutable failed author group.</summary>
public sealed record ReadRegisteredNativePlaylistConflict(RegisteredNativeEditAccess Access, RegisteredNativePlaylistDelivery Original);

/// <summary>Returns a scoped current readback only when an original author group would conflict.</summary>
public sealed record RegisteredNativePlaylistCompetition(NativeReplicaOperationKey Operation, long AuthorPosition, string OriginalDigest,
    long HostPosition, RegisteredPlaylistIncumbent[] Host);

/// <summary>Submits an explicit approved resolution of the whole group without rewriting its original operation.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation keeps exact review, original author slot and decision identity distinct.</remarks>
public sealed record ResolveRegisteredNativePlaylistCompetition(RegisteredNativeEditAccess Access, RegisteredNativePlaylistDelivery Original,
    RegisteredNativePlaylistCompetition Review, RegisteredPlaylistIncumbent[] Local, Guid DecisionId, RegisteredNativeAppConflictChoice Choice);

/// <summary>Records whether an authenticated decision emitted a new Host effect and the exact verified resulting editions.</summary>
public sealed record RegisteredNativePlaylistSettlement(RegisteredNativePlaylistReceipt OriginalReceipt, Guid DecisionId,
    RegisteredNativeAppConflictChoice Choice, string DecisionDigest, long ObservedHostPosition, RegisteredPlaylistIncumbent[] Accepted,
    RegisteredNativePlaylistChange[] Published);

/// <summary>Validates all scope and review payloads and fingerprints an immutable playlist decision.</summary>
public static class RegisteredNativePlaylistConflictProtocol
{
    public const string ReadPattern = "/api/v1/libraries/{libraryId:guid}/native-replica-edits/playlists/conflict";
    public const string ResolvePattern = "/api/v1/libraries/{libraryId:guid}/native-replica-edits/playlists/resolve";
    public static string ReadPath(Guid library) => $"api/v1/libraries/{library:D}/native-replica-edits/playlists/conflict";
    public static string ResolvePath(Guid library) => $"api/v1/libraries/{library:D}/native-replica-edits/playlists/resolve";

    public static bool IsReview(RegisteredNativePlaylistDelivery original, RegisteredNativePlaylistCompetition? review) =>
        RegisteredNativePlaylistProtocol.IsValid(original) && review is { HostPosition: > 0 } && review.Operation == original.Operation &&
        review.AuthorPosition == original.AuthorPosition &&
        string.Equals(review.OriginalDigest, RegisteredNativePlaylistProtocol.Digest(original), StringComparison.Ordinal) &&
        IsEditionVector(original, review.Host) && review.Host.Zip(original.Changes).Any(pair => !MatchesBefore(pair.First.Edition, pair.Second));

    public static bool IsRequest(ResolveRegisteredNativePlaylistCompetition? request) =>
        request is { Original: { } original, Review: { } review } && IsReview(original, review) && IsEditionVector(original, request.Local) &&
        request.DecisionId != Guid.Empty && request.DecisionId != original.Operation.OperationId && Enum.IsDefined(request.Choice) &&
        request.Local.All(incumbent => incumbent.Edition is not null);

    public static bool IsSettlement(ResolveRegisteredNativePlaylistCompetition request, RegisteredNativePlaylistSettlement? result) =>
        IsRequest(request) && result is { OriginalReceipt: { } receipt } &&
        RegisteredNativePlaylistProtocol.IsReceipt(request.Original, receipt) &&
        result.DecisionId == request.DecisionId && result.Choice == request.Choice &&
        string.Equals(result.DecisionDigest, Fingerprint(request), StringComparison.Ordinal) &&
        result.ObservedHostPosition == request.Review.HostPosition && IsEditionVector(request.Original, result.Accepted) &&
        (result.Choice == RegisteredNativeAppConflictChoice.KeepHost
            ? result.Published is { Length: 0 } && receipt.HostPosition == result.ObservedHostPosition &&
                SameEditions(request.Review.Host, result.Accepted)
            : receipt.HostPosition > result.ObservedHostPosition && result.Published?.Length == request.Local.Length &&
                result.Published.Zip(request.Review.Host).Zip(request.Local).Zip(result.Accepted).All(group =>
                {
                    var (((published, host), local), accepted) = group;
                    return published is { Accepted: { } edition } && accepted.Edition is not null &&
                        RegisteredNativePlaylistProtocol.ValidEdition(edition) && edition.PlaylistId == local.PlaylistId &&
                        MatchesBefore(host.Edition, published) && ContentMatches(edition, local.Edition) &&
                        ExactEdition(edition, accepted.Edition);
                }));

    public static bool IsEditionVector(RegisteredNativePlaylistDelivery original, RegisteredPlaylistIncumbent[]? states) =>
        states?.Length == original.Changes.Length && states.Zip(original.Changes).All(pair => pair.First is { } state &&
            state.PlaylistId == pair.Second.Accepted.PlaylistId &&
            (state.Edition is null || state.Edition.PlaylistId == state.PlaylistId && RegisteredNativePlaylistProtocol.ValidEdition(state.Edition)));

    public static bool SameEditions(RegisteredPlaylistIncumbent[] left, RegisteredPlaylistIncumbent[] right) =>
        left.Length == right.Length && left.Zip(right).All(pair => pair.First.PlaylistId == pair.Second.PlaylistId &&
            ExactEdition(pair.First.Edition, pair.Second.Edition));

    public static bool MatchesBefore(RegisteredNativePlaylistEdition? before, RegisteredNativePlaylistChange change) =>
        before is null ? change.Accepted.Revision == 1 && change.PreviousDigest is null :
            before.Revision == change.Accepted.Revision - 1 &&
            string.Equals(RegisteredNativePlaylistProtocol.Digest(before), change.PreviousDigest, StringComparison.Ordinal);

    public static bool ExactEdition(RegisteredNativePlaylistEdition? left, RegisteredNativePlaylistEdition? right) => left is null
        ? right is null : right is not null && string.Equals(RegisteredNativePlaylistProtocol.Digest(left),
            RegisteredNativePlaylistProtocol.Digest(right), StringComparison.Ordinal);

    private static bool ContentMatches(RegisteredNativePlaylistEdition actual, RegisteredNativePlaylistEdition? expected) =>
        expected is not null && actual.PlaylistId == expected.PlaylistId &&
            string.Equals(actual.Name, expected.Name, StringComparison.Ordinal) && actual.Entries.SequenceEqual(expected.Entries);

    public static string Fingerprint(ResolveRegisteredNativePlaylistCompetition request) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(request, RegisteredNativePlaylistConflictJson.Default.ResolveRegisteredNativePlaylistCompetition)));
}

/// <summary>Serializes complete conflict approvals and receipts without reflection.</summary>
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(ReadRegisteredNativePlaylistConflict))]
[JsonSerializable(typeof(RegisteredNativePlaylistCompetition))]
[JsonSerializable(typeof(ResolveRegisteredNativePlaylistCompetition))]
[JsonSerializable(typeof(RegisteredNativePlaylistSettlement))]
public sealed partial class RegisteredNativePlaylistConflictJson : JsonSerializerContext;
