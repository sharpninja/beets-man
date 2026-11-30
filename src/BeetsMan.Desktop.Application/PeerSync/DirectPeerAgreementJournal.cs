using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Persistence;

namespace BeetsMan.Desktop.Application.PeerSync;

/// <summary>Reads and writes signed proposals and their active or revoked agreement on the desktop write lane.</summary>
/// <remarks>2026-11-29: Define the repository boundary for TR-PEERSYNC-ARCH-001#ac-scoped-effects.</remarks>
public interface IDirectPeerAgreementRepository
{
    /// <summary>Finds an exact proposal or agreement, verifying the stored authority before returning it.</summary>
    DirectPeerAgreementState? Find(Guid proposalId);

    /// <summary>Lists verified saved proposals and agreements for the direct workspace.</summary>
    IReadOnlyList<DirectPeerAgreementState> List();

    /// <summary>Identifies a saved operation across all direct peer command kinds.</summary>
    string? ReadAdmissionKind(Guid localInstanceId, Guid operationId);

    /// <summary>Finds an outgoing command's exact reviewed intent and delivery state.</summary>
    DirectPeerOfferAdmission? FindOffer(Guid localInstanceId, Guid operationId);

    /// <summary>Inserts the original offer receipt in the same transaction as its proposal.</summary>
    void AddOffer(DirectPeerOfferAdmission offer);

    /// <summary>Records a received acknowledgment without resetting the reviewed proposal revision.</summary>
    void ConfirmOffer(Guid localInstanceId, Guid operationId);

    /// <summary>Reads the original decision or revocation receipt and its delivery state.</summary>
    DirectPeerControlAdmission? FindControl(Guid localInstanceId, Guid operationId);

    /// <summary>Saves a command receipt on the same write lane as its signed proof.</summary>
    void AddControl(DirectPeerControlAdmission admission);

    /// <summary>Returns the local operation IDs awaiting authenticated peer delivery.</summary>
    IReadOnlyList<Guid> PendingControlIds(Guid localInstanceId);

    /// <summary>Confirms peer observation for all matching local operations.</summary>
    void ConfirmControl(Guid localInstanceId, Guid operationId);

    /// <summary>Stores the next verified proposal revision and its agreement without overwriting a stale or revoked state.</summary>
    bool TrySave(DirectPeerAgreementState state);
}

/// <summary>Commits direct agreement changes before exposing or exchanging the corresponding proof.</summary>
/// <remarks>2026-11-29: Bind the signed agreement state to the local transaction for FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
public sealed partial class DirectPeerAgreementJournal(IWriteUnitOfWork<IDirectPeerAgreementRepository> writes, TimeProvider clock)
{
    /// <summary>Admits the transcript once and preserves the first reviewed terms under its proposal ID.</summary>
    public Task<Outcome<DirectPeerAgreementState>> OpenAsync(DirectPeerProposalTranscript transcript, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity authenticatedPeer, CancellationToken token) =>
        writes.ExecuteAsync<DirectPeerAgreementState>(repository =>
        {
            var opened = DirectPeerAgreementState.Open(transcript, local, authenticatedPeer, clock.GetUtcNow());
            if (opened is not Outcome<DirectPeerAgreementState>.Success accepted)
                return opened;
            var previous = repository.Find(transcript.ProposalId);
            if (previous is not null)
                return string.Equals(previous.TermsDigest, accepted.Value.TermsDigest, StringComparison.Ordinal)
                    ? new Outcome<DirectPeerAgreementState>.Success(previous)
                    : new Outcome<DirectPeerAgreementState>.Conflict("direct-peer-proposal-id-reused", previous.Revision);
            return repository.TrySave(accepted.Value) ? opened : ConcurrencyConflict(null);
        }, token);

    /// <summary>Reads the current, verified agreement from the desktop store.</summary>
    public Task<Outcome<DirectPeerAgreementState?>> ReadAsync(Guid proposalId, CancellationToken token) =>
        writes.ExecuteAsync<DirectPeerAgreementState?>(repository => new Outcome<DirectPeerAgreementState?>.Success(repository.Find(proposalId)), token);

    /// <summary>Reads all saved consent or the single entry referenced by a scope selection.</summary>
    public Task<Outcome<IReadOnlyList<DirectPeerAgreementState>>> ListAsync(Guid? scope, CancellationToken token) =>
        writes.ExecuteAsync<IReadOnlyList<DirectPeerAgreementState>>(repository => new Outcome<IReadOnlyList<DirectPeerAgreementState>>.Success(
            scope is { } id ? repository.Find(id) is { } found ? [found] : [] : repository.List()), token);

    /// <summary>Records a proof and its resulting agreement together, while preserving the first terminal state.</summary>
    public Task<Outcome<DirectPeerAgreementState>> RecordAsync(Guid proposalId, DirectPeerPublicIdentity authenticatedSigner,
        DirectPeerSignedProof proof, long? expectedRevision, CancellationToken token) =>
        RecordCoreAsync(proposalId, authenticatedSigner, null, proof, expectedRevision, token);

    /// <summary>Records a control proof after checking that both current channel endpoints belong to the proposal.</summary>
    /// <remarks>2026-11-29: Keep a mismatched TLS connection from creating or disclosing agreement effects for FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
    public Task<Outcome<DirectPeerAgreementState>> RecordOverChannelAsync(Guid proposalId, DirectPeerPublicIdentity authenticatedSigner,
        DirectPeerPublicIdentity otherEndpoint, DirectPeerSignedProof proof, long? expectedRevision, CancellationToken token) =>
        RecordCoreAsync(proposalId, authenticatedSigner, otherEndpoint, proof, expectedRevision, token);

    private Task<Outcome<DirectPeerAgreementState>> RecordCoreAsync(Guid proposalId, DirectPeerPublicIdentity authenticatedSigner,
        DirectPeerPublicIdentity? otherEndpoint, DirectPeerSignedProof proof, long? expectedRevision, CancellationToken token) =>
        writes.ExecuteAsync<DirectPeerAgreementState>(repository =>
        {
            var previous = repository.Find(proposalId);
            if (previous is null)
                return new Outcome<DirectPeerAgreementState>.Invalid([new("direct-peer-proposal-unavailable", "ProposalId")]);
            if (otherEndpoint is not null && !previous.ContainsPeerPair(authenticatedSigner, otherEndpoint))
                return new Outcome<DirectPeerAgreementState>.Invalid([new("direct-peer-identity-mismatch")]);
            var applied = previous.Apply(authenticatedSigner, proof, clock.GetUtcNow());
            if (applied is not Outcome<DirectPeerAgreementState>.Success accepted || ReferenceEquals(accepted.Value, previous))
                return applied;
            if (expectedRevision is { } revision && previous.Revision != revision)
                return ConcurrencyConflict(previous.Revision);
            return repository.TrySave(accepted.Value) ? applied : ConcurrencyConflict(previous.Revision);
        }, token);

    private static Outcome<DirectPeerAgreementState> ConcurrencyConflict(long? revision) =>
        new Outcome<DirectPeerAgreementState>.Conflict("direct-peer-proposal-changed", revision);
}
