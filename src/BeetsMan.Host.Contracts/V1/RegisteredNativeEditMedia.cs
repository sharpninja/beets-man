using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BeetsMan.Host.Contracts.V1;

/// <summary>Identifies one approved Item audio generation by the existing committed Host receipt and exact authored bytes.</summary>
/// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-durable-reconciliation keeps media progress independent of the native metadata receipt.</remarks>
public sealed record RegisteredNativeEditMediaReference(RegisteredNativeEditReceipt Metadata, Guid StableItemId, NativeImportedMedia Media);

/// <summary>Appends one bounded exact range to an authorized original authored media generation.</summary>
public sealed record UploadRegisteredNativeEditMediaRange(RegisteredNativeEditAccess Access, RegisteredNativeEditMediaReference Reference,
    long Offset, byte[] Bytes, string Sha256);

/// <summary>Reads one verified range after the Host retains the complete authored generation.</summary>
public sealed record ReadRegisteredNativeEditMediaRange(RegisteredNativeEditAccess Access, RegisteredNativeEditMediaReference Reference, long Offset);

/// <summary>Attests durable progress for one immutable uploaded file independently of metadata acceptance.</summary>
public sealed record RegisteredNativeEditMediaProgress(RegisteredNativeEditMediaReference Reference, long VerifiedBytes, string PrefixSha256, bool Complete);

/// <summary>Returns the exact owning range and digest under the recipient's live Registered agreement.</summary>
public sealed record RegisteredNativeEditMediaRange(RegisteredNativeEditMediaReference Reference, long Offset, byte[] Bytes, string Sha256);

/// <summary>Defines bounded ranges and deterministic storage identity for Registered edit audio.</summary>
/// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-mutual-enrollment binds every byte to the exact registered scope and committed host position.</remarks>
public static class RegisteredNativeEditMediaProtocol
{
    public const string UploadPattern = "/api/v1/libraries/{libraryId:guid}/native-replica-edits/media/upload";
    public const string RangePattern = "/api/v1/libraries/{libraryId:guid}/native-replica-edits/media/range";

    public static string UploadPath(Guid library) => $"api/v1/libraries/{library:D}/native-replica-edits/media/upload";

    public static string RangePath(Guid library) => $"api/v1/libraries/{library:D}/native-replica-edits/media/range";

    /// <summary>Checks the account-independent structure before looking up the authoritative saved operation.</summary>
    public static bool IsReference(RegisteredNativeEditMediaReference? reference) =>
        reference is { Metadata: { AuthorPosition: > 0, HostPosition: > 0, HostNativeRevision: > 0 } original, Media: { Length: > 0 } media } &&
        original.LibraryId != Guid.Empty && original.AgreementId != Guid.Empty && original.OriginInstanceId != Guid.Empty &&
        original.OperationId != Guid.Empty && reference.StableItemId != Guid.Empty &&
        NativeReplicaMedia.IsDigest(original.OriginalApprovalDigest) && NativeReplicaMedia.IsSafeRelativePath(media.RelativePath) &&
        NativeReplicaMedia.IsDigest(media.Sha256) && (media.PreviousSha256 is null || NativeReplicaMedia.IsDigest(media.PreviousSha256));

    /// <summary>Returns the deterministic contained spool key for the full immutable publication reference.</summary>
    public static Guid TransferId(RegisteredNativeEditMediaReference reference) => new(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(reference, RegisteredNativeEditMediaJson.Default.RegisteredNativeEditMediaReference)).AsSpan(0, 16));

    /// <summary>Checks the exact payload and boundaries of a range without opening a file.</summary>
    public static bool IsRange(RegisteredNativeEditMediaReference reference, long offset, byte[]? bytes, string? sha256) =>
        IsOffset(reference, offset) && bytes is not null &&
        bytes.Length == Math.Min(NativeReplicaMedia.RangeBytes, reference.Media.Length - offset) &&
        NativeReplicaMedia.IsDigest(sha256) &&
        string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), sha256, StringComparison.Ordinal);

    /// <summary>Checks aligned offsets and prevents ending beyond the approved source.</summary>
    public static bool IsOffset(RegisteredNativeEditMediaReference reference, long offset) =>
        offset >= 0 && offset < reference.Media.Length && offset % NativeReplicaMedia.RangeBytes == 0;

    /// <summary>Checks the returned progress against the same immutable file generation.</summary>
    public static bool IsProgress(RegisteredNativeEditMediaReference reference, RegisteredNativeEditMediaProgress progress) =>
        reference == progress.Reference && progress.VerifiedBytes >= 0 && progress.VerifiedBytes <= reference.Media.Length &&
        NativeReplicaMedia.IsDigest(progress.PrefixSha256) &&
        (progress.VerifiedBytes == reference.Media.Length
            ? progress.Complete && string.Equals(progress.PrefixSha256, reference.Media.Sha256, StringComparison.Ordinal)
            : !progress.Complete && progress.VerifiedBytes % NativeReplicaMedia.RangeBytes == 0);
}

/// <summary>Uses bounded strongly typed edit audio transport in trimmed desktop builds.</summary>
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(RegisteredNativeEditMediaReference))]
[JsonSerializable(typeof(RegisteredNativeEditMediaRange))]
[JsonSerializable(typeof(RegisteredNativeEditMediaProgress))]
[JsonSerializable(typeof(UploadRegisteredNativeEditMediaRange))]
[JsonSerializable(typeof(ReadRegisteredNativeEditMediaRange))]
public sealed partial class RegisteredNativeEditMediaJson : JsonSerializerContext;
