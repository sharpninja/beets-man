using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;

namespace BeetsMan.Desktop.Application.PeerSync;

/// <summary>Captures the exact proposal revision and local intent before writing a signed control decision.</summary>
/// <remarks>2026-11-29: Bind the reviewed fingerprint to FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
public sealed record DirectPeerControlIntent(Guid ScopeId, long ExpectedRevision, DirectPeerProofKind Kind, string? ReviewedDigest = null,
    string? ConfirmedFingerprint = null)
{
    public string RequestKind => Kind == DirectPeerProofKind.Revoke ? nameof(RevokeDirectPeerAgreement) : nameof(DecideDirectPeerProposal);
}

/// <summary>Preserves the original local decision receipt and the current delivery flag.</summary>
/// <remarks>2026-11-29: Support durable offline control for FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
public sealed record DirectPeerControlAdmission(Guid LocalId, Guid OperationId, string IntentDigest, DirectPeerProofKind Kind,
    DirectPeerProposalDecision Receipt, bool Delivered);

/// <summary>Names one signed control proof eligible for retransmission to the exact peer pair.</summary>
public sealed record DirectPeerPendingControl(Guid ScopeId, DirectPeerPublicIdentity Peer, DirectPeerSignedProof Proof);

public sealed partial class DirectPeerAgreementJournal
{
    /// <summary>Replays a matching operation before opening the signing key.</summary>
    public Task<Outcome<DirectPeerControlAdmission?>> ReadControlAsync(Guid localId, Guid operationId, DirectPeerControlIntent intent,
        CancellationToken token) => writes.ExecuteAsync(repository => FindControl(repository, localId, operationId, intent), token);

    /// <summary>Commits the signed proof and original receipt in one transaction.</summary>
    public Task<Outcome<DirectPeerControlAdmission>> RecordControlAsync(Guid operationId, DirectPeerControlIntent intent,
        DirectPeerIdentityLease identity, CancellationToken token) => writes.ExecuteAsync<DirectPeerControlAdmission>(repository =>
    {
        var local = identity.Identity;
        var replay = FindControl(repository, local.InstanceId, operationId, intent);
        if (replay is not Outcome<DirectPeerControlAdmission?>.Success known)
            return LibraryBatchHandlers.CopyFailure<DirectPeerControlAdmission?, DirectPeerControlAdmission>(replay);
        if (known.Value is not null)
            return new Outcome<DirectPeerControlAdmission>.Success(known.Value);
        if (repository.Find(intent.ScopeId) is not { } prior || (intent.Kind == DirectPeerProofKind.Revoke && !prior.HasReciprocalConsent))
            return new Outcome<DirectPeerControlAdmission>.Invalid([new("direct-peer-proposal-unavailable")]);
        var peer = PeerOf(prior, local.InstanceId);
        if (!prior.ContainsPeerPair(local, peer))
            return new Outcome<DirectPeerControlAdmission>.Invalid([new("direct-peer-identity-mismatch")]);
        if (intent.ExpectedRevision != prior.Revision)
            return new Outcome<DirectPeerControlAdmission>.Conflict("direct-peer-proposal-changed", prior.Revision);
        if (intent.Kind != DirectPeerProofKind.Revoke && !string.Equals(intent.ReviewedDigest, prior.TermsDigest, StringComparison.Ordinal))
            return new Outcome<DirectPeerControlAdmission>.Invalid([new("direct-peer-terms-mismatch", "ReviewedTermsDigest")]);
        if (intent.Kind == DirectPeerProofKind.Approve && !string.Equals(intent.ConfirmedFingerprint, prior.TermsDigest, StringComparison.Ordinal))
            return new Outcome<DirectPeerControlAdmission>.Invalid([new("direct-peer-fingerprint-mismatch", "ConfirmedFingerprint")]);

        var now = clock.GetUtcNow();
        var proof = prior.FindProof(local.InstanceId, intent.Kind) ?? identity.Sign(prior.TermsDigest, intent.Kind);
        var next = prior.Apply(local, proof, now);
        if (next is not Outcome<DirectPeerAgreementState>.Success applied)
            return LibraryBatchHandlers.CopyFailure<DirectPeerAgreementState, DirectPeerControlAdmission>(next);
        if (!ReferenceEquals(prior, applied.Value) && !repository.TrySave(applied.Value))
            return new Outcome<DirectPeerControlAdmission>.Conflict("direct-peer-proposal-changed", prior.Revision);

        var knownRevocation = applied.Value.Revocation is { } revoked && revoked.SignerId != local.InstanceId;
        var admission = new DirectPeerControlAdmission(local.InstanceId, operationId, DirectPeerAgreementProof.GetControlIntentDigest(intent),
            intent.Kind, applied.Value.Describe(local.InstanceId, now), knownRevocation);
        repository.AddControl(admission);
        return new Outcome<DirectPeerControlAdmission>.Success(admission);
    }, token);

