using System.Collections.Immutable;
using System.Text.Json.Serialization;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.NativeManagement;

/// <summary>Identifies the exact selected native record and its observed revision before review.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-update-write scopes all tag effects to their selected owner and identity.</remarks>
public sealed record NativeCatalogTagTarget(NativeCatalogScope Owner, NativeEntityKind Kind, Guid StableEntityId, long ExpectedNativeRevision);

/// <summary>Offers typed metadata proposed for one selected native Item or Album.</summary>
public sealed record NativeCatalogTagEdit(NativeCatalogTagTarget Target, ImmutableArray<NativeField> Fields);

/// <summary>Preserves the three separately approved directions of native tag changes.</summary>
public enum NativeTagEffectDirection { CatalogOnly = 1, FileToCatalog, CatalogToFile }

/// <summary>Reviews typed field changes over the explicitly ordered native Item and Album set.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-update-write keeps an independently reviewed catalog-only effect.</remarks>
public sealed record PreviewEditNativeCatalogFields(ImmutableArray<NativeCatalogTagEdit> Targets) : ICommand<NativeTagEffectReview>;

/// <summary>Reviews selected file tags as changes to one scoped native Item.</summary>
public sealed record PreviewReadNativeFileTags(NativeCatalogTagTarget Item, ImmutableArray<string> Fields)
    : ICommand<NativeTagEffectReview>;

/// <summary>Reviews selected native Item fields as changes to its separately owned audio file.</summary>
public sealed record PreviewWriteNativeFileTags(NativeCatalogTagTarget Item, ImmutableArray<string> Fields)
    : ICommand<NativeTagEffectReview>;

/// <summary>Identifies the immutable locally reviewed subject, destination values and optional file version.</summary>
public sealed record NativeTagEffectTarget(NativeMaintenanceEntity Entity, NativeMaintenanceMedia? ObservedMedia);

/// <summary>Retains the exact owner, direction and ordered before/proposed values approved by the listener.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-update-write and TR-NATIVELIBRARY-ARCH-001#ac-contract use one immutable review per effect.</remarks>
public sealed record NativeTagEffectReview(NativeMaintenanceScope Scope, Guid ReviewId, long Revision, NativeTagEffectDirection Direction,
    NativeMaintenanceObservation Observation, ImmutableArray<NativeTagEffectTarget> Targets);

/// <summary>Approves and applies the exact reviewed edition or stages it under the current local batch.</summary>
public sealed record ApplyNativeTagTransfer(Guid ReviewId, long Revision) : ICommand<NativeTagEffectReceipt>;

/// <summary>Discards a private tag-effect draft before an operation is admitted.</summary>
public sealed record CancelNativeTagTransfer(Guid ReviewId, long Revision) : ICommand<bool>;

/// <summary>Distinguishes an independently verified local effect from an approved deferred batch entry.</summary>
public enum NativeTagEffectStatus { Applied = 1, Staged }

/// <summary>Retains the originating approval and the independently verified effect of the single authorized direction.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-update-write and FR-LIBRARY-002#ac-batch-local retain exact readback or an unexecuted batch reference.</remarks>
public sealed record NativeTagEffectReceipt(Guid OperationId, NativeTagEffectReview Review, NativeTagEffectStatus Status,
    NativeMaintenanceWorkerReadback? CatalogResult, NativeMaintenanceMedia? FileResult, Guid? BatchId = null)
{
    /// <summary>Gets the exact accepted local batch edition and position when the effect was staged.</summary>
    public LibraryBatchStageReceipt? LocalStage { get; init; }
}

/// <summary>Owns immutable file observations and exact selective publication for a tag transfer.</summary>
public interface INativeTagEffectFileOwner
{
    /// <summary>Observes file length, bytes and physical owner identity at the scoped relative path.</summary>
    Task<NativeMaintenanceMedia?> InspectAsync(string musicRoot, string relativePath, CancellationToken token);

    /// <summary>Reads selected tags from the independently identified file.</summary>
    Task<Outcome<ImmutableArray<NativeField>>> ReadFieldsAsync(string musicRoot, NativeMaintenanceMedia expected,
        ImmutableArray<string> fields, CancellationToken token);

    /// <summary>Stages and verifies exactly the approved tags before replacing the selected file.</summary>
    Task<Outcome<NativeMaintenanceMedia>> ReplaceAsync(NativeLibraryBinding binding, Guid effect, NativeMaintenanceMedia expected,
        NativeMaintenanceMedia? priorExpectedReplacement, ImmutableArray<NativeField> approved,
        Func<NativeMaintenanceMedia, CancellationToken, Task<Outcome<bool>>> persistExpected, CancellationToken token);

    /// <summary>Releases the operation-owned prior file only after independently verified completion is durable.</summary>
    Task CleanupAsync(NativeLibraryBinding binding, Guid effect, NativeMaintenanceMedia expected, CancellationToken token);
}

/// <summary>Runs a previously staged tag effect using its original operation and selected owner.</summary>
public interface INativeTagEffectBatchRunner
{
    /// <summary>Checks the exact retained review before the first local batch effect.</summary>
    Task<Outcome<bool>> ValidateAsync(NativeTagEffectReview review, CommandContext context, CancellationToken token);

    /// <summary>Applies and retains an effect under its original approved operation.</summary>
    Task<Outcome<NativeTagEffectReceipt>> ApplyAsync(NativeTagEffectReview review, CommandContext context, CancellationToken token);
}

internal sealed record NativeTagEffectPayload(NativeTagEffectReview Review, NativeMaintenanceMedia? ExpectedReplacement = null,
    NativeTagEffectReceipt? Receipt = null);

[JsonSerializable(typeof(NativeTagEffectReview))]
[JsonSerializable(typeof(NativeTagEffectPayload))]
[JsonSerializable(typeof(NativeTagEffectReceipt))]
internal sealed partial class NativeTagEffectJson : JsonSerializerContext;
