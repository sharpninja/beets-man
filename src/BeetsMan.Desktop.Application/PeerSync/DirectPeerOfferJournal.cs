using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Application.PeerSync;

/// <summary>Retains the command's reviewed selection and the exact offer, awaiting or confirmed by its responder.</summary>
/// <remarks>2026-11-29: Preserve the original consent fingerprint across retry for FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
public sealed record DirectPeerOfferAdmission(Guid CandidateId, long CandidateRevision, string IntentDigest, DirectPeerAgreementState Proposal,
    ImmutableArray<byte> ResponderTicket, bool Delivered);

public sealed partial class DirectPeerAgreementJournal
{
    /// <summary>Reads the original outgoing operation before resolving any live candidate.</summary>
    public Task<Outcome<DirectPeerOfferAdmission?>> ReadOfferAsync(Guid localInstanceId, Guid operationId, CancellationToken token) =>
        writes.ExecuteAsync<DirectPeerOfferAdmission?>(repository =>
            repository.ReadAdmissionKind(localInstanceId, operationId) is { } kind &&
            !string.Equals(kind, nameof(CreateDirectPeerProposal), StringComparison.Ordinal)
                ? new Outcome<DirectPeerOfferAdmission?>.Conflict("direct-peer-operation-reused", null)
                : new Outcome<DirectPeerOfferAdmission?>.Success(repository.FindOffer(localInstanceId, operationId)), token);

    /// <summary>Atomically saves the original proposal and command receipt after verifying the responder's ticket.</summary>
    public Task<Outcome<DirectPeerOfferAdmission>> AdmitOfferAsync(CreateDirectPeerProposal command, DirectPeerProposalTranscript transcript,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity authenticatedPeer, ImmutableArray<byte> responderTicket, CancellationToken token) =>
        writes.ExecuteAsync<DirectPeerOfferAdmission>(repository =>
        {
            var open = DirectPeerAgreementState.Open(transcript, local, authenticatedPeer, clock.GetUtcNow());
            if (open is not Outcome<DirectPeerAgreementState>.Success accepted)
                return Library.LibraryBatchHandlers.CopyFailure<DirectPeerAgreementState, DirectPeerOfferAdmission>(open);
            if (transcript.Initiator.InstanceId != local.InstanceId || transcript.Terms != command.Terms ||
                command.CandidateId == Guid.Empty || command.ExpectedCandidateRevision <= 0 ||
                !DirectPeerAgreementProof.VerifyOfferTicket(accepted.Value.TermsDigest, authenticatedPeer, responderTicket))
                return new Outcome<DirectPeerOfferAdmission>.Invalid([new("direct-peer-offer-ticket-invalid")]);

            var digest = DirectPeerAgreementProof.GetOfferIntentDigest(command);
            if (repository.ReadAdmissionKind(local.InstanceId, transcript.ProposalId) is { } kind &&
                !string.Equals(kind, nameof(CreateDirectPeerProposal), StringComparison.Ordinal))
                return new Outcome<DirectPeerOfferAdmission>.Conflict("direct-peer-operation-reused", null);
            if (repository.FindOffer(local.InstanceId, transcript.ProposalId) is { } prior)
                return string.Equals(prior.IntentDigest, digest, StringComparison.Ordinal)
                    ? new Outcome<DirectPeerOfferAdmission>.Success(prior)
                    : new Outcome<DirectPeerOfferAdmission>.Conflict("direct-peer-operation-reused", prior.Proposal.Revision);
            if (repository.Find(transcript.ProposalId) is { } occupied)
                return new Outcome<DirectPeerOfferAdmission>.Conflict("direct-peer-operation-reused", occupied.Revision);
            if (!repository.TrySave(accepted.Value))
                return new Outcome<DirectPeerOfferAdmission>.Conflict("direct-peer-proposal-changed", null);

            var admission = new DirectPeerOfferAdmission(command.CandidateId, command.ExpectedCandidateRevision, digest, accepted.Value, responderTicket, false);
            repository.AddOffer(admission);
            return new Outcome<DirectPeerOfferAdmission>.Success(admission);
        }, token);

    /// <summary>Confirms only the receipt for the saved digest and the same authenticated peer pair.</summary>
    public Task<Outcome<DirectPeerOfferAdmission>> ConfirmOfferAsync(Guid operationId, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity authenticatedPeer, string termsDigest, CancellationToken token) => writes.ExecuteAsync<DirectPeerOfferAdmission>(repository =>
    {
        var offer = repository.FindOffer(local.InstanceId, operationId);
        if (offer is null || !offer.Proposal.ContainsPeerPair(local, authenticatedPeer) ||
            !string.Equals(offer.Proposal.TermsDigest, termsDigest, StringComparison.Ordinal))
            return new Outcome<DirectPeerOfferAdmission>.Invalid([new("direct-peer-offer-receipt-mismatch")]);
        if (!offer.Delivered)
            repository.ConfirmOffer(local.InstanceId, operationId);
        return new Outcome<DirectPeerOfferAdmission>.Success(offer with { Delivered = true });
    }, token);
}
