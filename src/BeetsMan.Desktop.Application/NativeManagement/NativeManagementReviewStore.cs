using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;
using System.Collections.Immutable;

namespace BeetsMan.Desktop.Application.NativeManagement;

/// <summary>Names the local workflow that can interpret a retained review.</summary>
/// <remarks>2026-12-13: TR-NATIVELIBRARY-ARCH-001#ac-contract preserves the distinct approval and payload types for native actions.</remarks>
public enum NativeManagementWorkflow
{
    Maintenance = 1,
    Import = 2,
    TagEffect = 3,
    ImportSelection = 4,
    ImportCurrent = 5
}

/// <summary>Identifies the lifecycle of a scoped local review and its approved effect.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review and FR-LIBRARY-002#ac-batch-local preserve an exact review while it waits for approval or batch commit.</remarks>
public enum NativeManagementReviewState
{
    Draft = 1,
    Staged = 2,
    Applying = 3,
    Completed = 4,
    Cancelled = 5,
    Superseded = 6
}

/// <summary>Addresses a review in the exact desktop and native catalog that created it.</summary>
/// <remarks>2026-12-13: TR-NATIVELIBRARY-ARCH-001#ac-contract uses independent addresses for standalone, Registered, and Direct local owners.</remarks>
/// <param name="LibraryId">The logical native library.</param>
/// <param name="LocalCatalogId">The selected writable local copy.</param>
/// <param name="OriginInstanceId">The local authoring instance.</param>
/// <param name="AgreementId">The authorization used for a selected Registered or Direct working copy.</param>
/// <param name="Workflow">The payload's owning workflow.</param>
/// <param name="ReviewId">The private review identity assigned by the workflow.</param>
public sealed record NativeManagementReviewKey(Guid LibraryId, Guid LocalCatalogId, Guid OriginInstanceId,
    Guid? AgreementId, NativeManagementWorkflow Workflow, Guid ReviewId);

/// <summary>Retains the complete typed workflow payload with one compare-and-swap revision.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review, ac-import-retag and ac-native-update-write retain the observed owner, exact approval and outcomes for restart recovery.</remarks>
/// <param name="Key">The immutable review address.</param>
/// <param name="Version">The repository envelope version.</param>
/// <param name="SnapshotId">The owning enrolled baseline when applicable.</param>
/// <param name="BindingRevision">The exact local catalog binding that supplied the review.</param>
/// <param name="Revision">The current owning-store revision. Zero is used before creation.</param>
/// <param name="State">The current review or effect state.</param>
/// <param name="OperationId">The original approved operation, when admitted.</param>
/// <param name="BatchId">The original local batch, when staged.</param>
/// <param name="Payload">The workflow's typed private selection, approval or result bytes.</param>
/// <param name="PayloadSha256">The SHA-256 of the exact payload.</param>
public sealed record NativeManagementReviewEntry(NativeManagementReviewKey Key, int Version, Guid? SnapshotId, long BindingRevision,
    long Revision, NativeManagementReviewState State, Guid? OperationId, Guid? BatchId, byte[] Payload, string PayloadSha256);

/// <summary>Pins the unchanged owning workflow pointer required to admit a choice.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag refuses a previously valid review after a fresh review supersedes it.</remarks>
/// <param name="Key">The exact private pointer record.</param>
/// <param name="Revision">The revision observed while resolving the current review.</param>
public sealed record NativeManagementReviewFence(NativeManagementReviewKey Key, long Revision);

/// <summary>Persists private review and admission state through the desktop's local transaction lane.</summary>
/// <remarks>2026-12-13: TR-NATIVELIBRARY-ARCH-001#ac-contract and FR-LIBRARY-002#ac-batch-local bind supersession and a staged approval to their owning transactions.</remarks>
public interface INativeManagementReviewStore
{
    /// <summary>Reads the exact local review identified by the authorized workflow.</summary>
    Task<Outcome<NativeManagementReviewEntry?>> ReadAsync(NativeManagementReviewKey key, CancellationToken token);

    /// <summary>Saves the payload only when the exact owner and previous revision match.</summary>
    Task<Outcome<NativeManagementReviewEntry>> SaveAsync(NativeManagementReviewEntry entry, long expectedRevision, CancellationToken token);

    /// <summary>Commits the admitted local group, exact member proofs and outbox eligibility in one transaction.</summary>
    Task<Outcome<NativeManagementReviewEntry>> CompleteAsync(NativeManagementReviewEntry entry, long expectedRevision,
        ImmutableArray<NativeCatalogEffectProof> effects, CancellationToken token);

    /// <summary>Changes two different reviews for the same owner together or preserves both.</summary>
    Task<Outcome<(NativeManagementReviewEntry First, NativeManagementReviewEntry Second)>> SavePairAsync(
        NativeManagementReviewEntry first, long expectedFirstRevision, NativeManagementReviewEntry second, long expectedSecondRevision,
        CancellationToken token);

    /// <summary>Binds one staged effect and review revision to the original operation in the same local transaction.</summary>
    Task<Outcome<LibraryBatchStageReceipt>> StageAsync(NativeManagementReviewEntry entry, long expectedRevision,
        Func<ILibraryBatchRepository, Outcome<LibraryBatchStageReceipt>> stage, CancellationToken token, NativeManagementReviewFence? fence = null);
}
