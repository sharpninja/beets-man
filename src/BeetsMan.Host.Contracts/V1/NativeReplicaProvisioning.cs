using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BeetsMan.Host.Contracts.V1;

/// <summary>Associates one exact approved source record with a stable replica identity and optional album relationship.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume keeps source identities stable even when native beets assigns new local keys.</remarks>
public sealed record NativeReplicaBaselineEntry(Guid StableEntityId, Guid? StableAlbumId, NativeEntityRecord Record);

/// <summary>Pins the selected replica scope, native metadata manifest, and starting checkpoint.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume and TR-LIBRARYREPLICA-ARCH-001#ac-contract separate the private native-stage intent from activation.</remarks>
public sealed record NativeReplicaProvisioningIntent(int Version, NativeReplicaOperationKey Key, Guid LocalCatalogId,
    string SourceManifestDigest, long StartingCheckpoint, string StagingRoot, NativeLibraryLocations Locations, NativeReplicaBaselineEntry[] Records);

/// <summary>Retains the exact digest authorized for a private native replica baseline.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume resumes only the originally approved scope and metadata.</remarks>
public sealed record NativeApprovedReplicaBaseline(NativeReplicaProvisioningIntent Intent, string ApprovedIntentDigest);

/// <summary>Reports the independently observed local beets identity for an approved stable replica entry.</summary>
/// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract uses native keys assigned by the destination owner.</remarks>
public sealed record NativeReplicaBaselineMapping(Guid StableEntityId, NativeEntityKind Kind, long NativeKey, string IdentityDigest);

/// <summary>Describes a complete private native stage and the checkpoint verified against its exact approved intent.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume leaves catalog activation and checkpoint publication to the owning app transaction.</remarks>
public sealed record NativeReplicaBaselineReadback(Guid LocalCatalogId, string ApprovedIntentDigest, long StartingCheckpoint,
    NativeLibraryLocations Locations, string CatalogSha256, NativeReplicaBaselineMapping[] Records);

/// <summary>Produces canonical approval identities and path names for the native stage contract.</summary>
/// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract pins one stage name per approved local ownership scope.</remarks>
public static class NativeReplicaProvisioning
{
    /// <summary>Computes the SHA-256 digest of the complete typed intent ordered by the approving caller.</summary>
    public static string ComputeDigest(NativeReplicaProvisioningIntent intent) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(intent, NativeWorkerJson.Default.NativeReplicaProvisioningIntent)));

    /// <summary>Returns the staging destination inside an already authorized app-owned staging root.</summary>
    public static string CatalogPath(string stagingRoot, NativeReplicaOperationKey key, Guid localCatalogId)
    {
        var scope = FormattableString.Invariant($"beetsman-replica-stage-v1\n{key.LibraryId:N}\n{key.AgreementId:N}\n{key.OriginInstanceId:N}\n{key.OperationId:N}\n{localCatalogId:N}");
        var name = "beetsman-replica-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(scope))) + ".db";
        return Path.Combine(stagingRoot, name);
    }
}
