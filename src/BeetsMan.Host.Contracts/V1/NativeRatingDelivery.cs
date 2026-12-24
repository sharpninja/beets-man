using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BeetsMan.Host.Contracts.V1;

/// <summary>Carries one original accepted app-owned rating already committed on an approved native replica.</summary>
/// <remarks>2026-12-05: FR-LIBRARY-003#ac-rating-batch and FR-LIBRARYREPLICA-001#ac-durable-reconciliation retain absent versus explicitly cleared stars and author order.</remarks>
public sealed record NativeRatingDelivery(int Version, NativeReplicaOperationKey Operation, Guid AuthorCatalogId, Guid SnapshotId, Guid RecipientInstanceId,
    Guid StableTrackId, long Position, long AgreementRevision, string ScopeDigest,
    NativeAcceptedTrackRating? Before, NativeAcceptedTrackRating Accepted,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? PredecessorOperationId = null);

/// <summary>Submits an original Desktop native rating under its verified Registered Host baseline.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment binds the submitted nullable app record to the exact baseline, agreement and author.</remarks>
public sealed record SubmitRegisteredNativeRating(RegisteredNativeEditAccess Access, NativeRatingDelivery Rating);

/// <summary>Records the original rated item, accepted Host state and both independently owned transport positions.</summary>
/// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories separates per-replica delivery order from the actual native revision and Host feed.</remarks>
public sealed record RegisteredNativeRatingReceipt(NativeReplicaOperationKey Operation, Guid StableTrackId, long AuthorPosition,
    long HostPosition, string SourceDigest, NativeAcceptedTrackRating Accepted);

/// <summary>Replicates a precise app-owned rating update with the prior version observed on the Host.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation distinguishes authoritative competing values and recognizes the exact author's own effect.</remarks>
public sealed record RegisteredNativeRatingPublication(RegisteredNativeRatingReceipt Receipt, NativeRatingDelivery Author, NativeAcceptedTrackRating? HostBefore);

/// <summary>Validates and fingerprints the immutable ordered native rating sidecar.</summary>
/// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract never carries media, physical key identity from another replica, or an unsigned destination.</remarks>
public static class NativeRatingDeliveryProtocol
{
    public const string RegisteredSubmitPattern = "/api/v1/libraries/{libraryId:guid}/native-replica-edits/rating";
    public static string RegisteredSubmitPath(Guid libraryId) => $"api/v1/libraries/{libraryId:D}/native-replica-edits/rating";

    /// <summary>Validates the scoped original accepted rating, author order and independent prior version.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-003#ac-track-rating refuses bad scopes, unknown ratings and nonadvancing author effects.</remarks>
    public static bool IsValid(NativeRatingDelivery? value) =>
        value is { Version: 1, Operation: { } key, Position: > 0, AgreementRevision: > 0, Accepted: { } accepted } && accepted.IsValid() &&
        key.LibraryId != Guid.Empty && key.AgreementId != Guid.Empty && key.OriginInstanceId != Guid.Empty && key.OperationId != Guid.Empty &&
        value.AuthorCatalogId != Guid.Empty && value.SnapshotId != Guid.Empty && value.StableTrackId != Guid.Empty &&
        value.RecipientInstanceId != Guid.Empty && value.RecipientInstanceId != key.OriginInstanceId &&
        NativeReplicaEnrollmentProtocol.IsScopeDigest(value.ScopeDigest) && value.PredecessorOperationId != Guid.Empty && value.PredecessorOperationId != key.OperationId &&
        (value.Before is null ? value.PredecessorOperationId is null : value.Before.IsValid() && value.Before.AcceptedTrackRevision < accepted.AcceptedTrackRevision);

    /// <summary>Computes the exact original scoped Desktop rating fingerprint used by its replay receipt.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation distinguishes a changed replay even when it requests the same stars.</remarks>
    public static string Digest(NativeRatingDelivery input) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(input, NativeRatingDeliveryJson.Default.NativeRatingDelivery)));

    /// <summary>Checks authoritative receipt and original author scope, rating and positions.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation prevents a mismatched receipt from acknowledging other approved work.</remarks>
    public static bool IsReceipt(NativeRatingDelivery author, RegisteredNativeRatingReceipt? receipt) => IsValid(author) &&
        receipt is { HostPosition: > 0, Accepted: { } accepted } && accepted.IsValid() && accepted.Rating == author.Accepted.Rating &&
        receipt.Operation == author.Operation && receipt.StableTrackId == author.StableTrackId && receipt.AuthorPosition == author.Position &&
        string.Equals(receipt.SourceDigest, Digest(author), StringComparison.Ordinal);
}

/// <summary>Serializes typed native rating approvals and feed effects without reflection.</summary>
/// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract retains explicit null stars in trimmed desktop deployments.</remarks>
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(NativeRatingDelivery))]
[JsonSerializable(typeof(SubmitRegisteredNativeRating))]
[JsonSerializable(typeof(RegisteredNativeRatingReceipt))]
[JsonSerializable(typeof(RegisteredNativeRatingPublication))]
public sealed partial class NativeRatingDeliveryJson : JsonSerializerContext;
