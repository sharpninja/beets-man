using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using BeetsMan.Desktop.Application.PeerSync;

namespace BeetsMan.Desktop.Adapters.PeerSync;

/// <summary>Offers the whole explicitly reviewed app-owned group, including the exact local owner revisions.</summary>
internal sealed record DirectNativeAppResolutionOffer(int Version, Guid ResolutionOperationId, DirectNativeAppRecordConflictToken Expected,
    ImmutableArray<DirectNativeAppRecordEdition> LocalGroup);

/// <summary>Returns the original author's verified replacement or independently observed competing group.</summary>
internal sealed record DirectNativeAppResolutionResult(int Version, Guid ResolutionOperationId, DirectNativeAppRecordConflictToken Expected,
    string OfferSha256, DirectNativeAppRecordResolutionState State, ImmutableArray<DirectNativeAppRecordEdition> AuthorGroup);

/// <summary>Resumes the original app-owned stream without claiming it applied a superseded group.</summary>
internal sealed record DirectNativeAppSupersession(DirectNativeEditScope Scope, long PreviousRevision, long CatalogRevision, string OriginalFrameSha256,
    Guid ResolutionOperationId, string ResultSha256);

[JsonSerializable(typeof(DirectNativeAppResolutionOffer))]
[JsonSerializable(typeof(DirectNativeAppResolutionResult))]
[JsonSerializable(typeof(DirectNativeAppSupersession))]
internal sealed partial class DirectNativeAppResolutionJson : JsonSerializerContext
{
    internal static string Digest(DirectNativeAppResolutionOffer offer) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(offer, Default.DirectNativeAppResolutionOffer)));

    internal static string Digest(DirectNativeAppResolutionResult result) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(result, Default.DirectNativeAppResolutionResult)));

    internal static DirectNativeAppSupersession Confirmation(DirectNativeAppResolutionResult result) => new(result.Expected.Scope,
        result.Expected.PreviousRevision, result.Expected.IncomingRevision, result.Expected.FrameSha256, result.ResolutionOperationId, Digest(result));

    internal static bool Matches(DirectNativeAppResolutionOffer offer, DirectNativeAppResolutionResult? result) => result is { Version: 1 } &&
        result.ResolutionOperationId == offer.ResolutionOperationId && result.Expected == offer.Expected &&
        string.Equals(result.OfferSha256, Digest(offer), StringComparison.Ordinal) && !result.AuthorGroup.IsDefaultOrEmpty &&
        result.AuthorGroup.Length == offer.LocalGroup.Length && result.AuthorGroup.Zip(offer.LocalGroup).All(pair =>
            pair.First is { OwnerRevision: >= 0 } && pair.Second is not null &&
            pair.First.RecordId == pair.Second.RecordId && pair.First.Kind == pair.Second.Kind) &&
        result.State is global::BeetsMan.Desktop.Application.PeerSync.DirectNativeAppRecordResolutionState.AuthorSuperseded or
            global::BeetsMan.Desktop.Application.PeerSync.DirectNativeAppRecordResolutionState.Competing;
}
