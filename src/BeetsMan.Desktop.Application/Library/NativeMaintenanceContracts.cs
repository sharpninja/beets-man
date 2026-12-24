using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.Library;

/// <summary>Requests a typed field change for the selected native Item or Album members.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review and ac-native-update-write.</remarks>
public sealed record NativeMaintenanceFieldChange(NativeEntityKind Kind, NativeField Value);

/// <summary>Associates one exact selected Item with an existing destination to review for Repoint.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-organize-remove.</remarks>
public sealed record NativeRepointDestination(Guid ItemId, string RelativePath);

/// <summary>Uses the complete existing result selection to capture an exact private native review.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review, use case 20029.</remarks>
public sealed record OpenNativeMaintenanceReview(ResolveMusicGridSelection Selection, NativeMaintenanceAction Action,
    ImmutableArray<NativeMaintenanceFieldChange> FieldChanges, ImmutableArray<NativeRepointDestination> Repoint = default)
    : ICommand<NativeMaintenanceReview>;

/// <summary>Reads the current edition in the exact selected native scope.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review.</remarks>
public sealed record GetNativeMaintenanceReview(Guid ReviewId) : IQuery<NativeMaintenanceReview?>;

/// <summary>Creates a successor review for one exact occupied destination decision.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review.</remarks>
public sealed record ResolveNativeMaintenanceCollision(NativeMaintenanceReviewVersion Version, Guid ItemId,
    long ExpectedDecisionRevision, NativeMaintenanceDisposition Decision) : ICommand<NativeMaintenanceReview>;

/// <summary>Closes an unadmitted review in the selected catalog.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review.</remarks>
public sealed record CancelNativeMaintenanceReview(NativeMaintenanceReviewVersion Version) : ICommand<bool>;

/// <summary>Separately issues the one-use authorization of the exact reviewed physical deletion.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-organize-remove.</remarks>
public sealed record ApproveNativeAudioDeletion(NativeMaintenanceReviewVersion Version) : ICommand<NativeDeletionConsent?>;

/// <summary>Stages or applies only the exact owner-issued review and separately issued deletion consent.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-organize-remove and FR-LIBRARY-002#ac-batch-local.</remarks>
public sealed record ConfirmNativeMaintenance(NativeMaintenanceReviewVersion Version, NativeMaintenanceAction Action,
    Guid? DeletionConsentId = null, ImmutableArray<NativeMaintenanceCollisionApproval> CollisionChoices = default)
    : ICommand<NativeMaintenanceResult>;

/// <summary>Reopens held native maintenance through its originally admitted normal-mode operation.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-organize-remove and FR-BEETS-001#ac-recover recover only the exact retained scope and effects.</remarks>
public sealed record ResumeNativeMaintenance(Guid ReviewId) : ICommand<NativeMaintenanceResult>;

/// <summary>Identifies one exact collision decision shown as part of the confirmed review.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review rejects missing or replaced decisions.</remarks>
public sealed record NativeMaintenanceCollisionApproval(Guid ItemId, NativeMaintenanceDisposition Disposition, long Revision);

/// <summary>Reports ordered independently verified targets or the exact local stage with zero applied targets.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review and ac-organize-remove.</remarks>
public sealed record NativeMaintenanceResult(NativeMaintenanceStatus Status, ImmutableArray<Guid> VerifiedItems,
    ImmutableArray<Guid> VerifiedAlbums, LibraryBatchStageReceipt? LocalStage = null)
{
    /// <summary>Creates a result with no verified owner effects.</summary>
    public static NativeMaintenanceResult WithoutEffects(NativeMaintenanceStatus status) => new(status, [], []);
}

/// <summary>Retains the owner-issued review and its private authorization and effect-progress state.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review and ac-organize-remove.</remarks>
public sealed record NativeMaintenanceReviewState(NativeMaintenanceReview Review, Guid OpenOperationId, string OpenRequestDigest, bool Cancelled = false,
    Guid? CollisionSuccessorId = null, NativeDeletionConsent? Consent = null, Guid? AdmittedOperationId = null,
    bool Staged = false, NativeMaintenanceResult? Completed = null, NativeMaintenanceProgress? Progress = null);

