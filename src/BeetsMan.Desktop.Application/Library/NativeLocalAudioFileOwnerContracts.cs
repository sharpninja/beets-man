using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Application.Library;

/// <summary>Pins a contained local audio path, the reviewed bytes, and the actual operating system file identity.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review distinguishes an identical replacement from the reviewed file.</remarks>
public sealed record NativeLocalAudioFingerprint(string RelativePath, long Length, string Sha256, string FileIdentity);

/// <summary>Identifies one independently approved local file effect after its native catalog tombstone.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review scopes the durable attempt to its owning catalog and exact operation.</remarks>
public sealed record NativeLocalAudioFileIntent(Guid LibraryId, Guid LocalCatalogId, Guid OperationId, string MusicRoot, NativeLocalAudioFingerprint Fingerprint);

/// <summary>Distinguishes a verified unclaimed path from a live native Item reference or unavailable ownership evidence.</summary>
public enum NativeLocalAudioClaimState { Unverified, Unclaimed, Claimed }

/// <summary>Reports whether the current attempt proved authorized deletion or encountered a separate owner condition.</summary>
public enum NativeLocalAudioDeletionStatus { Unavailable, Deleted, PathClaimed, Changed, UnattributedAbsence }

/// <summary>Returns positive physical readback only for an effect observed from the exact approved original.</summary>
public sealed record NativeLocalAudioDeletionResult(NativeLocalAudioDeletionStatus Status, string? Code = null);

/// <summary>Owns physical deletion on the selected Desktop only.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review and ac-durable-reconciliation require exact retained review and independently verified catalog claims.</remarks>
public interface INativeLocalAudioFileOwner
{
    /// <summary>Measures the approved candidate without changing any audio or catalog state.</summary>
    Task<Outcome<NativeLocalAudioFingerprint>> InspectAsync(string musicRoot, string relativePath, CancellationToken token);

    /// <summary>Executes a prepared local-only file effect with live revalidation of the catalog tombstone and path claims.</summary>
    Task<NativeLocalAudioDeletionResult> DeleteAsync(NativeLocalAudioFileIntent intent,
        Func<CancellationToken, Task<NativeLocalAudioClaimState>> verifyUnclaimed, CancellationToken token);
}
