using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.DirectPeerRemovalAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Qualifies the observable shared removal contract before production binding.</summary>
/// <remarks>2026-11-30: Run positive and rejected observations for TEST-PEERSYNC-001.</remarks>
public sealed class DirectPeerRemovalMockTests
{
    [Fact]
    public void CatalogRemovalFollowsTheReviewedSelection() => Verify(Observe());

    [Theory]
    [InlineData("broadened preview")]
    [InlineData("not hidden")]
    [InlineData("staged removal leaked")]
    [InlineData("revert lost")]
    [InlineData("offline commit lost")]
    [InlineData("delivered tombstone lost")]
    [InlineData("other track removed")]
    [InlineData("private track removed")]
    [InlineData("files removed")]
    [InlineData("playlist lost occurrences")]
    [InlineData("receipt changed")]
    [InlineData("job missing")]
    [InlineData("forged plan accepted")]
    [InlineData("stale plan accepted")]
    [InlineData("audio deletion accepted")]
    [InlineData("changed operation accepted")]
    [InlineData("revoked write accepted")]
    public void RejectsIncorrectRemovalOutcome(string defect)
    {
        var correct = Observe();
        var wrong = defect switch
        {
            "broadened preview" => correct with { PlanHasOnlyReviewedTracks = false },
            "not hidden" => correct with { HiddenWhileStaged = false },
            "staged removal leaked" => correct with { PeerKeptOriginal = false },
            "revert lost" => correct with { RevertRestored = false },
            "offline commit lost" => correct with { OfflineCommitRetained = false },
            "delivered tombstone lost" => correct with { BothPeersRemoved = false },
            "other track removed" => correct with { OtherTrackKept = false },
            "private track removed" => correct with { PrivateTrackKept = false },
            "files removed" => correct with { FilesKept = false },
            "playlist lost occurrences" => correct with { PlaylistOccurrencesKept = false },
            "receipt changed" => correct with { JobReceiptReplayed = false },
            "job missing" => correct with { JobPublished = false },
            "forged plan accepted" => correct with { WrongApprovalCode = null },
            "stale plan accepted" => correct with { StalePlanCode = null },
            "audio deletion accepted" => correct with { AudioModeCode = null },
            "changed operation accepted" => correct with { ChangedReplayCode = null },
            "revoked write accepted" => correct with { RevokedCode = null },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        Assert.ThrowsAny<XunitException>(() => Verify(wrong));
    }

    private static Observation Observe() => new(true, true, true, true, true, true, true, true, true, true, true, true,
        "library-maintenance-preview-mismatch", "stale-library-maintenance", "direct-peer-audio-removal-unavailable",
        "operation-intent-mismatch", "direct-peer-catalog-read-only");
}
