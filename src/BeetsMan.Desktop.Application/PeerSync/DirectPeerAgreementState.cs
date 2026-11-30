using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Application.PeerSync;

/// <summary>Retains the approved transcript and signed transitions for one direct agreement.</summary>
/// <remarks>2026-11-29: Apply identity-bound decisions and terminal revocation for FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
public sealed record DirectPeerAgreementState
{
    private DirectPeerAgreementState(DirectPeerProposalTranscript transcript, string termsDigest)
    {
        Transcript = transcript;
        TermsDigest = termsDigest;
    }

    /// <summary>Gets the exact proposal shown on both desktops.</summary>
    public DirectPeerProposalTranscript Transcript { get; }

    /// <summary>Gets the canonical fingerprint signed by both desktop identities.</summary>
    public string TermsDigest { get; }

    /// <summary>Gets the stored revision used by local commands that act on reviewed state.</summary>
    public long Revision { get; private init; } = 1;

    /// <summary>Gets the verified decision received from the initiator.</summary>
    public DirectPeerSignedProof? InitiatorDecision { get; private init; }

    /// <summary>Gets the verified decision received from the responder.</summary>
    public DirectPeerSignedProof? ResponderDecision { get; private init; }

    /// <summary>Gets the retained revocation proof for control-only reconnect.</summary>
    public DirectPeerSignedProof? Revocation { get; private init; }

    /// <summary>Gets whether both exact decisions were accepted before revocation.</summary>
    public bool IsActive => HasReciprocalConsent && Revocation is null;

    /// <summary>Gets whether the persisted transcript ever received both approvals.</summary>
    public bool HasReciprocalConsent => InitiatorDecision?.Kind == DirectPeerProofKind.Approve && ResponderDecision?.Kind == DirectPeerProofKind.Approve;

    /// <summary>Gets the exact signed decision or revocation retained for that participant and intent.</summary>
    public DirectPeerSignedProof? FindProof(Guid signer, DirectPeerProofKind kind)
    {
        var proof = kind == DirectPeerProofKind.Revoke ? Revocation : signer == Transcript.Initiator.InstanceId ? InitiatorDecision : ResponderDecision;
        return proof is not null && proof.SignerId == signer && proof.Kind == kind ? proof : null;
    }

    /// <summary>Returns the initial review used by a durable create-proposal receipt.</summary>
    public DirectPeerProposalReview DescribeInitialOffer() => new(Transcript.ProposalId, 1, Transcript.Initiator.Describe(),
        Transcript.Responder.Describe(), Transcript.Terms, TermsDigest, TermsDigest, Transcript.ExpiresAtUtc, DirectPeerProposalStatus.Pending, false, false);

    /// <summary>Starts one unexpired proposal after checking the transcript and the TLS identity of the other peer.</summary>
    public static Outcome<DirectPeerAgreementState> Open(DirectPeerProposalTranscript transcript, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity authenticatedPeer, DateTimeOffset now)
    {
        if (!DirectPeerAgreementProof.IsValid(transcript))
            return Reject("direct-peer-invalid-proposal");
        var initiator = transcript.Initiator;
        var responder = transcript.Responder;
        if (!(Matches(initiator, local) && Matches(responder, authenticatedPeer)) &&
            !(Matches(responder, local) && Matches(initiator, authenticatedPeer)))
            return Reject("direct-peer-identity-mismatch");
        if (transcript.ExpiresAtUtc <= now)
            return Reject("direct-peer-proposal-expired");
        return Accept(new(transcript, DirectPeerAgreementProof.GetTermsDigest(transcript)));
    }

    /// <summary>Applies one verified local or remote proof without rewriting an earlier decision.</summary>
    public Outcome<DirectPeerAgreementState> Apply(DirectPeerPublicIdentity authenticatedSigner, DirectPeerSignedProof proof, DateTimeOffset now)
    {
        var initiator = Matches(Transcript.Initiator, authenticatedSigner);
        if (!initiator && !Matches(Transcript.Responder, authenticatedSigner))
            return Reject("direct-peer-identity-mismatch");
        if (!DirectPeerAgreementProof.Verify(TermsDigest, authenticatedSigner, proof))
            return Reject("direct-peer-invalid-proof");
        if (proof.Kind == DirectPeerProofKind.Revoke)
            return Revoke(proof);
        if (Revocation is not null)
            return Reject("agreement-revoked");

        var previous = initiator ? InitiatorDecision : ResponderDecision;
        if (HasReciprocalConsent && previous?.Kind == proof.Kind)
            return Accept(this);
        if (previous?.Kind == DirectPeerProofKind.Refuse || InitiatorDecision?.Kind == DirectPeerProofKind.Refuse ||
            ResponderDecision?.Kind == DirectPeerProofKind.Refuse)
            return previous?.Kind == proof.Kind ? Accept(this) : Reject("direct-peer-proposal-refused");
        if (Transcript.ExpiresAtUtc <= now)
            return Reject("direct-peer-proposal-expired");
        if (previous is not null)
            return previous.Kind == proof.Kind ? Accept(this) : new Outcome<DirectPeerAgreementState>.Conflict("direct-peer-decision-already-recorded", Revision);

        return Accept(initiator
            ? this with { InitiatorDecision = proof, Revision = Revision + 1 }
            : this with { ResponderDecision = proof, Revision = Revision + 1 });
    }

