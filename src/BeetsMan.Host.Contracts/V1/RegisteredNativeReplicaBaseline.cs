using System.Text.Json.Serialization;

namespace BeetsMan.Host.Contracts.V1;

/// <summary>Requests a byte offset from one approved Registered Host metadata snapshot.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume permits an exact private snapshot to be replayed across interrupted requests.</remarks>
public sealed record RegisteredNativeReplicaBaselineRead(Guid AgreementId, long AgreementRevision, string ScopeDigest, long Offset);

/// <summary>Returns verified canonical native baseline bytes and the authority and checkpoint that own them.</summary>
public sealed record RegisteredNativeReplicaBaselineChunk(int Version, NativeReplicaOperationKey Scope, Guid RecipientInstanceId,
    long AgreementRevision, string ScopeDigest, long StartingCheckpoint, long Offset, long TotalBytes, string ManifestDigest, byte[] Bytes);

/// <summary>Names the authenticated Registered Host complete-baseline route.</summary>
public static class RegisteredNativeReplicaBaselineRoute
{
    public const string Pattern = "/api/v1/libraries/{libraryId:guid}/native-replica-baselines/{snapshotId:guid}";
    /// <summary>Names the read-only endpoint which cannot capture a missing baseline.</summary>
    public const string RecoveryPattern = Pattern + "/recovery";
    public const int MaximumChunkBytes = 256 * 1024;

    /// <summary>Returns the path for one snapshot owned by the selected registered library.</summary>
    public static string Path(Guid libraryId, Guid snapshotId) => $"api/v1/libraries/{libraryId:D}/native-replica-baselines/{snapshotId:D}";

    /// <summary>Returns the read-only range URL for one already retained snapshot.</summary>
    public static string RecoveryPath(Guid libraryId, Guid snapshotId) => Path(libraryId, snapshotId) + "/recovery";
}

/// <summary>Serializes baseline ranges without reflection in trimmed applications.</summary>
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(RegisteredNativeReplicaBaselineRead))]
[JsonSerializable(typeof(RegisteredNativeReplicaBaselineChunk))]
public sealed partial class RegisteredNativeReplicaBaselineJson : JsonSerializerContext;