    /// <summary>Reads exactly the retained local proofs that can still be delivered.</summary>
    public Task<Outcome<IReadOnlyList<DirectPeerPendingControl>>> PendingControlsAsync(DirectPeerPublicIdentity local, CancellationToken token) =>
        writes.ExecuteAsync<IReadOnlyList<DirectPeerPendingControl>>(repository =>
        {
            List<DirectPeerPendingControl> result = [];
            var seen = new HashSet<(Guid, DirectPeerProofKind)>();
            var now = clock.GetUtcNow();
            foreach (var id in repository.PendingControlIds(local.InstanceId))
            {
                if (repository.FindControl(local.InstanceId, id) is not { } admission ||
                    !seen.Add((admission.Receipt.Review.ProposalId, admission.Kind)))
                    continue;
                var scope = admission.Receipt.Review.ProposalId;
                var state = repository.Find(scope);
                if (state is null || (admission.Kind != DirectPeerProofKind.Revoke &&
                    (state.Revocation is not null || !state.IsActive && state.Transcript.ExpiresAtUtc <= now)) ||
                    state.FindProof(local.InstanceId, admission.Kind) is not { } proof)
                    continue;
                var peer = PeerOf(state, local.InstanceId);
                if (state.ContainsPeerPair(local, peer))
                    result.Add(new(scope, peer, proof));
            }
            return new Outcome<IReadOnlyList<DirectPeerPendingControl>>.Success(result);
        }, token);

    /// <summary>Persists delivery only for the exact retained proof and an authenticated endpoint in the saved pair.</summary>
    public Task<Outcome<bool>> ConfirmControlAsync(Guid scope, DirectPeerPublicIdentity local, DirectPeerPublicIdentity peer,
        DirectPeerSignedProof proof, CancellationToken token) => writes.ExecuteAsync<bool>(repository =>
    {
        var state = repository.Find(scope);
        var retained = state?.FindProof(local.InstanceId, proof.Kind);
        if (state is null || !state.ContainsPeerPair(local, peer) || retained is null || proof.SignerId != local.InstanceId ||
            !string.Equals(retained.TermsDigest, proof.TermsDigest, StringComparison.Ordinal) || !retained.Signature.AsSpan().SequenceEqual(proof.Signature.AsSpan()))
            return new Outcome<bool>.Invalid([new("direct-peer-control-receipt-mismatch")]);
        foreach (var id in repository.PendingControlIds(local.InstanceId))
        {
            if (repository.FindControl(local.InstanceId, id) is { } admission && admission.Receipt.Review.ProposalId == scope && admission.Kind == proof.Kind)
                repository.ConfirmControl(local.InstanceId, id);
        }
        return new Outcome<bool>.Success(true);
    }, token);

    private static DirectPeerPublicIdentity PeerOf(DirectPeerAgreementState state, Guid localId) =>
        state.Transcript.Initiator.InstanceId == localId ? state.Transcript.Responder : state.Transcript.Initiator;

    private static Outcome<DirectPeerControlAdmission?> FindControl(IDirectPeerAgreementRepository repository, Guid localId, Guid operationId,
        DirectPeerControlIntent intent)
    {
        if (repository.ReadAdmissionKind(localId, operationId) is not { } kind)
            return new Outcome<DirectPeerControlAdmission?>.Success(null);
        if (!string.Equals(kind, intent.RequestKind, StringComparison.Ordinal))
            return new Outcome<DirectPeerControlAdmission?>.Conflict("direct-peer-operation-reused", null);
        var stored = repository.FindControl(localId, operationId);
        return stored is not null && string.Equals(stored.IntentDigest, DirectPeerAgreementProof.GetControlIntentDigest(intent), StringComparison.Ordinal)
            ? new Outcome<DirectPeerControlAdmission?>.Success(stored)
            : new Outcome<DirectPeerControlAdmission?>.Conflict("direct-peer-operation-reused", stored?.Receipt.Review.Revision);
    }
}
