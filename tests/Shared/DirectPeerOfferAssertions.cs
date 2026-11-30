using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using Xunit;

namespace BeetsMan.Testing;

/// <summary>Defines the exact paired review and outgoing operation replay assertions.</summary>
/// <remarks>2026-11-29: Use these TEST-PEERSYNC-001 assertions for mocked and bound proposal creation.</remarks>
internal static class DirectPeerOfferAssertions
{
    internal sealed record Observations(Guid OperationId, DirectPeerTerms Terms, DirectPeerProposalReview Receipt,
        DirectPeerProposalReview Remote, DirectPeerProposalReview Replayed, Outcome<DirectPeerProposalReview> Changed,
        Outcome<DirectPeerProposalReview> Stale, int LocalOffers, int RemoteOffers, int Agreements);

    internal static void Verify(Observations observed)
    {
        Assert.Equal(observed.OperationId, observed.Receipt.ProposalId);
        Assert.Equal(observed.Terms, observed.Receipt.Terms);
        Assert.Equal(1, observed.Receipt.Revision);
        Assert.Equal(64, observed.Receipt.Fingerprint.Length);
        Assert.Equal(observed.Receipt.TermsDigest, observed.Receipt.Fingerprint);
        Assert.Equal(DirectPeerProposalStatus.Pending, observed.Receipt.Status);
        Assert.False(observed.Receipt.LocallyApproved);
        Assert.False(observed.Receipt.RemotelyApproved);
        Assert.NotEqual(observed.Receipt.Initiator.InstanceId, observed.Receipt.Responder.InstanceId);
        Assert.Equal(observed.Receipt, observed.Remote);
        Assert.Equal(observed.Receipt, observed.Replayed);
        Assert.Equal("direct-peer-operation-reused", Assert.IsType<Outcome<DirectPeerProposalReview>.Conflict>(observed.Changed).Code);
        Assert.Equal("direct-peer-candidate-changed", Assert.IsType<Outcome<DirectPeerProposalReview>.Conflict>(observed.Stale).Code);
        Assert.Equal(1, observed.LocalOffers);
        Assert.Equal(1, observed.RemoteOffers);
        Assert.Equal(0, observed.Agreements);
    }
}
