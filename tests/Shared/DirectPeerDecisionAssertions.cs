using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using Xunit;

namespace BeetsMan.Testing;

/// <summary>Defines the reviewed decision, durable replay, and offline revocation observations.</summary>
/// <remarks>2026-11-29: Share TEST-PEERSYNC-001 decision assertions across mocks and the normal desktop lifecycle.</remarks>
internal static class DirectPeerDecisionAssertions
{
    internal sealed record Observations(Guid Id, Outcome<DirectPeerProposalDecision> WrongFingerprint, Outcome<DirectPeerProposalDecision> Stale,
        DirectPeerProposalDecision First, DirectPeerProposalDecision Replayed, Outcome<DirectPeerProposalDecision> Changed,
        DirectPeerProposalDecision Second, DirectPeerAgreementProjection LocalActive, DirectPeerAgreementProjection RemoteActive,
        DirectPeerRevocationReceipt OfflineRevoke, DirectPeerAgreementProjection LocalRevoked, DirectPeerAgreementProjection RemoteRevoked,
        DirectPeerRevocationReceipt ObservedRevoke, DirectPeerProposalReview Refused, Outcome<DirectPeerProposalDecision> ApproveRefusal);

    internal static void Verify(Observations result)
    {
        Assert.Contains(Assert.IsType<Outcome<DirectPeerProposalDecision>.Invalid>(result.WrongFingerprint).Issues,
            issue => string.Equals(issue.Code, "direct-peer-fingerprint-mismatch", StringComparison.Ordinal));
        Assert.Equal("direct-peer-proposal-changed", Assert.IsType<Outcome<DirectPeerProposalDecision>.Conflict>(result.Stale).Code);
        Assert.Equal(DirectPeerProposalStatus.Pending, result.First.Review.Status);
        Assert.Null(result.First.AgreementId);
        Assert.True(result.First.Review.LocallyApproved);
        Assert.False(result.First.Review.RemotelyApproved);
        Assert.Equal(result.First, result.Replayed);
        Assert.Equal("direct-peer-operation-reused", Assert.IsType<Outcome<DirectPeerProposalDecision>.Conflict>(result.Changed).Code);
        Assert.Equal(result.Id, result.Second.AgreementId);
        Assert.Equal(DirectPeerProposalStatus.Accepted, result.Second.Review.Status);
        Assert.Equal(3, result.Second.Review.Revision);
        Assert.Equal(result.Id, result.LocalActive.AgreementId);
        Assert.Equal(result.Id, result.RemoteActive.AgreementId);
        Assert.Equal(result.LocalActive.Terms, result.RemoteActive.Terms);
        Assert.False(result.LocalActive.IsRevoked);
        Assert.False(result.RemoteActive.IsRevoked);
        Assert.Equal(3, result.LocalActive.Revision);
        Assert.Equal(3, result.RemoteActive.Revision);
        Assert.Equal(result.Id, result.OfflineRevoke.AgreementId);
        Assert.True(result.OfflineRevoke.AwaitingPeerObservation);
        Assert.Equal(4, result.OfflineRevoke.Revision);
        Assert.True(result.LocalRevoked.IsRevoked);
        Assert.True(result.RemoteRevoked.IsRevoked);
        Assert.Equal(result.OfflineRevoke.Revision, result.LocalRevoked.Revision);
        Assert.Equal(result.OfflineRevoke.Revision, result.RemoteRevoked.Revision);
        Assert.Equal(result.OfflineRevoke with { AwaitingPeerObservation = false }, result.ObservedRevoke);
        Assert.Equal(DirectPeerProposalStatus.Refused, result.Refused.Status);
        Assert.Contains(Assert.IsType<Outcome<DirectPeerProposalDecision>.Invalid>(result.ApproveRefusal).Issues,
            issue => string.Equals(issue.Code, "direct-peer-proposal-refused", StringComparison.Ordinal));
    }
}
