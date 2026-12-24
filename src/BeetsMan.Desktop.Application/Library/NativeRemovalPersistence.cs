using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Application.Library;

/// <summary>Reopens exact catalog and separately approved physical progress for an ordinary removal.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation retains both owner outcomes before delivery.</remarks>
public sealed record NativeRemovalWork(NativeRemovalPreview Preview, Guid ParentOperationId, ImmutableArray<NativeEditOutboxEntry> CatalogEffects,
    ImmutableArray<Guid> VerifiedAudioTrackIds, bool Completed, string? PendingCode = null, bool Retryable = true)
{
    public bool MetadataCompleted => !CatalogEffects.IsDefaultOrEmpty &&
        CatalogEffects.All(entry => entry is { AcceptedNativeRevision: not null, Readback.WasRemoved: true });
}

/// <summary>Owns exact native removal approvals and independent local audio proof in the originating Desktop transaction lane.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review and ac-durable-reconciliation keep unapproved and partial removal effects off peer transport.</remarks>
public interface INativeRemovalPersistence
{
    Task<Outcome<NativeRemovalPreview>> SavePreviewAsync(NativeRemovalPreview preview, CancellationToken token);
    Task<Outcome<NativeRemovalPreview?>> ReadPreviewAsync(LibraryBatchScope scope, Guid planId, CancellationToken token);
    Task<Outcome<NativeRemovalWork>> PrepareRemovalAsync(NativeRemovalPreview preview, Guid operation, CancellationToken token);
    Task<Outcome<NativeRemovalWork?>> ReadRemovalAsync(LibraryBatchScope scope, Guid operation, CancellationToken token);
    Task<Outcome<ImmutableArray<NativeRemovalWork>>> ReadPendingRemovalsAsync(LibraryBatchScope scope, CancellationToken token);
    Task<Outcome<NativeRemovalWork>> RecordRemovalAudioAsync(LibraryBatchScope scope, Guid operation, Guid trackId,
        NativeLocalAudioFingerprint fingerprint, CancellationToken token);
    Task<Outcome<NativeRemovalWork>> RecordRemovalIssueAsync(LibraryBatchScope scope, Guid operation, string code, bool retryable, CancellationToken token);
    Task<Outcome<NativeRemovalWork>> FinalizeRemovalAsync(LibraryBatchScope scope, Guid operation, CancellationToken token);
}
