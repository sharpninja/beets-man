using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Testing;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Qualifies the agreement-screen assertions against independent candidate, consent, and visibility observations.</summary>
/// <remarks>2026-11-30: Qualify the screen for TEST-PEERSYNC-001 before binding production controls.</remarks>
public sealed class DirectPeerScreenMockTests
{
    [Theory]
    [InlineData("correct")]
    [InlineData("host required")]
    [InlineData("opt-in ignored")]
    [InlineData("duplicate labels")]
    [InlineData("wrong local identity")]
    [InlineData("wrong peer identity")]
    [InlineData("fingerprint truncated")]
    [InlineData("approval before comparison")]
    [InlineData("approval with incorrect code")]
    [InlineData("newer proposal submitted")]
    [InlineData("wait missing")]
    [InlineData("wait stuck")]
    [InlineData("one-sided activation")]
    [InlineData("early baseline start")]
    public void StandaloneConsentRequiresAnExactReviewedProposal(string scenario)
    {
        var local = new DirectPeerIdentity(Guid.NewGuid(), new string('A', 64));
        var remote = new DirectPeerIdentity(Guid.NewGuid(), new string('B', 64));
        var fingerprint = new string('C', 64);
        var terms = new DirectPeerTerms(Guid.NewGuid(), local.InstanceId, DirectPeerRecordKinds.Catalog,
            DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator, DirectPeerDirections.None);
        var review = new DirectPeerProposalReview(Guid.NewGuid(), 2, local, remote, terms, new string('D', 64), fingerprint,
            DateTimeOffset.UnixEpoch.AddDays(100_000), DirectPeerProposalStatus.Pending, false, false);
        var decision = new DecideDirectPeerProposal(review.ProposalId, review.Revision, review.TermsDigest, true, fingerprint);
        var expected = new DirectPeerScreenAssertions.Observation(true, true, "Music desktop · 37d8144c", "Music desktop · 9bb8e277",
            local.PublicKeyDigest, remote.PublicKeyDigest, fingerprint, false, false, decision, true, false, true, false);
        var observed = scenario switch
        {
            "host required" => expected with { StandaloneSyncEnabled = false },
            "opt-in ignored" => expected with { DiscoveryEnabled = false },
            "duplicate labels" => expected with { SecondCandidate = expected.FirstCandidate },
            "wrong local identity" => expected with { OwnIdentity = remote.PublicKeyDigest },
            "wrong peer identity" => expected with { PeerIdentity = local.PublicKeyDigest },
            "fingerprint truncated" => expected with { DisplayedFingerprint = fingerprint[..8] },
            "approval before comparison" => expected with { ApproveBeforeComparison = true },
            "approval with incorrect code" => expected with { ApproveWithWrongCode = true },
            "newer proposal submitted" => expected with { Request = decision with { ExpectedRevision = 3 } },
            "wait missing" => expected with { WaitDuringDecision = false },
            "wait stuck" => expected with { WaitAfterDecision = true },
            "one-sided activation" => expected with { PendingAfterOneDecision = false },
            "early baseline start" => expected with { StartBeforeMutualApproval = true },
            _ => expected
        };
        void VerifyReview() => DirectPeerScreenAssertions.Verify(review, observed);
        if (string.Equals(scenario, "correct", StringComparison.Ordinal))
            VerifyReview();
        else
            Assert.ThrowsAny<XunitException>(VerifyReview);
    }
}
