using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Bootstrap;

namespace BeetsMan.Desktop.Adapters.PeerSync;

internal sealed partial class DirectPeerDesktopNetwork
{
    private static readonly TimeSpan OfferValidity = TimeSpan.FromMinutes(5);

    /// <inheritdoc />
    public async Task<Outcome<DirectPeerProposalReview>> CreateOfferAsync(CreateDirectPeerProposal command, CommandContext context, CancellationToken token)
    {
        DirectPeerOfferAdmission? offer = null;
        var known = await identities.ReadRememberedAsync(token).ConfigureAwait(false);
        if (known is not Outcome<DirectPeerIdentityRecord?>.Success saved)
            return ForwardFailure<DirectPeerIdentityRecord?, DirectPeerProposalReview>(known);
        if (saved.Value is { } local)
        {
            var read = await agreements.ReadOfferAsync(local.Identity.InstanceId, context.OperationId, token).ConfigureAwait(false);
            if (read is not Outcome<DirectPeerOfferAdmission?>.Success retained)
                return ForwardFailure<DirectPeerOfferAdmission?, DirectPeerProposalReview>(read);
            offer = retained.Value;
            if (offer is not null)
            {
                if (!string.Equals(offer.IntentDigest, DirectPeerAgreementProof.GetOfferIntentDigest(command), StringComparison.Ordinal))
                    return new Outcome<DirectPeerProposalReview>.Conflict("direct-peer-operation-reused", offer.Proposal.Revision);
                if (offer.Delivered)
                    return Receipt(offer);
                if (offer.Proposal.Transcript.ExpiresAtUtc <= clock.GetUtcNow())
                    return new Outcome<DirectPeerProposalReview>.Invalid([new("direct-peer-proposal-expired")]);
                if (offer.Proposal.Revocation is not null)
                    return new Outcome<DirectPeerProposalReview>.Invalid([new("agreement-revoked")]);
            }
        }

        if (active is not { Identity: var identity } || !index.Read(true, 0).IsRunning)
            return new Outcome<DirectPeerProposalReview>.DependencyFailure("direct-peer-discovery-inactive", true);
        if (offer is not null)
            return await ResumeOfferAsync(command, context, identity, offer, token).ConfigureAwait(false);
        var observed = index.Resolve(command.CandidateId, command.ExpectedCandidateRevision);
        if (observed is not Outcome<DirectPeerAdvertisement>.Success route)
            return ForwardFailure<DirectPeerAdvertisement, DirectPeerProposalReview>(observed);
        return await ConnectOfferAsync(command, context, route.Value, identity, null, token).ConfigureAwait(false);
    }

    private async Task<Outcome<DirectPeerProposalReview>> ResumeOfferAsync(CreateDirectPeerProposal command, CommandContext context,
        DirectPeerIdentityLease identity, DirectPeerOfferAdmission offer, CancellationToken token)
    {
        using var delivery = CancellationTokenSource.CreateLinkedTokenSource(token);
        delivery.CancelAfter(IncomingDeadline);
        foreach (var candidate in Routes(offer.CandidateId))
        {
            if (delivery.IsCancellationRequested)
                break;
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(delivery.Token);
            attempt.CancelAfter(CandidateTimeout);
            var result = await ConnectOfferAsync(command, context, candidate, identity, offer, attempt.Token).ConfigureAwait(false);
            if (result is not Outcome<DirectPeerProposalReview>.DependencyFailure)
                return result;
        }
        return DeliveryFailure(offer);
    }

    private async Task<Outcome<DirectPeerProposalReview>> ConnectOfferAsync(CreateDirectPeerProposal command, CommandContext context,
        DirectPeerAdvertisement route, DirectPeerIdentityLease identity, DirectPeerOfferAdmission? offer, CancellationToken caller)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(caller);
        deadline.CancelAfter(IncomingDeadline);
        var token = deadline.Token;
        try
        {
            var expected = offer?.Proposal.Transcript.Responder;
            return await WithPeerAsync<Outcome<DirectPeerProposalReview>>(route, identity, expected, async (session, cancellation) =>
            {
                var correlation = context.Request.CorrelationId;
                if (offer is null)
                {
                    if (command.Terms.BaselineSourceId != identity.Identity.InstanceId && command.Terms.BaselineSourceId != session.Peer.InstanceId)
                        return new Outcome<DirectPeerProposalReview>.Invalid([new("direct-peer-baseline-source-mismatch", "BaselineSourceId")]);
                    var (transcript, ticket) = await session.RequestOfferTicketAsync(context.OperationId, command.Terms,
                        clock.GetUtcNow().Add(OfferValidity), correlation, cancellation).ConfigureAwait(false);
                    var current = index.Resolve(command.CandidateId, command.ExpectedCandidateRevision);
                    if (current is not Outcome<DirectPeerAdvertisement>.Success)
                        return ForwardFailure<DirectPeerAdvertisement, DirectPeerProposalReview>(current);
                    var admitted = await agreements.AdmitOfferAsync(command, transcript, identity.Identity, session.Peer, ticket, cancellation).ConfigureAwait(false);
                    if (admitted is not Outcome<DirectPeerOfferAdmission>.Success prepared)
                        return ForwardFailure<DirectPeerOfferAdmission, DirectPeerProposalReview>(admitted);
                    offer = prepared.Value;
                }

                var digest = await session.PublishOfferAsync(offer, correlation, cancellation).ConfigureAwait(false);
                var confirmed = await agreements.ConfirmOfferAsync(context.OperationId, identity.Identity, session.Peer, digest, CancellationToken.None)
                    .ConfigureAwait(false);
                return confirmed is Outcome<DirectPeerOfferAdmission>.Success accepted ? Receipt(accepted.Value)
                    : ForwardFailure<DirectPeerOfferAdmission, DirectPeerProposalReview>(confirmed);
            }, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            return offer is null && caller.IsCancellationRequested ? new Outcome<DirectPeerProposalReview>.Cancelled() : DeliveryFailure(offer);
        }
        catch (ArgumentException error) when (string.Equals(error.ParamName, "terms", StringComparison.Ordinal))
        {
            return new Outcome<DirectPeerProposalReview>.Invalid([new("direct-peer-invalid-proposal", "Terms")]);
        }
        catch (Exception error) when (DesktopFaults.IsRecoverable(error))
        {
            DesktopFaults.Report(logger, DesktopFaults.Request, error, context.Request.CorrelationId);
            return DeliveryFailure(offer);
        }
    }

    private static Outcome<DirectPeerProposalReview> DeliveryFailure(DirectPeerOfferAdmission? offer) =>
        new Outcome<DirectPeerProposalReview>.DependencyFailure(offer is null ? "direct-peer-offer-unavailable" : "direct-peer-offer-delivery-pending", true);

    private static Outcome<DirectPeerProposalReview> Receipt(DirectPeerOfferAdmission offer) =>
        new Outcome<DirectPeerProposalReview>.Success(offer.Proposal.DescribeInitialOffer());
}
