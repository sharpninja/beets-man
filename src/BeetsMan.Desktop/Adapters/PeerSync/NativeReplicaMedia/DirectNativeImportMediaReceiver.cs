using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.PeerSync;

/// <summary>Restores a current verified native import's audio over the existing authenticated Direct media exchange.</summary>
/// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-baseline-resume and ac-native-pending-track share the bounded transfer while keeping ownership separate from the baseline.</remarks>
internal sealed class DirectNativeImportMediaReceiver(LiteDbDesktopPlaylistStore store, DirectNativeImportMediaOffer offer) : IDirectNativeMediaReceiver
{
    /// <inheritdoc />
    public async Task<bool> AllowsManifestAsync(DirectNativeMediaRequest request, DirectPeerPublicIdentity local, DirectPeerPublicIdentity source,
        CancellationToken token) => offer.Request == request && await ReadFileAsync(offer.FileRequest, local, source, token).ConfigureAwait(false) is
            Outcome<DirectNativeMediaFileAdmission>.Success;

    /// <inheritdoc />
    public async Task<Outcome<NativeApprovedReplicaMedia>> AdmitManifestAsync(DirectNativeMediaRequest request, NativeApprovedReplicaMedia approval,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity source, CancellationToken token) =>
        NativeReplicaMedia.IsApproved(approval) && approval.Manifest.Scope == offer.Approval.Manifest.Scope &&
            string.Equals(approval.ApprovedManifestDigest, offer.Approval.ApprovedManifestDigest, StringComparison.Ordinal) &&
            await AllowsManifestAsync(request, local, source, token).ConfigureAwait(false)
            ? new Outcome<NativeApprovedReplicaMedia>.Success(offer.Approval)
            : Mismatch<NativeApprovedReplicaMedia>();

    /// <inheritdoc />
    public Task<Outcome<DirectNativeMediaFileAdmission>> ReadFileAsync(DirectNativeMediaFileRequest request, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity source, CancellationToken token) => request == offer.FileRequest
        ? store.ReadDirectImportMediaFileAsync(request, local, source, token) : Task.FromResult(Mismatch<DirectNativeMediaFileAdmission>());

    /// <inheritdoc />
    public Task<Outcome<NativeReplicaMediaCheckpoint>> SaveCheckpointAsync(DirectNativeMediaFileRequest request, NativeReplicaMediaCheckpoint expected,
        NativeReplicaMediaCheckpoint next, DirectPeerPublicIdentity local, DirectPeerPublicIdentity source, CancellationToken token) =>
        request == offer.FileRequest ? store.SaveDirectImportMediaCheckpointAsync(request, expected, next, local, source, token) :
            Task.FromResult(Mismatch<NativeReplicaMediaCheckpoint>());

    /// <inheritdoc />
    public Task<Outcome<NativeReplicaMediaReadback>> CommitFileAsync(DirectNativeMediaFileRequest request, NativeReplicaMediaCheckpoint expected,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity source, Func<string, NativeReplicaMediaReadback> observeOnOwnerLane,
        CancellationToken token) => request == offer.FileRequest
        ? store.CommitDirectImportMediaAsync(request, expected, local, source, observeOnOwnerLane, token)
        : Task.FromResult(Mismatch<NativeReplicaMediaReadback>());

    private static Outcome<T> Mismatch<T>() => new Outcome<T>.Conflict("native-import-audio-generation-changed", null);
}

/// <summary>Identifies the current approved file and authenticated source of a restarted native import transfer.</summary>
internal sealed record DirectNativeImportMediaJob(DirectNativeImportMediaOffer Offer, DirectPeerPublicIdentity Source, bool CleanupOnly);
