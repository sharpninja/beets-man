using System.Text.Json;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Adapters.PeerSync;

public sealed partial class DirectPeerPairingSession
{
    /// <summary>Delivers one exact reviewed Keep Local rating to the mutually authenticated original author.</summary>
    internal async Task OfferNativeRatingResolutionAsync(DirectNativeRatingResolutionOffer offer, LiteDbDesktopPlaylistStore store,
        CancellationToken wire, CancellationToken durable)
    {
        if (!DirectNativeRatingResolutionJson.IsOffer(offer) || offer.Expected.Scope.AuthorInstanceId != Peer.InstanceId ||
            offer.Expected.Scope.RecipientInstanceId != local.InstanceId)
            throw new InvalidDataException("The rating resolution does not belong to these endpoints.");
        var scope = offer.Expected.Scope;
        var correlation = Guid.NewGuid();
        var request = JsonSerializer.SerializeToUtf8Bytes(offer, DirectNativeRatingResolutionJson.Default.DirectNativeRatingResolutionOffer);
        await channel.WriteAsync(new(DirectPeerControlKind.NativeRatingResolutionOffer, scope.AgreementId, correlation, [.. request]), wire).ConfigureAwait(false);
        var body = await ReadExpectedNativeEditFrameAsync(DirectPeerControlKind.NativeRatingResolutionResult, scope.AgreementId, correlation, wire)
            .ConfigureAwait(false);
        var result = JsonSerializer.Deserialize(body.AsSpan(), DirectNativeRatingResolutionJson.Default.DirectNativeRatingResolutionResult);
        if (!DirectNativeRatingResolutionJson.Matches(offer, result) ||
            await store.CompleteDirectNativeRatingResolutionAsync(offer, result!, local, Peer, durable).ConfigureAwait(false) is not Outcome<bool>.Success { Value: true })
            throw new InvalidDataException("The rating resolution did not verify against the reviewed owning values.");
    }

    /// <summary>Returns the original author's distinct replacement proof or its independently observed newer value.</summary>
    internal async Task ServeNativeRatingResolutionAsync(DirectPeerControlFrame request, LiteDbDesktopPlaylistStore store, CancellationToken wire)
    {
        var offer = JsonSerializer.Deserialize(request.Payload.AsSpan(), DirectNativeRatingResolutionJson.Default.DirectNativeRatingResolutionOffer);
        if (request.Kind != DirectPeerControlKind.NativeRatingResolutionOffer || !DirectNativeRatingResolutionJson.IsOffer(offer) ||
            offer!.Expected.Scope is not { } scope || scope.AgreementId != request.ScopeId ||
            scope.AuthorInstanceId != local.InstanceId || scope.RecipientInstanceId != Peer.InstanceId)
            throw new InvalidDataException("The rating resolution request does not match the authenticated replica.");
        if (await store.ConfirmDirectNativeRatingResolutionAsAuthorAsync(offer, local, Peer, wire).ConfigureAwait(false) is not
            Outcome<DirectNativeRatingResolutionResult>.Success { Value: var result })
            return;
        var payload = JsonSerializer.SerializeToUtf8Bytes(result, DirectNativeRatingResolutionJson.Default.DirectNativeRatingResolutionResult);
        await channel.WriteAsync(new(DirectPeerControlKind.NativeRatingResolutionResult, request.ScopeId, request.CorrelationId, [.. payload]), wire)
            .ConfigureAwait(false);
    }
}
