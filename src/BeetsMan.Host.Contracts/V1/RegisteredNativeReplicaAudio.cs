using System.Text.Json.Serialization;

namespace BeetsMan.Host.Contracts.V1;

/// <summary>Requests all exact audio associated with the recipient's durably published native metadata baseline.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume treats metadata publication and audio readiness as independent milestones.</remarks>
public sealed record RegisteredNativeReplicaAudioRequest(long AgreementRevision, string ScopeDigest, NativeReplicaMediaScope Scope);

/// <summary>Requests one next aligned file range under the already pinned media manifest.</summary>
public sealed record RegisteredNativeReplicaAudioRangeRead(RegisteredNativeReplicaAudioRequest Authority, string ApprovedManifestDigest, long Offset);

/// <summary>Names the authenticated Registered Host audio admission and range endpoints.</summary>
public static class RegisteredNativeReplicaAudioRoutes
{
    public const string ManifestPattern = RegisteredNativeReplicaBaselineRoute.Pattern + "/audio";
    public const string RangePattern = ManifestPattern + "/{fileId:guid}/range";

    /// <summary>Returns the exact metadata-baseline audio offer path.</summary>
    public static string ManifestPath(Guid libraryId, Guid snapshotId) => RegisteredNativeReplicaBaselineRoute.Path(libraryId, snapshotId) + "/audio";

    /// <summary>Returns the range path for one exact admitted file.</summary>
    public static string RangePath(Guid libraryId, Guid snapshotId, Guid fileId) => $"{ManifestPath(libraryId, snapshotId)}/{fileId:D}/range";
}

/// <summary>Serializes registered media offers and ranges through trimmed endpoints and clients.</summary>
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(RegisteredNativeReplicaAudioRequest))]
[JsonSerializable(typeof(RegisteredNativeReplicaAudioRangeRead))]
[JsonSerializable(typeof(NativeApprovedReplicaMedia))]
[JsonSerializable(typeof(NativeReplicaMediaRange))]
public sealed partial class RegisteredNativeReplicaAudioJson : JsonSerializerContext;