/// <summary>Records independently verified native effects and per-file progress before continuing an admitted action.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-organize-remove retains proof through interrupted publication and recovery.</remarks>
public sealed record NativeMaintenanceProgress(NativeMaintenanceWorkerReadback? NativeResult,
    ImmutableArray<NativeMaintenanceFileProgress> Files);

/// <summary>Pins attributable destination and source effects to a single reviewed Item.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-organize-remove.</remarks>
public sealed record NativeMaintenanceFileProgress(Guid ItemId, NativeMaintenanceMedia? Destination = null,
    bool DestinationVerified = false, bool SourceRemoved = false);

/// <summary>Returns the owning record revision and result, with an optional atomic collision successor.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review.</remarks>
public sealed record NativeMaintenanceReviewUpdate<TResult>(Outcome<TResult> Result,
    NativeMaintenanceReviewState? State = null, NativeMaintenanceReviewState? Successor = null);

/// <summary>Persists exact owner reviews and atomically admits their local stage or one-use direct consent.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-organize-remove and FR-LIBRARY-002#ac-batch-local.</remarks>
public interface INativeMaintenanceReviewStore
{
    Task<Outcome<NativeMaintenanceReviewState?>> ReadAsync(NativeMaintenanceScope scope, Guid reviewId, CancellationToken token);
    Task<Outcome<NativeMaintenanceReview>> OpenAsync(NativeMaintenanceReviewState state, CancellationToken token);
    Task<Outcome<TResult>> UpdateAsync<TResult>(NativeMaintenanceScope scope, Guid reviewId,
        Func<NativeMaintenanceReviewState?, NativeMaintenanceReviewUpdate<TResult>> change, CancellationToken token);
    Task<Outcome<LibraryBatchStageReceipt>> StageAsync(NativeMaintenanceScope scope, Guid reviewId,
        Func<NativeMaintenanceReviewState?, NativeMaintenanceReviewUpdate<bool>> admit,
        Func<ILibraryBatchRepository, Outcome<LibraryBatchStageReceipt>> stage, CancellationToken token);
}

/// <summary>Observes and applies exact reviewed native catalog and media effects in the selected owner scope.</summary>
/// <remarks>2026-12-13: TR-NATIVELIBRARY-ARCH-001#ac-contract uses existing selected owners and real native readbacks.</remarks>
public interface INativeMaintenanceEffectOwner
{
    Task<Outcome<NativeMaintenanceReview>> PreviewAsync(NativeLibraryBinding binding, NativeMaintenanceScope scope,
        MusicGridSelection selection, OpenNativeMaintenanceReview command, CancellationToken token);
    Task<Outcome<NativeMaintenanceStatus?>> ValidateAsync(NativeLibraryBinding binding, NativeMaintenanceReview review,
        CancellationToken token);
    Task<Outcome<NativeMaintenanceResult>> ApplyAsync(NativeLibraryBinding binding, NativeMaintenanceReview review,
        Guid operationId, CancellationToken token);
}

/// <summary>Runs the exact locally staged maintenance only under its admitted batch approval.</summary>
/// <remarks>2026-12-13: FR-LIBRARY-002#ac-batch-local and ac-batch-commit.</remarks>
public interface INativeMaintenanceBatchPublisher
{
    Task<Outcome<NativeMaintenanceStatus?>> ValidateAsync(LibraryBatchScope scope, LibraryBatchChange.NativeMaintenance change,
        Guid entryOperationId, CancellationToken token);
    Task<Outcome<NativeMaintenanceResult>> PublishAsync(LibraryBatchScope scope, LibraryBatchChange.NativeMaintenance change,
        Guid entryOperationId, CancellationToken token);
}
