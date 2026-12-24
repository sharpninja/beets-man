using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BeetsMan.Host.Contracts.V1;

/// <summary>Distinguishes native row changes from the exact approved local media effects.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review and ac-organize-remove, use case 20029.</remarks>
public enum NativeMaintenanceAction
{
    WriteCatalogTags = 1,
    Move,
    Copy,
    Repoint,
    RemoveCatalog,
    DeleteAudio
}

/// <summary>Represents the disposition of an occupied native naming destination.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review.</remarks>
public enum NativeMaintenanceDisposition
{
    Unresolved = 1,
    KeepBoth
}

/// <summary>Reports verified local effects or the reason the exact review cannot be applied.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-organize-remove and FR-LIBRARY-002#ac-batch-local.</remarks>
public enum NativeMaintenanceStatus
{
    Applied = 1,
    Staged,
    Stale,
    CollisionChanged,
    SeparateDeletionApprovalRequired
}

/// <summary>Scopes an approval to the originating desktop and its exact selected native binding.</summary>
/// <remarks>2026-12-13: TR-NATIVELIBRARY-ARCH-001#ac-contract and FR-LIBRARYREPLICA-001#ac-local-review.</remarks>
public sealed record NativeMaintenanceScope(Guid LibraryId, Guid LocalCatalogId, Guid OriginInstanceId, Guid ProfileId,
    long BindingRevision, Guid? AgreementId, Guid? SnapshotId);

/// <summary>Pins an independent catalog and effective configuration observation used by the review.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review and ac-effective-config.</remarks>
public sealed record NativeMaintenanceObservation(long CatalogRevision, string CatalogFingerprint, string ConfigurationFingerprint);

/// <summary>Pins the relative local path, bytes, and filesystem identity of an observed audio file.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-organize-remove. An identical replacement is a different owned file.</remarks>
public sealed record NativeMaintenanceMedia(string RelativePath, long Length, string Sha256, string OwnerIdentity);

/// <summary>Describes a proposed typed field and the independently read before value.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review and ac-native-update-write.</remarks>
public sealed record NativeMaintenanceFieldDelta(NativeField? Before, NativeField Proposed);

/// <summary>Pins the native entity and the exact observed values needed to authorize the proposed change.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review.</remarks>
public sealed record NativeMaintenanceEntity(Guid StableId, long Revision, NativeEntityRecord Before,
    ImmutableArray<NativeMaintenanceFieldDelta> Fields);

/// <summary>Pins one reviewed Item, its current file, and the proposed or existing destination when applicable.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-organize-remove.</remarks>
public sealed record NativeMaintenanceItem(NativeMaintenanceEntity Entity, Guid? AlbumId, NativeMaintenanceMedia? Source,
    string? ProposedPath, NativeMaintenanceMedia? ObservedDestination);

/// <summary>Retains the actual occupying file and the exact, versioned decision for one Item.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review.</remarks>
public sealed record NativeMaintenanceCollision(Guid ItemId, NativeMaintenanceMedia Occupied, string? ResolvedPath,
    NativeMaintenanceDisposition Disposition, long Revision);

/// <summary>Identifies the exact edition and canonical reviewed content presented for approval.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review and ac-organize-remove.</remarks>
public sealed record NativeMaintenanceReviewVersion(Guid ReviewId, long Edition, NativeMaintenanceObservation Owner, string ReviewDigest);

/// <summary>Keeps the complete ordered selection, approved effect direction, and private owner observations.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review and ac-organize-remove, use case 20029.</remarks>
public sealed record NativeMaintenanceReview(NativeMaintenanceScope Scope, NativeMaintenanceReviewVersion Version,
    NativeMaintenanceAction Action, ImmutableArray<NativePathRule> EffectiveNamingRules,
    ImmutableArray<NativeMaintenanceEntity> Albums, ImmutableArray<NativeMaintenanceItem> Items,
    ImmutableArray<NativeMaintenanceCollision> Collisions)
{
    /// <summary>Computes the digest of the exact immutable review, including ordered paths and collision choices.</summary>
    public string ComputeDigest() => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
        this with { Version = Version with { ReviewDigest = string.Empty } }, NativeMaintenanceJson.Default.NativeMaintenanceReview)));
}

/// <summary>Retains the exact target of explicitly authorized physical deletion.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-organize-remove.</remarks>
public sealed record NativeDeletionTarget(Guid StableId, long NativeKey, long Revision, NativeMaintenanceMedia File);

/// <summary>Authorizes physical deletion for one exact reviewed version and its ordered local file targets.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-organize-remove keeps catalog removal and audio deletion separate.</remarks>
public sealed record NativeDeletionConsent(Guid ConsentId, NativeMaintenanceScope Scope, NativeMaintenanceReviewVersion Version,
    ImmutableArray<NativeDeletionTarget> Targets);

/// <summary>Requests a stock maintenance observation or a reviewed native catalog operation.</summary>
/// <remarks>2026-12-13: TR-NATIVELIBRARY-ARCH-001#ac-contract, with file effects owned independently.</remarks>
public sealed record NativeMaintenanceWorkerRequest(NativeMaintenanceScope Scope, Guid OperationId, ImmutableArray<long> ItemKeys,
    NativeMaintenanceReview? Review = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<long> AlbumKeys = default);

/// <summary>Returns a stock beets destination relative to the approved music root.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-effective-config honors active native naming rules.</remarks>
public sealed record NativeMaintenancePath(long NativeKey, string RelativePath);

/// <summary>Reports one native catalog observation or exact independently read committed native outcomes.</summary>
/// <remarks>2026-12-13: TR-NATIVELIBRARY-ARCH-001#ac-contract. Audio effects require a separate owner observation.</remarks>
public sealed record NativeMaintenanceWorkerReadback(string CatalogFingerprint, string ConfigurationFingerprint,
    ImmutableArray<NativeMaintenancePath> Paths, ImmutableArray<NativeEntityRecord> Albums,
    ImmutableArray<NativeEntityRecord> Items, ImmutableArray<long> RemovedItemKeys, Guid? OwningOperationId = null,
    string? ReviewDigest = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<NativePathRule> EffectiveNamingRules = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<NativeCatalogEffectProof> CatalogEffects = default);

/// <summary>Contains one internally ordered stock snapshot for computing its exact observation digest.</summary>
/// <remarks>2026-12-13: TR-NATIVELIBRARY-ARCH-001#ac-contract.</remarks>
public sealed record NativeMaintenanceCatalogRows(ImmutableArray<NativeEntityRecord> Albums, ImmutableArray<NativeEntityRecord> Items);

/// <summary>Provides a stable typed encoding for immutable maintenance approval records.</summary>
/// <remarks>2026-12-13: TR-NATIVELIBRARY-ARCH-001#ac-contract and ready-to-run self-contained deployment.</remarks>
[JsonSerializable(typeof(NativeMaintenanceCatalogRows))]
[JsonSerializable(typeof(NativeMaintenanceReview))]
[JsonSerializable(typeof(NativeDeletionConsent))]
[JsonSerializable(typeof(NativeMaintenanceWorkerRequest))]
[JsonSerializable(typeof(NativeMaintenanceWorkerReadback))]
public sealed partial class NativeMaintenanceJson : JsonSerializerContext;
