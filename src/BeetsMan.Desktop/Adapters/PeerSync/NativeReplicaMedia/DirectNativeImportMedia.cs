using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.PeerSync;

/// <summary>Derives the exact one-file request and approval from the same edit on both Direct peers.</summary>
/// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-native-pending-track and ac-durable-reconciliation pin bytes to the authored operation and recipient catalog.</remarks>
internal static class DirectNativeImportMedia
{
    /// <summary>Returns the immutable request and manifest for the recorded audio generation of a Direct edit.</summary>
    internal static DirectNativeImportMediaOffer? Create(DirectNativeEditFrame frame, Guid recipientCatalog)
    {
        var scope = frame.Scope;
        var delivery = frame.Delivery;
        var intent = delivery.Approval.Intent;
        var key = delivery.Key;
        if (recipientCatalog == Guid.Empty || !scope.IsValid() || delivery.ImportMedia is not { } media || !media.Matches(intent) ||
            delivery.AgreementId != scope.AgreementId || delivery.RecipientInstanceId != scope.RecipientInstanceId || delivery.Position <= 0 ||
            key.LibraryId != scope.LibraryId || key.OriginInstanceId != scope.AuthorInstanceId || key.OperationId == Guid.Empty ||
            intent.Key.LibraryId != key.LibraryId || intent.Key.OriginInstanceId != key.OriginInstanceId || intent.Key.OperationId != key.OperationId ||
            !string.Equals(delivery.Approval.ApprovedIntentDigest, NativeApprovalDigest.Compute(intent), StringComparison.Ordinal))
            return null;

        var mediaScope = new NativeReplicaMediaScope(new(scope.LibraryId, scope.AgreementId, scope.AuthorInstanceId, key.OperationId),
            recipientCatalog, DirectNativeEditJson.Fingerprint(frame),
            delivery.Approval.ApprovedIntentDigest);
        var file = new NativeReplicaMediaFile(NativeReplicaMedia.FileId(mediaScope, media.RelativePath), media.RelativePath, media.Length,
            media.Sha256, [intent.StableEntityId]);
        var manifest = new NativeReplicaMediaManifest(1, mediaScope, [file]);
        var approval = new NativeApprovedReplicaMedia(manifest, NativeReplicaMedia.ComputeDigest(manifest));
        return NativeReplicaMedia.IsApproved(approval) ? new(new(scope.ScopeDigest, mediaScope), approval) : null;
    }
}

/// <summary>Carries the authored file approval and its exact request on the existing native media channel.</summary>
/// <remarks>2026-12-13: TR-LIBRARYREPLICA-ARCH-001#ac-contract uses the same wire envelope for baseline and edit media.</remarks>
internal sealed record DirectNativeImportMediaOffer(DirectNativeMediaRequest Request, NativeApprovedReplicaMedia Approval)
{
    internal DirectNativeMediaFileRequest FileRequest => new(Request, Approval.ApprovedManifestDigest, Approval.Manifest.Files[0].FileId);
}
