using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BeetsMan.Host.Contracts.V1;

/// <summary>Identifies the reviewed physical and catalog effects of a native import group.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag keeps Match and Keep tags catalog edits distinct from source media effects.</remarks>
public enum NativeGuidedImportMode { Copy = 1, Move = 2, InPlace = 3, Retag = 4 }

/// <summary>Identifies an accepted import operation in its originating selected catalog.</summary>
public sealed record NativeImportOperationKey(Guid LibraryId, Guid LocalCatalogId, Guid OriginInstanceId, Guid OperationId,
    Guid SourceId, Guid? AgreementId);

/// <summary>Contains a member's verified media identity and exact proposed stock beets values.</summary>
public sealed record NativeImportGroupMember(Guid MemberId, int Ordinal, string MediaSha256, long MediaSize,
    string Extension, NativeEntityRecord Proposed, NativeEntityRecord? Before = null,
    Guid? StableTrackId = null, long? ExpectedTrackRevision = null);

/// <summary>Supplies facts for one stock destination and duplicate preview without native writes.</summary>
public sealed record NativeImportGroupPreview(NativeGuidedImportMode Mode, NativeImportGroupMember[] Members,
    NativeEntityRecord? Album, NativeImportCollisionPlan? Collision = null);

/// <summary>Distinguishes a current path or album collision from an unoccupied preview.</summary>
public sealed record NativeImportDuplicate(NativeEntityRecord? Album, NativeEntityRecord[] Items);

/// <summary>Identifies the explicit change the user approved for an occupied import destination.</summary>
public enum NativeImportCollisionChoice { None, KeepBoth, Replace, Skip }

/// <summary>Pins the exact existing native file and its operating-system identity for protected replacement.</summary>
public sealed record NativeImportAudioStamp(string RelativePath, long Size, string Sha256, string FileIdentity);

/// <summary>Associates one import member with its explicit alternate or exact incumbent target.</summary>
public sealed record NativeImportCollisionTarget(Guid MemberId, string RelativePath, NativeEntityRecord? Existing = null,
    Guid? StableTrackId = null, long? ExpectedTrackRevision = null, NativeImportAudioStamp? Audio = null);

/// <summary>Retains the unmodified base preview and the separate admitted collision choices.</summary>
public sealed record NativeImportCollisionPlan(NativeImportCollisionChoice Choice, NativeImportDuplicate Incumbent,
    NativeImportGroupMember[] BaseMembers, NativeEntityRecord? BaseAlbum, NativeImportCollisionTarget[] Targets);

/// <summary>Returns stock-calculated targets in original source order and the effective native configuration identity.</summary>
public sealed record NativeImportGroupPlan(NativeGuidedImportMode Mode, string ConfigurationFingerprint,
    NativeImportGroupMember[] Members, NativeEntityRecord? Album, NativeImportDuplicate? Duplicate = null, NativeImportCollisionPlan? Collision = null)
{
    /// <summary>Returns the exact preview work and separately approved collision needed for independent revalidation.</summary>
    public NativeImportGroupPreview ToPreview() => Collision is { } resolved
        ? new(Mode, resolved.BaseMembers, resolved.BaseAlbum, resolved) : new(Mode, Members, Album);
}

/// <summary>Contains the production catalog writer's exact approved source, scope, and prepared mutation.</summary>
public sealed record NativeImportGroupIntent(NativeImportOperationKey Key, NativeLibraryLocations Locations, NativeImportGroupPlan Plan);

/// <summary>Binds the exact prepared catalog operation to its deterministic wire digest.</summary>
public sealed record NativeApprovedImportGroup(NativeImportGroupIntent Intent, string Digest)
{
    /// <summary>Computes the digest of the canonical typed stock operation.</summary>
    public static string ComputeDigest(NativeImportGroupIntent intent) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(intent, NativeImportGroupJson.Default.NativeImportGroupIntent)));
}

/// <summary>Tags an independent readback with its exact approved source and owner operation.</summary>
public sealed record NativeImportGroupReadback(NativeImportOperationKey Key, string Digest,
    NativeEntityRecord? Album, NativeEntityRecord[] Items, NativeCatalogEffectProof[] Effects);

/// <summary>Carries one preview or approval through the limited native import branch of the stock worker.</summary>
public sealed record NativeWorkerImportGroupRequest(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NativeImportGroupPreview? Preview = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NativeApprovedImportGroup? Approval = null);

/// <summary>Returns the native import branch's plan or independently verified outcome.</summary>
public sealed record NativeWorkerImportGroupResult(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NativeImportGroupPlan? Plan = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NativeImportGroupReadback? Readback = null);

/// <summary>Source-generated canonical serialization for an immutable import group operation.</summary>
[JsonSerializable(typeof(NativeImportGroupIntent))]
internal sealed partial class NativeImportGroupJson : JsonSerializerContext;
