using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Testing;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Qualifies the direct Sync presentation assertions independently of the generated command owners.</summary>
/// <remarks>2026-11-30: Exercise TEST-PEERSYNC-001 and TEST-DISPATCH-001 before binding the direct ViewModel.</remarks>
public sealed class DirectPeerPresentationMockTests
{
    /// <summary>Qualifies first-start evidence and rejects stale, missing, and substituted projections.</summary>
    /// <remarks>2026-11-30: Exercise TEST-PEERSYNC-001 before changing first-start readback.</remarks>
    [Theory]
    [InlineData("current")]
    [InlineData("missing identity")]
    [InlineData("wrong identity")]
    [InlineData("old revision")]
    [InlineData("busy after result")]
    [InlineData("not listening")]
    public void FirstStartupProjectsLocalIdentity(string scenario)
    {
        var initial = new DirectPeerState(new(false, false, 0, 1, []), [], [], []);
        var identity = new DirectPeerIdentity(Guid.NewGuid(), "local");
        var enabled = initial with { LocalIdentity = identity, Discovery = new(true, true, 1, 2, []) };
        var observed = scenario switch
        {
            "missing identity" => enabled with { LocalIdentity = null },
            "wrong identity" => enabled with { LocalIdentity = identity with { InstanceId = Guid.NewGuid() } },
            "old revision" => enabled with { Discovery = enabled.Discovery with { PreferenceRevision = 0 } },
            "not listening" => enabled with { Discovery = enabled.Discovery with { IsRunning = false } },
            _ => enabled
        };
        void VerifyFirstStart() => DirectPeerDiscoveryPresentationAssertions.Verify(initial, observed, scenario == "busy after result", identity.InstanceId);
        if (scenario == "current")
            VerifyFirstStart();
        else
            Assert.ThrowsAny<XunitException>(VerifyFirstStart);
    }

    [Fact]
    public void DirectSyncCommandsRetainTheExactReview() => DirectPeerPresentationAssertions.Verify(Observe());

    [Theory]
    [InlineData("discovery revision")]
    [InlineData("candidate replaced")]
    [InlineData("approval retargeted")]
    [InlineData("wrong fingerprint accepted")]
    [InlineData("consent advanced")]
    [InlineData("no logical wait")]
    [InlineData("logical wait leaked")]
    [InlineData("receipt overwritten")]
    [InlineData("destination changed")]
    [InlineData("inactive catalog selected")]
    [InlineData("conflict heads changed")]
    [InlineData("audio retargeted")]
    [InlineData("no offline receipt")]
    [InlineData("revocation moved")]
    [InlineData("cached catalog lost")]
    public void RejectsIncorrectPresentation(string defect)
    {
        var correct = Observe();
        var wrong = defect switch
        {
            "discovery revision" => correct with { DiscoveryRevision = 9 },
            "candidate replaced" => correct with { CandidateMatched = false },
            "approval retargeted" => correct with { ReviewedDecisionMatched = false },
            "wrong fingerprint accepted" => correct with { WrongFingerprintRejected = false },
            "consent advanced" => correct with { LocalDecision = DirectPeerProposalStatus.Accepted },
            "no logical wait" => correct with { WaitWhileSubmitting = false },
            "logical wait leaked" => correct with { WaitReleased = false },
            "receipt overwritten" => correct with { OlderReadIgnored = false },
            "destination changed" => correct with { DestinationMatched = false },
            "inactive catalog selected" => correct with { CatalogSelectionFenced = false },
            "conflict heads changed" => correct with { ReviewedHeadsMatched = false },
            "audio retargeted" => correct with { AudioVersionMatched = false },
            "no offline receipt" => correct with { QueuedAudioVisible = false },
            "revocation moved" => correct with { RevocationMatched = false },
            "cached catalog lost" => correct with { RetainedCatalogAfterRevoke = false },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        Assert.ThrowsAny<XunitException>(() => DirectPeerPresentationAssertions.Verify(wrong));
    }

    private static DirectPeerPresentationAssertions.Observation Observe() => new(4, true, true, true, DirectPeerProposalStatus.Pending,
        true, true, true, true, true, true, true, true, true, true);
}

/// <summary>Checks the exact request, projection and wait boundaries observed through the same workflow.</summary>
/// <remarks>2026-11-30: Reuse direct Sync command assertions in the qualified and production-bound runs.</remarks>
internal static class DirectPeerPresentationAssertions
{
    internal sealed record Observation(long DiscoveryRevision, bool CandidateMatched, bool ReviewedDecisionMatched, bool WrongFingerprintRejected,
        DirectPeerProposalStatus? LocalDecision, bool WaitWhileSubmitting, bool WaitReleased, bool OlderReadIgnored, bool DestinationMatched,
        bool CatalogSelectionFenced, bool ReviewedHeadsMatched, bool AudioVersionMatched, bool QueuedAudioVisible, bool RevocationMatched,
        bool RetainedCatalogAfterRevoke);

    internal static void Verify(Observation observed)
    {
        Assert.Equal(4, observed.DiscoveryRevision);
        Assert.True(observed.CandidateMatched);
        Assert.True(observed.ReviewedDecisionMatched);
        Assert.True(observed.WrongFingerprintRejected);
        Assert.Equal(DirectPeerProposalStatus.Pending, observed.LocalDecision);
        Assert.True(observed.WaitWhileSubmitting);
        Assert.True(observed.WaitReleased);
        Assert.True(observed.OlderReadIgnored);
        Assert.True(observed.DestinationMatched);
        Assert.True(observed.CatalogSelectionFenced);
        Assert.True(observed.ReviewedHeadsMatched);
        Assert.True(observed.AudioVersionMatched);
        Assert.True(observed.QueuedAudioVisible);
        Assert.True(observed.RevocationMatched);
        Assert.True(observed.RetainedCatalogAfterRevoke);
    }
}
