using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.PeerSync;

/// <summary>Transmits the exact local choice for one held rating to the authenticated original author.</summary>
internal sealed record DirectNativeRatingResolutionOffer(int Version, Guid ResolutionOperationId, DirectNativeRatingConflictToken Expected);

/// <summary>Returns the independently observed newer author value or verified replacement rating.</summary>
internal sealed record DirectNativeRatingResolutionResult(int Version, Guid ResolutionOperationId, DirectNativeRatingConflictToken Expected,
    string OfferDigest, DirectNativeRatingResolutionState State, DirectNativeRatingConflictOwner Author);

/// <summary>Resumes rating delivery from a single original slot replaced by distinct durable author evidence.</summary>
internal sealed record DirectNativeRatingSupersession(DirectNativeEditScope Scope, long Position, Guid OriginalOperationId, string DeliveryDigest,
    Guid ResolutionOperationId, string ResultDigest);

[JsonSerializable(typeof(DirectNativeRatingResolutionOffer))]
[JsonSerializable(typeof(DirectNativeRatingResolutionResult))]
[JsonSerializable(typeof(DirectNativeRatingResolutionReceipt))]
[JsonSerializable(typeof(DirectNativeRatingSupersession))]
internal sealed partial class DirectNativeRatingResolutionJson : JsonSerializerContext
{
    internal static bool IsOwner(DirectNativeRatingConflictOwner? owner) => owner is { ItemRevision: > 0 } &&
        (owner.Accepted is null || owner.Accepted.IsValid() && owner.Accepted.AcceptedTrackRevision <= owner.ItemRevision);

    internal static bool IsOffer(DirectNativeRatingResolutionOffer? offer) => offer is
        { Version: 1, Expected.Scope: { } scope, ResolutionOperationId: var operation } && operation != global::System.Guid.Empty && scope.IsValid() &&
        offer.Expected.LocalCatalogId != global::System.Guid.Empty && offer.Expected.StableTrackId != global::System.Guid.Empty && offer.Expected.Position > 0 &&
        offer.Expected.OriginalOperationId != global::System.Guid.Empty && operation != offer.Expected.OriginalOperationId &&
        NativeReplicaEnrollmentProtocol.IsScopeDigest(offer.Expected.DeliveryDigest) && offer.Expected.AuthorCompetitionDigest is null &&
        IsOwner(offer.Expected.Local);

    internal static string Digest(DirectNativeRatingResolutionOffer offer) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(offer, Default.DirectNativeRatingResolutionOffer)));

    internal static string Digest(DirectNativeRatingResolutionResult result) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(result, Default.DirectNativeRatingResolutionResult)));

    internal static DirectNativeRatingSupersession Confirmation(DirectNativeRatingResolutionResult result) => new(result.Expected.Scope,
        result.Expected.Position, result.Expected.OriginalOperationId, result.Expected.DeliveryDigest, result.ResolutionOperationId, Digest(result));

    internal static bool Matches(DirectNativeRatingResolutionOffer offer, DirectNativeRatingResolutionResult? result) =>
        IsOffer(offer) && result is { Version: 1 } && result.ResolutionOperationId == offer.ResolutionOperationId && result.Expected == offer.Expected &&
        string.Equals(result.OfferDigest, Digest(offer), StringComparison.Ordinal) && IsOwner(result.Author) && (result.State switch
        {
            global::BeetsMan.Desktop.Application.PeerSync.DirectNativeRatingResolutionState.AuthorSuperseded =>
                result.Author.Accepted == offer.Expected.Local.Accepted,
            global::BeetsMan.Desktop.Application.PeerSync.DirectNativeRatingResolutionState.Competing => true,
            _ => false
        });
}
