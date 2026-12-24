using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BeetsMan.Host.Contracts.V1;

/// <summary>Identifies the three locations used for one explicitly selected native library.</summary>
/// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-native-readonly-open keeps the native beets catalog and existing configuration separate from app-owned state.</remarks>
public sealed record NativeLibraryLocations(string ConfigurationPath, string CatalogPath, string MusicRoot);

/// <summary>Describes the installed beets and CPython runtime and its verified adapter capabilities.</summary>
/// <remarks>2026-12-05: TR-NATIVELIBRARY-ARCH-001#ac-contract exposes the supported, scoped C# Library API boundary.</remarks>
public sealed record NativeAdapterCapabilities(string BeetsVersion, string PythonVersion, string CapabilityDigest,
    bool ReadCatalog, bool CreateMetadataOnly);

/// <summary>Reports only the approved configuration fields and their contributing configuration paths.</summary>
/// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-effective-config exposes effective beets behavior without forwarding unrelated configuration.</remarks>
public sealed record NativeEffectiveOptions(string[] IncludedConfigurationPaths, string MusicRoot, NativePathRule[] PathRules,
    string ImportMode, string MetadataProvider);

/// <summary>Identifies one named beets path rule in the merged configuration.</summary>
/// <remarks>2026-12-05: TR-NATIVELIBRARY-ARCH-001#ac-contract retains the effective path expression used by the selected owner.</remarks>
public sealed record NativePathRule(string Name, string Expression);

/// <summary>Distinguishes independently owned item and album identities.</summary>
/// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities prevents a track identity from resolving as an album.</remarks>
public enum NativeEntityKind
{
    Item = 1,
    Album = 2
}

/// <summary>Identifies the representation of an optional native metadata field on the wire.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume preserves additional native metadata alongside the baseline.</remarks>
public enum NativeFieldKind
{
    Text = 1,
    Integer = 2,
    Decimal = 3,
    Boolean = 4,
    Bytes = 5,
    Null = 6,
    Json = 7
}

/// <summary>Carries one exact typed native metadata field, including fields outside the normal browse projection.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume retains native metadata through typed inspection and reconciliation.</remarks>
public sealed record NativeField(string Name, NativeFieldKind Kind, string? Value);

/// <summary>Represents an album or item read from the actual owning beets catalog.</summary>
/// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-native-readonly-open and FR-LIBRARYREPLICA-001#ac-baseline-resume retain exact native IDs, album context, and track and album metadata.</remarks>
public sealed record NativeEntityRecord(NativeEntityKind Kind, long NativeKey, string Title, string Artist, string Album,
    string AlbumArtist, long? AlbumNativeKey, string? RelativeAudioPath, string Genre, int Year, int TrackNumber,
    int DiscNumber, double DurationSeconds, string IdentityDigest, NativeField[] Fields);

/// <summary>Returns album and item records from one consistent read-only beets snapshot.</summary>
/// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-native-readonly-open includes singleton tracks and native albums without a write to the live catalog.</remarks>
public sealed record NativeCatalogInspection(NativeAdapterCapabilities Capabilities, NativeEffectiveOptions Options,
    NativeEntityRecord[] Albums, NativeEntityRecord[] Items,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ConfigurationFingerprint = null);

/// <summary>Identifies a native operation within an exact library, agreement and originating instance.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation retains the same operation identity on receipt and restart.</remarks>
public sealed record NativeReplicaOperationKey(Guid LibraryId, Guid AgreementId, Guid OriginInstanceId, Guid OperationId);

/// <summary>Records an independently owned file effect and its approved before and after predicates.</summary>
/// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract requires exact file ownership and content before an acknowledgment.</remarks>
public sealed record NativeApprovedFileEffect(Guid FileId, string RelativePath, string? ExpectedBeforeSha256, string AcceptedSha256, long AcceptedSize);

/// <summary>Requests a configured, catalog-only Item amendment before any native write is approved.</summary>
public sealed record NativeConfiguredItemWrite(long NativeKey, string Title, string? DefaultPathOverride = null, string? ImportModeOverride = null);

/// <summary>Pins the observed settings and exact supported overrides the owner must re-evaluate before applying the proposed Item.</summary>
public sealed record NativeConfiguredItemPolicy(string ConfigurationDigest, string? DefaultPathOverride, string? ImportModeOverride);

/// <summary>Returns the scoped Item and the actual stock beets destination calculated from the reviewed effective settings.</summary>
public sealed record NativeConfiguredItemPlan(NativeEntityRecord Before, NativeEntityRecord Proposed, NativeEffectiveOptions EffectiveOptions,
    NativeConfiguredItemPolicy Policy);

/// <summary>Represents an immutable native operation, approved precondition, and expected effects.</summary>
/// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract and FR-LIBRARYREPLICA-001#ac-durable-reconciliation retain the exact intent for independent recovery.</remarks>
public sealed record NativeApplyIntent(int Version, NativeReplicaOperationKey Key, Guid LocalCatalogId, NativeEntityKind TargetKind,
    Guid StableEntityId, NativeEntityRecord? Before, NativeEntityRecord? Accepted, NativeApprovedFileEffect? FileEffect,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? ExpectedNativeRevision = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NativeRestorationFence? Restoration = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NativeConfiguredItemPolicy? Configuration = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RegisteredSourceApprovalDigest = null);

