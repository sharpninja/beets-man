using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Authorizes an edit's audio against the current authenticated agreement and the exact durable outbound operation.</summary>
    /// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-native-pending-track and ac-durable-reconciliation release only the exact reviewed generation under live consent.</remarks>
    internal Task<Outcome<DirectNativeMediaSourceAdmission?>> ReadDirectNativeEditMediaAsync(DirectNativeMediaRequest request,
        string? manifestDigest, DirectPeerPublicIdentity local, DirectPeerPublicIdentity recipient, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<DirectNativeMediaSourceAdmission?>(repository =>
        {
            var key = request.Scope.Baseline;
            if (key.OriginInstanceId != local.InstanceId || repository.Find(key.AgreementId) is not { } state ||
                !state.AllowsPeer(key.AgreementId, local, recipient, request.ApprovedScopeDigest) || !AllowsSourceAudio(state, local.InstanceId) ||
                ReadDirectNativeEditWork(repository, state, local, recipient) is not Outcome<DirectNativeEditPeerWork?>.Success { Value.Outbound: var scope } ||
                key.LibraryId != scope.LibraryId || ResolveDirectNativeEditBinding(repository, scope, local, recipient) is not { } authority ||
                authority.ReceiverCatalogId is { } admittedCatalog && admittedCatalog != request.Scope.LocalCatalogId)
                return NativeEditDenied<DirectNativeMediaSourceAdmission?>();

            var row = database.GetCollection<BsonDocument>(NativeEditOutboxCollection).FindById(
                NativeOutboxId(new NativeEditOutboxKey(key.LibraryId, key.OriginInstanceId, key.OperationId)));
            if (row is null || row["DeliveryState"].AsDocument["State"].AsString != "Deliverable")
                return NativeEditDenied<DirectNativeMediaSourceAdmission?>();
            var target = NativeDeliveryTargets(row).SingleOrDefault(entry => entry["AgreementId"].AsGuid == scope.AgreementId &&
                entry["RecipientInstanceId"].AsGuid == recipient.InstanceId);
            if (target is null || !target["Position"].IsInt64 || target["Position"].AsInt64 <= 0 ||
                ReadDirectNativeEditFrame(scope, authority, target["Position"].AsInt64, token) is not Outcome<DirectNativeEditFrame?>.Success { Value: { } frame } ||
                frame.Delivery.Key.OperationId != key.OperationId ||
                DirectNativeImportMedia.Create(frame, request.Scope.LocalCatalogId) is not { } offer || offer.Request != request ||
                manifestDigest is not null && !string.Equals(manifestDigest, offer.Approval.ApprovedManifestDigest, StringComparison.Ordinal))
                return NativeEditDenied<DirectNativeMediaSourceAdmission?>();

            return new Outcome<DirectNativeMediaSourceAdmission?>.Success(new(authority.Binding.MusicRoot, offer.Approval));
        }, token), token);
}
