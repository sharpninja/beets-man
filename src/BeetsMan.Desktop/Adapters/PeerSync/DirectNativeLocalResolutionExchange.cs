using System.Text.Json;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;

namespace BeetsMan.Desktop.Adapters.PeerSync;

public sealed partial class DirectPeerPairingSession
{
    /// <summary>Offers the exact retained Keep Local value to the authenticated original author.</summary>
    internal async Task OfferNativeLocalResolutionAsync(DirectNativeLocalResolutionWork work, DirectNativeMetadataKeepLocal owner,
        CancellationToken wire, CancellationToken durable)
    {
        var offer = work.Offer;
        var scope = offer.Expected.Scope;
        if (!DirectNativeKeepLocalEvidence.IsOffer(offer) || scope.AuthorInstanceId != Peer.InstanceId || scope.RecipientInstanceId != local.InstanceId)
            throw new InvalidDataException("The Keep Local offer does not belong to these peer endpoints.");
        var correlation = Guid.NewGuid();
        var request = new DirectPeerControlFrame(DirectPeerControlKind.NativeResolutionOfferHeader, scope.AgreementId, correlation, []);
        await WriteNativeReplicaBodyAsync(request, scope, request.Kind, DirectPeerControlKind.NativeResolutionOfferChunk,
            JsonSerializer.SerializeToUtf8Bytes(offer, DirectNativeLocalResolutionJson.Default.DirectNativeLocalResolutionOffer), wire).ConfigureAwait(false);
        var body = await ReadNativeReplicaBodyAsync(scope, correlation, DirectPeerControlKind.NativeResolutionResultHeader,
            DirectPeerControlKind.NativeResolutionResultChunk, wire).ConfigureAwait(false);
        var result = JsonSerializer.Deserialize(body, DirectNativeLocalResolutionJson.Default.DirectNativeLocalResolutionResult);
        if (!DirectNativeKeepLocalEvidence.IsResult(offer, result))
            throw new InvalidDataException("The original author returned different Keep Local evidence.");
        if (await owner.RecordAuthorResultAsync(work, result!, local, Peer, durable).ConfigureAwait(false) is not Outcome<bool>.Success { Value: true })
            throw new InvalidDataException("The Keep Local result could not settle this recipient's original held position.");
    }

    /// <summary>Receives one bounded authorized offer and returns the independently persisted author result.</summary>
    internal async Task ServeNativeLocalResolutionAsync(DirectPeerControlFrame first, DirectNativeMetadataKeepLocal owner, CancellationToken wire)
    {
        var header = DirectNativeBaselineWire.ReadHeader(first.Payload);
        var body = await ReadNativeReplicaBodyRangesAsync(first.ScopeId, header.SnapshotId, first.CorrelationId, first.Payload,
            DirectPeerControlKind.NativeResolutionOfferChunk, wire).ConfigureAwait(false);
        var offer = JsonSerializer.Deserialize(body, DirectNativeLocalResolutionJson.Default.DirectNativeLocalResolutionOffer);
        if (!DirectNativeKeepLocalEvidence.IsOffer(offer) || offer!.Expected.Scope.AgreementId != first.ScopeId ||
            offer.Expected.Scope.BaselineSnapshotId != header.SnapshotId || offer.Expected.Scope.AuthorInstanceId != local.InstanceId ||
            offer.Expected.Scope.RecipientInstanceId != Peer.InstanceId)
            throw new InvalidDataException("The Keep Local offer changed its authenticated peer or baseline scope.");
        if (await owner.ConfirmAsAuthorAsync(offer, local, Peer, wire).ConfigureAwait(false) is not
            Outcome<DirectNativeLocalResolutionResult>.Success { Value: var result })
            return;
        await WriteNativeReplicaBodyAsync(first, offer.Expected.Scope, DirectPeerControlKind.NativeResolutionResultHeader,
            DirectPeerControlKind.NativeResolutionResultChunk,
            JsonSerializer.SerializeToUtf8Bytes(result, DirectNativeLocalResolutionJson.Default.DirectNativeLocalResolutionResult), wire).ConfigureAwait(false);
    }
}
