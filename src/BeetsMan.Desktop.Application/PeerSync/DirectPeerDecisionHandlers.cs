using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;

namespace BeetsMan.Desktop.Application.PeerSync;

/// <summary>Signs local consent independently of delivery and remembers the original request outcome.</summary>
/// <remarks>2026-11-29: Implement approval, refusal and offline revocation for FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
public sealed partial class DirectPeerWorkspaceHandlers : ICommandHandler<DecideDirectPeerProposal, DirectPeerProposalDecision>,
    ICommandHandler<RevokeDirectPeerAgreement, DirectPeerRevocationReceipt>
{
    /// <inheritdoc />
    public async Task<Outcome<DirectPeerProposalDecision>> HandleAsync(DecideDirectPeerProposal command, CommandContext context, CancellationToken token)
    {
        if (command.ReviewedTermsDigest is not { Length: 64 } || command.ConfirmedFingerprint is { Length: > 64 })
            return new Outcome<DirectPeerProposalDecision>.Invalid([new("direct-peer-invalid-proposal-review")]);
        var intent = new DirectPeerControlIntent(command.ProposalId, command.ExpectedRevision,
            command.Approve ? DirectPeerProofKind.Approve : DirectPeerProofKind.Refuse, command.ReviewedTermsDigest, command.ConfirmedFingerprint);
        var saved = await SaveControlAsync(intent, context, token).ConfigureAwait(false);
        return saved is Outcome<DirectPeerControlAdmission>.Success accepted ? new Outcome<DirectPeerProposalDecision>.Success(accepted.Value.Receipt)
            : LibraryBatchHandlers.CopyFailure<DirectPeerControlAdmission, DirectPeerProposalDecision>(saved);
    }

    /// <inheritdoc />
    public async Task<Outcome<DirectPeerRevocationReceipt>> HandleAsync(RevokeDirectPeerAgreement command, CommandContext context, CancellationToken token)
    {
        var saved = await SaveControlAsync(new(command.AgreementId, command.ExpectedRevision, DirectPeerProofKind.Revoke), context, token).ConfigureAwait(false);
        return saved is Outcome<DirectPeerControlAdmission>.Success accepted
            ? new Outcome<DirectPeerRevocationReceipt>.Success(new(command.AgreementId, accepted.Value.Receipt.Review.Revision, !accepted.Value.Delivered))
            : LibraryBatchHandlers.CopyFailure<DirectPeerControlAdmission, DirectPeerRevocationReceipt>(saved);
    }

    private async Task<Outcome<DirectPeerControlAdmission>> SaveControlAsync(DirectPeerControlIntent intent, CommandContext context, CancellationToken token)
    {
        if (intent.ScopeId == Guid.Empty || intent.ExpectedRevision <= 0 || context.OperationId == Guid.Empty || context.Request.CorrelationId == Guid.Empty)
            return new Outcome<DirectPeerControlAdmission>.Invalid([new("direct-peer-invalid-control-intent")]);
        await lane.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (disposed)
                return WorkspaceClosed<DirectPeerControlAdmission>();
            var remembered = await identities.ReadRememberedAsync(token).ConfigureAwait(false);
            if (remembered is not Outcome<DirectPeerIdentityRecord?>.Success stored)
                return LibraryBatchHandlers.CopyFailure<DirectPeerIdentityRecord?, DirectPeerControlAdmission>(remembered);
            if (stored.Value is null)
                return new Outcome<DirectPeerControlAdmission>.Invalid([new("direct-peer-proposal-unavailable")]);
            var operation = context.OperationId;
            var replay = await agreements.ReadControlAsync(stored.Value.Identity.InstanceId, operation, intent, token).ConfigureAwait(false);
            if (replay is not Outcome<DirectPeerControlAdmission?>.Success original)
                return LibraryBatchHandlers.CopyFailure<DirectPeerControlAdmission?, DirectPeerControlAdmission>(replay);
            if (original.Value is not null)
                return new Outcome<DirectPeerControlAdmission>.Success(original.Value);

            var opened = await identities.OpenAsync(token).ConfigureAwait(false);
            if (opened is not Outcome<DirectPeerIdentityLease>.Success ready)
                return LibraryBatchHandlers.CopyFailure<DirectPeerIdentityLease, DirectPeerControlAdmission>(opened);
            using var lease = ready.Value;
            return await agreements.RecordControlAsync(operation, intent, lease, token).ConfigureAwait(false);
        }
        finally { lane.Release(); }
    }
}
