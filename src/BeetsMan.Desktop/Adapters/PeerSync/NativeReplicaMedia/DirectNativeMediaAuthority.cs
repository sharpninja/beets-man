using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.PeerSync;

/// <summary>Returns the admitted source root and its retained immutable media manifest.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment pins both owners to the current native baseline.</remarks>
internal sealed record DirectNativeMediaSourceAdmission(string ApprovedRoot, NativeApprovedReplicaMedia Approval);

/// <summary>Returns the receiver's current approved root and persisted exact file checkpoint.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume takes the next range only from the owning durable checkpoint.</remarks>
internal sealed record DirectNativeMediaFileAdmission(string ApprovedRoot, NativeReplicaMediaCheckpoint Checkpoint,
    NativeImportMediaDestination? Import = null);

/// <summary>Resolves media only for the exact authenticated, mutually enrolled, still-active baseline.</summary>
internal interface IDirectNativeMediaSource
{
    /// <summary>Checks live consent and the stored receiver receipt and retains or reopens the pinned admitted source manifest.</summary>
    /// <remarks>A nonnull expected digest requires reopening the original media manifest for this baseline.</remarks>
    Task<DirectNativeMediaSourceAdmission?> ReadAsync(DirectNativeMediaRequest request, string? expectedManifestDigest,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity recipient, CancellationToken token);

    /// <summary>Rechecks live consent, exact receiver receipt, retained manifest and selected source root for the next outgoing bytes.</summary>
    Task<bool> AllowsAsync(DirectNativeMediaRequest request, string approvedManifestDigest, string approvedRoot,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity recipient, CancellationToken token);
}

/// <summary>Owns receiver consent, the native activation receipt and durable media progress.</summary>
internal interface IDirectNativeMediaReceiver
{
    /// <summary>Checks that the receiver still owns the exact admitted metadata and active agreement before consuming a manifest block.</summary>
    Task<bool> AllowsManifestAsync(DirectNativeMediaRequest request, DirectPeerPublicIdentity local, DirectPeerPublicIdentity source,
        CancellationToken token);

    /// <summary>Admits or reopens the precise manifest under the current authenticated baseline receipt and scope.</summary>
    Task<Outcome<NativeApprovedReplicaMedia>> AdmitManifestAsync(DirectNativeMediaRequest request, NativeApprovedReplicaMedia approval,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity source, CancellationToken token);

    /// <summary>Returns the verified receiving scope, manifest membership and durable contiguous file prefix under current consent.</summary>
    Task<Outcome<DirectNativeMediaFileAdmission>> ReadFileAsync(DirectNativeMediaFileRequest request, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity source, CancellationToken token);

    /// <summary>Advances the exact durable checkpoint only when the existing prefix and current consent still match.</summary>
    Task<Outcome<NativeReplicaMediaCheckpoint>> SaveCheckpointAsync(DirectNativeMediaFileRequest request, NativeReplicaMediaCheckpoint expected,
        NativeReplicaMediaCheckpoint next, DirectPeerPublicIdentity local, DirectPeerPublicIdentity source, CancellationToken token);

    /// <summary>Verifies consent, the receipt and checkpoint before invoking the filesystem owner and saving its observed result.</summary>
    /// <remarks>The callback runs on the same owning serialization lane as authorization and the durable receipt.</remarks>
    Task<Outcome<NativeReplicaMediaReadback>> CommitFileAsync(DirectNativeMediaFileRequest request, NativeReplicaMediaCheckpoint expected,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity source, Func<string, NativeReplicaMediaReadback> observeOnOwnerLane, CancellationToken token);
}
