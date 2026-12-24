using System.Text.Json;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.PeerSync;

/// <summary>Checks full metadata evidence for the distinct Keep Local supersession protocol.</summary>
internal static class DirectNativeKeepLocalEvidence
{
    internal static bool IsOffer(DirectNativeLocalResolutionOffer? offer) => offer is { Version: 1, Expected: { Scope: { } scope } token,
            LocalValue: { NativeKey: > 0, Fields: not null } local } && scope.IsValid() && token.ConflictId != Guid.Empty &&
        token.LocalCatalogId != Guid.Empty && token.IncomingOperationId != Guid.Empty && token.IncomingPosition > 0 &&
        IsDigest(token.AuthoredFrameDigest) && IsDigest(token.AuthorApprovalDigest) && IsDigest(token.RecipientApprovalDigest) &&
        IsDigest(token.HeldObservationDigest) && offer.StableEntityId != Guid.Empty && offer.LocalNativeRevision is > 0 and < long.MaxValue &&
        local.Kind is NativeEntityKind.Item or NativeEntityKind.Album && IsDigest(local.IdentityDigest) && offer.StableAlbumId != Guid.Empty &&
        (local.AlbumNativeKey is null) == (offer.StableAlbumId is null) && local.Fields.All(field => field is not null);

    internal static NativeReplicaOperationKey AuthorOperation(DirectNativeMetadataConflictToken expected) =>
        new(expected.Scope.LibraryId, expected.Scope.AgreementId, expected.Scope.AuthorInstanceId, expected.ConflictId);

    internal static bool IsResult(DirectNativeLocalResolutionOffer offer, DirectNativeLocalResolutionResult? result)
    {
        if (result is not { Version: 1 } || result.Expected != offer.Expected ||
            !string.Equals(result.OfferDigest, DirectNativeLocalResolutionJson.Digest(offer), StringComparison.Ordinal))
            return false;
        return result.Status switch
        {
            DirectNativeLocalResolutionStatus.Competing => result.AuthorVerification is null && result.AuthorNativeRevision is null or > 0 &&
                (result.CompetingValue is null || result.CompetingValue.Kind == offer.LocalValue.Kind && result.CompetingValue.Fields is not null),
            DirectNativeLocalResolutionStatus.Superseded => result is { AuthorNativeRevision: > 0, CompetingValue: null,
                AuthorVerification: { File: null, Mutation: { Record: { } record, WasRemoved: false } mutation } verification } &&
                verification.Operation == AuthorOperation(offer.Expected) && IsDigest(verification.ApprovedIntentDigest) &&
                mutation.OwningOperation == verification.Operation && mutation.Kind == record.Kind && mutation.NativeKey == record.NativeKey &&
                string.Equals(mutation.OwningApprovalDigest, verification.ApprovedIntentDigest, StringComparison.Ordinal) &&
                (record.AlbumNativeKey is null) == (offer.StableAlbumId is null) && EquivalentMetadata(offer.LocalValue, record),
            _ => false
        };
    }

    internal static DirectNativeSupersession Confirmation(DirectNativeLocalResolutionResult result) => new(result.Expected.Scope,
        result.Expected.IncomingOperationId, result.Expected.ConflictId, result.Expected.IncomingPosition, result.OfferDigest,
        DirectNativeLocalResolutionJson.Digest(result));

    internal static NativeEntityRecord Translate(NativeEntityRecord requested, NativeEntityRecord owner, long? album) => requested with
    {
        NativeKey = owner.NativeKey,
        IdentityDigest = owner.IdentityDigest,
        AlbumNativeKey = album,
        Fields = [.. requested.Fields.Where(field => field.Name is not ("added" or "mtime"))
            .Concat(owner.Fields.Where(field => field.Name is "added" or "mtime")).OrderBy(field => field.Name, StringComparer.Ordinal)]
    };

    internal static bool ExactValue(NativeEntityRecord first, NativeEntityRecord second) =>
        JsonSerializer.SerializeToUtf8Bytes(first, NativeWorkerJson.Default.NativeEntityRecord).AsSpan()
            .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(second, NativeWorkerJson.Default.NativeEntityRecord));

    private static bool EquivalentMetadata(NativeEntityRecord requested, NativeEntityRecord actual) =>
        actual.Fields is not null && ExactValue(Translate(requested, actual, actual.AlbumNativeKey), actual);

    private static bool IsDigest(string? value) => NativeReplicaEnrollmentProtocol.IsScopeDigest(value);
}