/// <summary>Binds an approved intent to the exact canonical payload authorized by the owning workflow.</summary>
/// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract refuses altered or incompatible approvals before owning writes.</remarks>
public sealed record NativeApprovedOperation(NativeApplyIntent Intent, string ApprovedIntentDigest);

/// <summary>Describes the native record or removal independently verified at the worker.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation recovers the owning result after a lost acknowledgment.</remarks>
public sealed record NativeMutationReadback(long NativeKey, NativeEntityKind Kind, NativeEntityRecord? Record, bool WasRemoved,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NativeReplicaOperationKey? OwningOperation = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OwningApprovalDigest = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NativeConfiguredItemPolicy? Configuration = null);

/// <summary>Identifies the required worker operation without exposing arbitrary script execution.</summary>
/// <remarks>2026-12-05: TR-NATIVELIBRARY-ARCH-001#ac-contract routes operations through a typed, versioned protocol.</remarks>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query adds the stock beets read operation and preserves existing operation values.</remarks>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review, ac-organize-remove and ac-import-retag give reviewed groups typed native paths, application, and readback.</remarks>
public enum NativeWorkerOperation
{
    Inspect = 1,
    Apply = 2,
    ReadOutcome = 3,
    ProvisionReplicaBaseline = 4,
    ReadReplicaBaseline = 5,
    PreviewConfiguredItemWrite = 6,
    Query = 7,
    PreviewImportGroup = 8,
    ApplyImportGroup = 9,
    ReadImportGroupOutcome = 10,
    PreviewMaintenancePaths = 11,
    ApplyMaintenance = 12,
    ReadMaintenanceOutcome = 13
}

/// <summary>Contains one isolated invocation against a selected native profile.</summary>
/// <remarks>2026-12-05: TR-NATIVELIBRARY-ARCH-001#ac-contract makes the exact scope and approval available before any owning-store access.</remarks>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query adds an optional ordered native query payload.</remarks>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag and ac-organize-remove add distinct optional typed group payloads.</remarks>
public sealed record NativeWorkerRequest(NativeWorkerOperation Operation, NativeLibraryLocations Locations, NativeApprovedOperation? Approval = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NativeApprovedReplicaBaseline? Baseline = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NativeConfiguredItemWrite? ConfiguredItem = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool VerifyConfigurationRepair = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NativeCatalogQuery? Query = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NativeWorkerImportGroupRequest? ImportGroup = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NativeMaintenanceWorkerRequest? Maintenance = null);

/// <summary>Distinguishes independently verified success from recoverable or rejected outcomes.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation preserves stale and conflicting state for review.</remarks>
public enum NativeWorkerStatus
{
    Success = 1,
    Unavailable = 2,
    Unsupported = 3,
    Invalid = 4,
    Stale = 5,
    Conflict = 6,
    Pending = 7
}

/// <summary>Returns a typed result without forwarding raw native diagnostics across the application boundary.</summary>
/// <remarks>2026-12-05: TR-NATIVELIBRARY-ARCH-001#ac-contract distinguishes verified inspection and mutation results from actionable unavailability.</remarks>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query adds an optional typed ordered readback for native query success.</remarks>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-inspection identifies the affected selected configuration resource in a typed failure.</remarks>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag and ac-organize-remove carry only the outcome for the requested native group operation.</remarks>
public sealed record NativeWorkerReply(NativeWorkerStatus Status, string? Code = null, NativeCatalogInspection? Inspection = null,
    NativeMutationReadback? Mutation = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NativeReplicaBaselineReadback? Baseline = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NativeConfiguredItemPlan? ConfiguredItem = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NativeCatalogQueryReadback? Query = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DiagnosticSubject = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NativeWorkerImportGroupResult? ImportGroup = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NativeMaintenanceWorkerReadback? Maintenance = null);

/// <summary>Provides source-generated serialization for the versioned worker protocol and canonical approved-intent payload.</summary>
/// <remarks>2026-12-05: TR-NATIVELIBRARY-ARCH-001#ac-contract keeps worker serialization available in trimmed self-contained builds.</remarks>
[JsonSerializable(typeof(NativeWorkerRequest))]
[JsonSerializable(typeof(NativeWorkerReply))]
[JsonSerializable(typeof(NativeApplyIntent))]
[JsonSerializable(typeof(NativeApprovedOperation))]
[JsonSerializable(typeof(NativeReplicaProvisioningIntent))]
[JsonSerializable(typeof(NativeApprovedReplicaBaseline))]
[JsonSerializable(typeof(NativeEffectiveOptions))]
public sealed partial class NativeWorkerJson : JsonSerializerContext;

/// <summary>Computes the deterministic digest used to pin and verify an approved native operation.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation checks approved values before replaying an owning mutation.</remarks>
public static class NativeApprovalDigest
{
    /// <summary>Hashes the typed canonical payload, including scope and preconditions.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract detects any alteration to the approved intent.</remarks>
    /// <param name="intent">The exact approved intent whose digest is required.</param>
    /// <returns>The uppercase SHA-256 fingerprint of the canonical payload.</returns>
    public static string Compute(NativeApplyIntent intent) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(intent, NativeWorkerJson.Default.NativeApplyIntent)));
}