    /// <summary>Checks the current agreement against the live peer identity and the exact reviewed scope digest.</summary>
    public bool AllowsPeer(Guid agreementId, DirectPeerPublicIdentity local, DirectPeerPublicIdentity authenticatedPeer, string termsDigest) =>
        IsActive && Transcript.ProposalId == agreementId && string.Equals(TermsDigest, termsDigest, StringComparison.Ordinal) &&
        ContainsPeerPair(local, authenticatedPeer);

    /// <summary>Checks both endpoint identities for an initial or resumed control operation.</summary>
    /// <remarks>2026-11-29: Bind both TLS endpoints to the saved transcript for FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
    public bool ContainsPeerPair(DirectPeerPublicIdentity first, DirectPeerPublicIdentity second) =>
        (Matches(Transcript.Initiator, first) && Matches(Transcript.Responder, second)) ||
        (Matches(Transcript.Responder, first) && Matches(Transcript.Initiator, second));

    /// <summary>Projects consent as seen by the given participating desktop.</summary>
    public DirectPeerProposalDecision Describe(Guid localInstance, DateTimeOffset now)
    {
        var status = Revocation is not null ? DirectPeerProposalStatus.Revoked
            : HasReciprocalConsent ? DirectPeerProposalStatus.Accepted
            : InitiatorDecision?.Kind == DirectPeerProofKind.Refuse || ResponderDecision?.Kind == DirectPeerProofKind.Refuse
                ? DirectPeerProposalStatus.Refused
                : Transcript.ExpiresAtUtc <= now ? DirectPeerProposalStatus.Expired : DirectPeerProposalStatus.Pending;
        var localIsInitiator = Transcript.Initiator.InstanceId == localInstance;
        var localDecision = localIsInitiator ? InitiatorDecision : ResponderDecision;
        var otherDecision = localIsInitiator ? ResponderDecision : InitiatorDecision;
        return new(new(Transcript.ProposalId, Revision, Transcript.Initiator.Describe(), Transcript.Responder.Describe(), Transcript.Terms,
                TermsDigest, TermsDigest, Transcript.ExpiresAtUtc, status, localDecision?.Kind == DirectPeerProofKind.Approve,
                otherDecision?.Kind == DirectPeerProofKind.Approve), IsActive ? Transcript.ProposalId : null);
    }

    /// <summary>Rebuilds durable state after verifying its digest, decision identities, revocation and revision.</summary>
    /// <remarks>2026-11-29: Recheck stored authority before resuming FR-PEERSYNC-001#ac-mutual-agreement after restart.</remarks>
    public static Outcome<DirectPeerAgreementState> Restore(DirectPeerProposalTranscript transcript, string storedDigest, long revision,
        DirectPeerSignedProof? initiator, DirectPeerSignedProof? responder, DirectPeerSignedProof? revocation)
    {
        if (!DirectPeerAgreementProof.IsValid(transcript) ||
            !string.Equals(DirectPeerAgreementProof.GetTermsDigest(transcript), storedDigest, StringComparison.Ordinal) ||
            revision != 1 + (initiator is null ? 0 : 1) + (responder is null ? 0 : 1) + (revocation is null ? 0 : 1) ||
            !IsStoredDecision(transcript.Initiator, storedDigest, initiator) || !IsStoredDecision(transcript.Responder, storedDigest, responder) ||
            initiator?.Kind == DirectPeerProofKind.Refuse && responder?.Kind == DirectPeerProofKind.Refuse)
            return Reject("direct-peer-invalid-stored-agreement");

        if (revocation is not null && (revocation.Kind != DirectPeerProofKind.Revoke ||
            !DirectPeerAgreementProof.Verify(storedDigest, revocation.SignerId == transcript.Initiator.InstanceId ? transcript.Initiator : transcript.Responder, revocation)))
            return Reject("direct-peer-invalid-stored-agreement");

        return Accept(new(transcript, storedDigest) { Revision = revision, InitiatorDecision = initiator, ResponderDecision = responder, Revocation = revocation });
    }

    private static bool IsStoredDecision(DirectPeerPublicIdentity identity, string digest, DirectPeerSignedProof? decision) =>
        decision is null || (decision.Kind is DirectPeerProofKind.Approve or DirectPeerProofKind.Refuse && DirectPeerAgreementProof.Verify(digest, identity, decision));

    private Outcome<DirectPeerAgreementState> Revoke(DirectPeerSignedProof proof)
        => Accept(Revocation is null ? this with { Revocation = proof, Revision = Revision + 1 } : this);

    private static bool Matches(DirectPeerPublicIdentity expected, DirectPeerPublicIdentity actual) =>
        expected.InstanceId == actual.InstanceId && expected.SubjectPublicKeyInfo.AsSpan().SequenceEqual(actual.SubjectPublicKeyInfo.AsSpan());

    private static Outcome<DirectPeerAgreementState> Accept(DirectPeerAgreementState state) => new Outcome<DirectPeerAgreementState>.Success(state);

    private static Outcome<DirectPeerAgreementState> Reject(string code) => new Outcome<DirectPeerAgreementState>.Invalid([new(code)]);
}
