using BeetsMan.Desktop.Application.PeerSync;
using Xunit;

namespace BeetsMan.Testing;

/// <summary>Verifies the visible and submitted agreement review through the same observations used by the mock and screen tests.</summary>
/// <remarks>2026-11-30: Cover FR-PEERSYNC-001#ac-discovery, ac-mutual-agreement, and ac-library-baseline and FR-DISPATCH-001#ac-wait-pointer.</remarks>
internal static class DirectPeerScreenAssertions
{
    internal sealed record Observation(bool StandaloneSyncEnabled, bool DiscoveryEnabled, string FirstCandidate, string SecondCandidate,
        string? OwnIdentity, string? PeerIdentity, string? DisplayedFingerprint, bool ApproveBeforeComparison, bool ApproveWithWrongCode,
        DecideDirectPeerProposal? Request, bool WaitDuringDecision, bool WaitAfterDecision, bool PendingAfterOneDecision, bool StartBeforeMutualApproval);

    internal static void Verify(DirectPeerProposalReview reviewed, Observation actual)
    {
        Assert.True(actual.StandaloneSyncEnabled);
        Assert.True(actual.DiscoveryEnabled);
        Assert.NotEmpty(actual.FirstCandidate);
        Assert.NotEmpty(actual.SecondCandidate);
        Assert.NotEqual(actual.FirstCandidate, actual.SecondCandidate);
        Assert.Equal(reviewed.Initiator.PublicKeyDigest, actual.OwnIdentity);
        Assert.Equal(reviewed.Responder.PublicKeyDigest, actual.PeerIdentity);
        Assert.Equal(reviewed.Fingerprint, actual.DisplayedFingerprint);
        Assert.False(actual.ApproveBeforeComparison);
        Assert.False(actual.ApproveWithWrongCode);
        Assert.Equal(new DecideDirectPeerProposal(reviewed.ProposalId, reviewed.Revision, reviewed.TermsDigest, true, reviewed.Fingerprint), actual.Request);
        Assert.True(actual.WaitDuringDecision);
        Assert.False(actual.WaitAfterDecision);
        Assert.True(actual.PendingAfterOneDecision);
        Assert.False(actual.StartBeforeMutualApproval);
    }
}
