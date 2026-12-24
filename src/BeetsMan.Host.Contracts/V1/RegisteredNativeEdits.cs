using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BeetsMan.Host.Contracts.V1;

/// <summary>Identifies the exact accepted local native baseline and active Registered Host enrollment.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume binds each authorized native feed request to the captured and locally verified baseline.</remarks>
public sealed record RegisteredNativeEditAccess(NativeReplicaEnrollmentAccess Enrollment, Guid SnapshotId, Guid LocalCatalogId,
    long StartingCheckpoint, string ManifestDigest, string LocalApprovalDigest);

/// <summary>Retains an immutable authored metadata-only edit and the owning native outcome independently verified on the author.</summary>
/// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract preserves the original version, physical attribution and stable Album references while remapping local IDs.</remarks>
public sealed record RegisteredNativeAuthorEdit(int Version, long Position, NativeApprovedOperation Approval, NativeMutationReadback Readback,
    long AcceptedNativeRevision, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? BeforeAlbumContextId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? AcceptedAlbumContextId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NativeImportedMedia? ImportMedia = null);

/// <summary>Submits one immutable approved Desktop outbox position under its active Registered Host baseline.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation reuses the original authenticated approval on retry.</remarks>
public sealed record SubmitRegisteredNativeEdit(RegisteredNativeEditAccess Access, RegisteredNativeAuthorEdit Edit);

/// <summary>Returns the original Host publication receipt for one accepted Desktop operation.</summary>
/// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories keeps native accepted revision, host feed checkpoint and author outbox position independent.</remarks>
public sealed record RegisteredNativeEditReceipt(Guid LibraryId, Guid AgreementId, Guid OriginInstanceId, Guid OperationId,
    long AuthorPosition, long HostPosition, long HostNativeRevision, string OriginalApprovalDigest);

/// <summary>Carries an exact authenticated Host metadata effect with its original author provenance.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation allows the originating desktop to recognize its own accepted effect and other replicas to verify translated before values.</remarks>
public sealed record RegisteredNativeEditPublication(RegisteredNativeEditReceipt Receipt, RegisteredNativeAuthorEdit Author,
    NativeApprovedOperation HostApproval, NativeMutationReadback HostReadback);

/// <summary>Requests one ordered position after the receiving Desktop's verified Host cursor.</summary>
/// <remarks>2026-12-05: FR-RECORDS-001#ac-replicate shares one real ordered Host cursor across native and retained app-owned effects.</remarks>
public sealed record ReadRegisteredNativeEdit(RegisteredNativeEditAccess Access, long AfterPosition);

/// <summary>Returns one contiguous native or retained application publication, or an empty current window.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation never skips a Host position while the corresponding owning effect is pending.</remarks>
public sealed record RegisteredNativeEditPage(Guid LibraryId, Guid AgreementId, Guid SnapshotId, Guid RecipientInstanceId,
    long AfterPosition, long ThroughPosition, long HeadPosition,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RegisteredNativeEditPublication? Native = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CatalogFeedRevision? Ordinary = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RegisteredNativeRatingPublication? Rating = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RegisteredNativeListenerPublication? Listener = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RegisteredNativePlaylistPublication? Playlist = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RegisteredNativeRatingResolutionPublication? RatingResolution = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RegisteredNativePlaylistRecipientPublication? PlaylistRecipientSettlement = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RegisteredNativeMetadataSettlementPublication? MetadataSettlement = null);

/// <summary>Addresses the authorized native-only Registered Host reconciliation endpoints.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment keeps full native metadata behind its approved baseline and exact recipient.</remarks>
public static class RegisteredNativeEditRoutes
{
    public const string SubmitPattern = "/api/v1/libraries/{libraryId:guid}/native-replica-edits/submit";
    public const string ReadPattern = "/api/v1/libraries/{libraryId:guid}/native-replica-edits/next";
    public const string ConflictPattern = "/api/v1/libraries/{libraryId:guid}/native-replica-edits/conflict";
    public static string SubmitPath(Guid libraryId) => $"api/v1/libraries/{libraryId:D}/native-replica-edits/submit";
    public static string ReadPath(Guid libraryId) => $"api/v1/libraries/{libraryId:D}/native-replica-edits/next";
    public static string ConflictPath(Guid libraryId) => $"api/v1/libraries/{libraryId:D}/native-replica-edits/conflict";
}

/// <summary>Provides typed Registered Host metadata messages and deterministic replay identity.</summary>
/// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract encodes the complete original proof in self-contained trimmed deployments.</remarks>
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(SubmitRegisteredNativeEdit))]
[JsonSerializable(typeof(RegisteredNativeEditReceipt))]
[JsonSerializable(typeof(RegisteredNativeEditPublication))]
[JsonSerializable(typeof(ReadRegisteredNativeEdit))]
[JsonSerializable(typeof(RegisteredNativeEditPage))]
[JsonSerializable(typeof(ReadRegisteredNativeEditConflict))]
[JsonSerializable(typeof(RegisteredNativeEditConflictReadback))]
public sealed partial class RegisteredNativeEditJson : JsonSerializerContext
{
    /// <summary>Hashes the immutable author body and its exact submitted baseline binding.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation refuses a changed author operation, Album reference or scope on retry.</remarks>
    public static string Fingerprint(SubmitRegisteredNativeEdit submission) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(submission, Default.SubmitRegisteredNativeEdit)));
}

/// <summary>Validates and remaps physical identity without changing the author's editable values.</summary>
/// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract separates local beets identity and readback clocks from complete approved metadata.</remarks>
public static class NativeMetadataReplicaValues
{
    /// <summary>Allows a same-path metadata write or catalog-only removal of an exact existing Item.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review separates native catalog deletion from approval to change audio.</remarks>
    public static bool IsCatalogOnlyIntent(NativeApplyIntent intent) =>
        intent.Restoration is null && intent.FileEffect is null && (intent.Accepted is { } accepted
            ? intent.Before is null || string.Equals(intent.Before.RelativeAudioPath, accepted.RelativeAudioPath, StringComparison.Ordinal)
            : intent.TargetKind == NativeEntityKind.Item && intent.Before is { Kind: NativeEntityKind.Item, NativeKey: > 0 } before &&
                intent.ExpectedNativeRevision is > 0 and < long.MaxValue && NativeReplicaEnrollmentProtocol.IsScopeDigest(before.IdentityDigest));

    /// <summary>Compares authored metadata across replicas without comparing physical identity or stock timestamps.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract preserves the complete before state and distinguishes a removal from an upsert.</remarks>
    public static bool SameEditableValues(NativeEntityRecord? first, NativeEntityRecord? second)
    {
        if (first is null || second is null)
            return first is null && second is null;
        var one = Translate(first, null, null, null, null);
        var two = Translate(second, null, null, null, null);
        return one.Fields.SequenceEqual(two.Fields) && (one with { Fields = two.Fields }) == two;
    }

    /// <summary>Replaces only scope-local IDs and stock timestamps in a replica operation.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation keeps every approved editable field in the receiver's full before comparison.</remarks>
    public static NativeEntityRecord Translate(NativeEntityRecord original, long? nativeKey, string? identityDigest, long? albumKey,
        NativeEntityRecord? observed) => original with
    {
        NativeKey = nativeKey ?? 0, IdentityDigest = identityDigest ?? string.Empty, AlbumNativeKey = albumKey,
        Fields = [.. original.Fields.Where(field => field.Name is not ("added" or "mtime"))
            .Concat(observed?.Fields.Where(field => field.Name is "added" or "mtime") ?? []).OrderBy(field => field.Name, StringComparer.Ordinal)]
    };
}
