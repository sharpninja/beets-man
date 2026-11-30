using System.Collections.Immutable;
using System.Security.Authentication;
using System.Security.Cryptography;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;

namespace BeetsMan.Desktop.Adapters.PeerSync;

public sealed partial class DirectPeerPairingSession
{
    /// <summary>Requests the responder's signed ticket for this connection's exact proposal before the offer is admitted.</summary>
    /// <remarks>2026-11-29: Pin an outgoing FR-PEERSYNC-001#ac-mutual-agreement transcript before attempting distribution.</remarks>
    internal async Task<(DirectPeerProposalTranscript Transcript, ImmutableArray<byte> Ticket)> RequestOfferTicketAsync(
        Guid proposalId, DirectPeerTerms terms, DateTimeOffset expiresAtUtc, Guid correlationId, CancellationToken token)
    {
        var transcript = new DirectPeerProposalTranscript(proposalId, local, Peer, localNonce, peerNonce, terms, expiresAtUtc);
        if (!DirectPeerAgreementProof.IsValid(transcript))
            throw new ArgumentException("The direct peer proposal terms do not match the connected identities.", nameof(terms));

        await channel.WriteAsync(new(DirectPeerControlKind.OfferChallenge, proposalId, correlationId, EncodeTerms(terms, expiresAtUtc)), token)
            .ConfigureAwait(false);
        var ticket = await ReadResponseAsync(DirectPeerControlKind.OfferTicket, proposalId, correlationId, token).ConfigureAwait(false);
        if (!DirectPeerAgreementProof.VerifyOfferTicket(DirectPeerAgreementProof.GetTermsDigest(transcript), Peer, ticket))
            throw new AuthenticationException("The direct peer offer ticket does not match the proposed terms.");
        return (transcript, ticket);
    }

    /// <summary>Sends an admitted offer over an authenticated pair and waits for its exact persisted delivery receipt.</summary>
    internal async Task<string> PublishOfferAsync(DirectPeerOfferAdmission offer, Guid correlationId, CancellationToken token)
    {
        var entry = offer.Proposal;
        var transcript = entry.Transcript;
        if (!entry.ContainsPeerPair(local, Peer) || transcript.Initiator.InstanceId != local.InstanceId)
            throw new AuthenticationException("The direct peer offer is bound to another identity pair.");
        ImmutableArray<byte> payload = [.. EncodeTerms(transcript.Terms, transcript.ExpiresAtUtc), .. transcript.InitiatorNonce,
            .. transcript.ResponderNonce, .. offer.ResponderTicket];
        await channel.WriteAsync(new(DirectPeerControlKind.Proposal, transcript.ProposalId, correlationId, payload), token).ConfigureAwait(false);
        var receipt = await ReadResponseAsync(DirectPeerControlKind.OfferReceipt, transcript.ProposalId, correlationId, token).ConfigureAwait(false);
        return Convert.ToHexString(receipt.AsSpan());
    }

    /// <summary>Receives one offer or signed decision and acknowledges it only after the journal commits.</summary>
    internal async Task<Outcome<DirectPeerAgreementState>> ReceiveDesktopControlAsync(DirectPeerIdentityLease identity, TimeProvider clock,
        CancellationToken token) => await ReceiveDesktopMessageAsync(identity, clock, await channel.ReadAsync(token).ConfigureAwait(false), token).ConfigureAwait(false);

    /// <summary>Processes the first control message already selected by the desktop listener.</summary>
    internal async Task<Outcome<DirectPeerAgreementState>> ReceiveDesktopMessageAsync(DirectPeerIdentityLease identity, TimeProvider clock,
        DirectPeerControlFrame? frame, CancellationToken token)
    {
        if (frame is { Kind: DirectPeerControlKind.Decision or DirectPeerControlKind.ControlState })
            return await ReceiveControlProofAsync(frame, token).ConfigureAwait(false);

        DirectPeerAgreementState? challenged = null;
        if (frame is { Kind: DirectPeerControlKind.OfferChallenge })
        {
            var issued = await IssueChallengeAsync(frame, identity, clock, token).ConfigureAwait(false);
            if (issued is not Outcome<DirectPeerAgreementState>.Success accepted)
                return issued;
            challenged = accepted.Value;
            var offered = await channel.ReadAsync(token).ConfigureAwait(false);
            if (offered is null || offered.ScopeId != frame.ScopeId || offered.CorrelationId != frame.CorrelationId)
                return Invalid("direct-peer-offer-challenge-mismatch");
            frame = offered;
        }

        if (frame is not { Kind: DirectPeerControlKind.Proposal } || !TryReadProposal(frame, out var transcript))
            return Invalid("direct-peer-malformed-proposal");
        if (challenged is not null && !string.Equals(challenged.TermsDigest, DirectPeerAgreementProof.GetTermsDigest(transcript), StringComparison.Ordinal))
            return Invalid("direct-peer-offer-challenge-mismatch");

        var saved = await journal.OpenAsync(transcript, local, Peer, token).ConfigureAwait(false);
        if (saved is Outcome<DirectPeerAgreementState>.Success success)
            await channel.WriteAsync(new(DirectPeerControlKind.OfferReceipt, frame.ScopeId, frame.CorrelationId,
                [.. Convert.FromHexString(success.Value.TermsDigest)]), token).ConfigureAwait(false);
        return saved;
    }

