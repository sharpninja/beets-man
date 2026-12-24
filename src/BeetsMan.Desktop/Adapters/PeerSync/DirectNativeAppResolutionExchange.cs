using System.Text.Json;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Adapters.PeerSync;

public sealed partial class DirectPeerPairingSession
{
    /// <summary>Delivers a pinned whole-group Keep Local choice to the authenticated original author.</summary>
    internal async Task OfferNativeAppResolutionAsync(DirectNativeAppResolutionOffer offer, LiteDbDesktopPlaylistStore store,
        CancellationToken wire, CancellationToken durable)
    {
        var scope = offer.Expected.Scope;
        if (!scope.IsValid() || scope.AuthorInstanceId != Peer.InstanceId || scope.RecipientInstanceId != local.InstanceId)
            throw new InvalidDataException("The app-owned resolution does not belong to these endpoints.");
        var correlation = Guid.NewGuid();
        var request = new DirectPeerControlFrame(DirectPeerControlKind.NativeAppResolutionOfferHeader, scope.AgreementId, correlation, []);
        await WriteNativeReplicaBodyAsync(request, scope, request.Kind, DirectPeerControlKind.NativeAppResolutionOfferChunk,
            JsonSerializer.SerializeToUtf8Bytes(offer, DirectNativeAppResolutionJson.Default.DirectNativeAppResolutionOffer), wire).ConfigureAwait(false);
        var body = await ReadNativeReplicaBodyAsync(scope, correlation, DirectPeerControlKind.NativeAppResolutionResultHeader,
            DirectPeerControlKind.NativeAppResolutionResultChunk, wire).ConfigureAwait(false);
        var result = JsonSerializer.Deserialize(body, DirectNativeAppResolutionJson.Default.DirectNativeAppResolutionResult);
        if (!DirectNativeAppResolutionJson.Matches(offer, result) ||
            await store.CompleteDirectNativeAppResolutionAsync(offer, result!, local, Peer, durable).ConfigureAwait(false) is not Outcome<bool>.Success { Value: true })
            throw new InvalidDataException("The app-owned resolution did not verify against the reviewed group.");
    }

    /// <summary>Returns a separate durable replacement proof or the original author's current competing group.</summary>
    internal async Task ServeNativeAppResolutionAsync(DirectPeerControlFrame first, LiteDbDesktopPlaylistStore store, CancellationToken wire)
    {
        var header = DirectNativeBaselineWire.ReadHeader(first.Payload);
        var data = await ReadNativeReplicaBodyRangesAsync(first.ScopeId, header.SnapshotId, first.CorrelationId, first.Payload,
            DirectPeerControlKind.NativeAppResolutionOfferChunk, wire).ConfigureAwait(false);
        var offer = JsonSerializer.Deserialize(data, DirectNativeAppResolutionJson.Default.DirectNativeAppResolutionOffer);
        if (offer is not { Expected.Scope: { } scope } || scope.AgreementId != first.ScopeId || scope.BaselineSnapshotId != header.SnapshotId ||
            scope.AuthorInstanceId != local.InstanceId || scope.RecipientInstanceId != Peer.InstanceId)
            throw new InvalidDataException("The app-owned resolution changed its authenticated peer or baseline.");
        if (await store.ConfirmDirectNativeAppResolutionAsAuthorAsync(offer, local, Peer, wire).ConfigureAwait(false) is not
            Outcome<DirectNativeAppResolutionResult>.Success { Value: var result })
            return;
        await WriteNativeReplicaBodyAsync(first, scope, DirectPeerControlKind.NativeAppResolutionResultHeader, DirectPeerControlKind.NativeAppResolutionResultChunk,
            JsonSerializer.SerializeToUtf8Bytes(result, DirectNativeAppResolutionJson.Default.DirectNativeAppResolutionResult), wire).ConfigureAwait(false);
    }
}
