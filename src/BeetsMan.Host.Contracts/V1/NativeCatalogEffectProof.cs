using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace BeetsMan.Host.Contracts.V1;

/// <summary>Pairs one stock transaction's member approval with independently attributed native readback.</summary>
/// <remarks>2026-12-13: TR-NATIVELIBRARY-ARCH-001#ac-contract and FR-LIBRARYREPLICA-001#ac-durable-reconciliation publish verified group members through the existing native outbox.</remarks>
/// <param name="Approval">The actual native child approved and stamped by the owning worker.</param>
/// <param name="Readback">The owning result with that child's independently verified operation identity.</param>
/// <param name="ImportMedia">The separately verified file result attached by the guided import owner.</param>
public sealed record NativeCatalogEffectProof(NativeApprovedOperation Approval, NativeMutationReadback Readback,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NativeImportedMedia? ImportMedia = null);

/// <summary>Describes the verified generation of an Item's guided-import audio.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag and FR-LIBRARYREPLICA-001#ac-native-pending-track attach bytes independently of stock metadata readback.</remarks>
public sealed record NativeImportedMedia(string RelativePath, long Length, string Sha256,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PreviousSha256 = null)
{
    /// <summary>Checks that the authored media is for the exact new Item or same-path replacement in the approved child.</summary>
    public bool Matches(NativeApplyIntent item) =>
        item is { TargetKind: NativeEntityKind.Item, Accepted.Kind: NativeEntityKind.Item } &&
        NativeMetadataReplicaValues.IsCatalogOnlyIntent(item) && Length > 0 &&
        NativeReplicaMedia.IsSafeRelativePath(RelativePath) && NativeReplicaMedia.IsDigest(Sha256) &&
        string.Equals(RelativePath, item.Accepted.RelativeAudioPath, StringComparison.Ordinal) &&
        (item.Before is null
            ? PreviousSha256 is null
            : NativeReplicaMedia.IsDigest(PreviousSha256) &&
                string.Equals(item.Before.RelativeAudioPath, RelativePath, StringComparison.Ordinal));
}

/// <summary>Derives immutable member identities for stock groups and their existing delivery slots.</summary>
/// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-durable-reconciliation keeps each exact member attributable to the original reviewed operation.</remarks>
public static class NativeGroupEffectIdentity
{
    /// <summary>Gets the same operation ID whenever the original scope and child are replayed.</summary>
    /// <param name="parentOperation">The exact original approved group operation.</param>
    /// <param name="kind">The native entity kind supplying the stable ID.</param>
    /// <param name="stableEntity">The stable entity ID under that group.</param>
    /// <returns>A deterministic identity for this child effect.</returns>
    public static Guid Operation(Guid parentOperation, NativeEntityKind kind, Guid stableEntity) =>
        DigestId(FormattableString.Invariant($"beetsman-native-group-effect-v1\n{parentOperation:N}\n{(int)kind}\n{stableEntity:N}"));

    /// <summary>Identifies one new stable Album created by the originally approved source group.</summary>
    /// <param name="library">The owning logical library.</param>
    /// <param name="origin">The authoring desktop.</param>
    /// <param name="parentOperation">The exact approved import operation.</param>
    /// <param name="source">The retained source member group identity.</param>
    /// <returns>The stable album identity that travels with its Item members.</returns>
    public static Guid ImportedAlbum(Guid library, Guid origin, Guid parentOperation, Guid source) =>
        DigestId(FormattableString.Invariant($"beetsman-native-import-album-v1\n{library:N}\n{origin:N}\n{parentOperation:N}\n{source:N}"));

    /// <summary>Uses SHA-256 over the versioned canonical inputs to derive a stable identifier.</summary>
    private static Guid DigestId(string input) => new(SHA256.HashData(Encoding.UTF8.GetBytes(input)).AsSpan(0, 16));
}
