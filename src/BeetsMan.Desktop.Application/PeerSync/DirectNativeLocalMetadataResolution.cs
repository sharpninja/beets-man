using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.PeerSync;

/// <summary>Approves proposing the exact retained local value to the author of the blocked native edit.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation keeps the author position pending until owning supersession is verified.</remarks>
public sealed record KeepDirectNativeLocalMetadata(DirectPeerCatalogTarget Target, DirectNativeMetadataConflictToken Expected)
    : ICommand<DirectNativeLocalResolutionAdmission>;

/// <summary>Indicates that the exact Keep Local approval is durable and ready for authenticated delivery.</summary>
public sealed record DirectNativeLocalResolutionAdmission(Guid ConflictId, Guid IncomingOperationId, long IncomingPosition);

/// <summary>Offers the confirmed recipient's exact retained native value without sending any local filesystem location.</summary>
public sealed record DirectNativeLocalResolutionOffer(int Version, DirectNativeMetadataConflictToken Expected, Guid StableEntityId,
    Guid? StableAlbumId, long LocalNativeRevision, NativeEntityRecord LocalValue);

/// <summary>Distinguishes an independently applied supersession from an author-side competing state.</summary>
public enum DirectNativeLocalResolutionStatus { Superseded = 1, Competing = 2 }

/// <summary>Returns the original author's independently verified operation or the exact newer competing observation.</summary>
public sealed record DirectNativeLocalResolutionResult(int Version, DirectNativeMetadataConflictToken Expected, string OfferDigest,
    DirectNativeLocalResolutionStatus Status, long? AuthorNativeRevision, NativeApplyVerification? AuthorVerification, NativeEntityRecord? CompetingValue);

/// <summary>Identifies the distinct confirmation used to resume after a superseded original position.</summary>
public sealed record DirectNativeSupersession(DirectNativeEditScope Scope, Guid OriginalOperationId, Guid ConflictId, long Position,
    string OfferDigest, string ResultDigest);

/// <summary>Canonically serializes the exact Keep Local proposal, result, and distinct supersession proof.</summary>
[JsonSerializable(typeof(DirectNativeLocalResolutionOffer))]
[JsonSerializable(typeof(DirectNativeLocalResolutionResult))]
[JsonSerializable(typeof(DirectNativeSupersession))]
public sealed partial class DirectNativeLocalResolutionJson : JsonSerializerContext
{
    /// <summary>Hashes the approved full value and scoped review token.</summary>
    public static string Digest(DirectNativeLocalResolutionOffer offer) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(offer, Default.DirectNativeLocalResolutionOffer)));

    /// <summary>Hashes the distinct author confirmation or competing evidence.</summary>
    public static string Digest(DirectNativeLocalResolutionResult result) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(result, Default.DirectNativeLocalResolutionResult)));
}