    /// <summary>Sends an exact retained proof and validates the recipient's durable response on the same pinned connection.</summary>
    internal async Task PublishControlProofAsync(DirectPeerPendingControl pending, Guid correlation, CancellationToken token)
    {
        var proof = pending.Proof;
        if (Peer.InstanceId != pending.Peer.InstanceId || !Peer.SubjectPublicKeyInfo.AsSpan().SequenceEqual(pending.Peer.SubjectPublicKeyInfo.AsSpan()) ||
            proof.SignerId != local.InstanceId)
            throw new AuthenticationException("The pending direct peer decision belongs to a different identity pair.");
        var payload = EncodeProof(proof);
        await channel.WriteAsync(new(ProofFrameKind(proof.Kind), pending.ScopeId, correlation, payload), token).ConfigureAwait(false);
        var reply = await ReadResponseAsync(DirectPeerControlKind.ControlReceipt, pending.ScopeId, correlation, token).ConfigureAwait(false);
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(payload.AsSpan()), reply.AsSpan()))
            throw new AuthenticationException("The direct peer did not acknowledge the exact signed decision.");
    }

    private async Task<Outcome<DirectPeerAgreementState>> ReceiveControlProofAsync(DirectPeerControlFrame frame, CancellationToken token)
    {
        if (!TryReadProof(frame, out var proof))
            return Invalid("direct-peer-malformed-proof");
        var saved = await journal.RecordOverChannelAsync(frame.ScopeId, Peer, local, proof, expectedRevision: null, token).ConfigureAwait(false);
        if (saved is not Outcome<DirectPeerAgreementState>.Success accepted)
            return saved;

        var retained = accepted.Value.FindProof(Peer.InstanceId, proof.Kind);
        var observesSameTerminalEffect = proof.Kind == DirectPeerProofKind.Revoke && accepted.Value.Revocation is not null;
        if (!observesSameTerminalEffect && (retained is null || !retained.Signature.AsSpan().SequenceEqual(proof.Signature.AsSpan())))
            return Invalid("direct-peer-proof-receipt-mismatch");
        await channel.WriteAsync(new(DirectPeerControlKind.ControlReceipt, frame.ScopeId, frame.CorrelationId,
            [.. SHA256.HashData(frame.Payload.AsSpan())]), token).ConfigureAwait(false);
        return saved;
    }

    private async Task<Outcome<DirectPeerAgreementState>> IssueChallengeAsync(DirectPeerControlFrame frame, DirectPeerIdentityLease identity,
        TimeProvider clock, CancellationToken token)
    {
        if (!TryReadTerms(frame.Payload, out var terms, out var expiry))
            return Invalid("direct-peer-malformed-proposal");
        var transcript = new DirectPeerProposalTranscript(frame.ScopeId, Peer, local, peerNonce, localNonce, terms, expiry);
        var opened = DirectPeerAgreementState.Open(transcript, local, Peer, clock.GetUtcNow());
        if (opened is Outcome<DirectPeerAgreementState>.Success accepted)
            await channel.WriteAsync(new(DirectPeerControlKind.OfferTicket, frame.ScopeId, frame.CorrelationId,
                identity.IssueOfferTicket(accepted.Value.TermsDigest)), token).ConfigureAwait(false);
        return opened;
    }

    private bool TryReadProposal(DirectPeerControlFrame frame, out DirectPeerProposalTranscript transcript)
    {
        transcript = null!;
        if (frame.Payload.Length == ProposalLength && TryReadTerms(frame.Payload, out var fresh, out var expires))
        {
            transcript = new(frame.ScopeId, Peer, local, peerNonce, localNonce, fresh, expires);
            return true;
        }

        const int ticketOffset = ProposalLength + 2 * NonceLength;
        if (frame.Payload.Length is <= ticketOffset or > ticketOffset + MaxSignatureLength ||
            !TryReadTerms(frame.Payload[..ProposalLength], out var terms, out var expiry))
            return false;

        transcript = new(frame.ScopeId, Peer, local, frame.Payload.Slice(ProposalLength, NonceLength),
            frame.Payload.Slice(ProposalLength + NonceLength, NonceLength), terms, expiry);
        return DirectPeerAgreementProof.IsValid(transcript) && DirectPeerAgreementProof.VerifyOfferTicket(
            DirectPeerAgreementProof.GetTermsDigest(transcript), local, frame.Payload[ticketOffset..]);
    }

    private async Task<ImmutableArray<byte>> ReadResponseAsync(DirectPeerControlKind kind, Guid scope, Guid correlation, CancellationToken token)
    {
        var frame = await channel.ReadAsync(token).ConfigureAwait(false);
        if (frame is null || frame.Kind != kind || frame.ScopeId != scope || frame.CorrelationId != correlation)
            throw new InvalidDataException("The direct peer response did not match the current request.");
        return frame.Payload;
    }
}
