using Xunit;

namespace BeetsMan.Testing;

/// <summary>Checks reviewed catalog membership changes independently of storage and transport.</summary>
/// <remarks>2026-11-30: Bind TEST-PEERSYNC-001 to private staging, tombstones, replay, and audio preservation.</remarks>
internal static class DirectPeerRemovalAssertions
{
    internal sealed record Observation(bool PlanHasOnlyReviewedTracks, bool HiddenWhileStaged, bool PeerKeptOriginal,
        bool RevertRestored, bool OfflineCommitRetained, bool BothPeersRemoved, bool OtherTrackKept, bool PrivateTrackKept,
        bool FilesKept, bool PlaylistOccurrencesKept, bool JobReceiptReplayed, bool JobPublished, string? WrongApprovalCode,
        string? StalePlanCode, string? AudioModeCode, string? ChangedReplayCode, string? RevokedCode);

    internal static void Verify(Observation value)
    {
        Assert.True(value.PlanHasOnlyReviewedTracks);
        Assert.True(value.HiddenWhileStaged);
        Assert.True(value.PeerKeptOriginal);
        Assert.True(value.RevertRestored);
        Assert.True(value.OfflineCommitRetained);
        Assert.True(value.BothPeersRemoved);
        Assert.True(value.OtherTrackKept);
        Assert.True(value.PrivateTrackKept);
        Assert.True(value.FilesKept);
        Assert.True(value.PlaylistOccurrencesKept);
        Assert.True(value.JobReceiptReplayed);
        Assert.True(value.JobPublished);
        Assert.Equal("library-maintenance-preview-mismatch", value.WrongApprovalCode);
        Assert.Equal("stale-library-maintenance", value.StalePlanCode);
        Assert.Equal("direct-peer-audio-removal-unavailable", value.AudioModeCode);
        Assert.Equal("operation-intent-mismatch", value.ChangedReplayCode);
        Assert.Equal("direct-peer-catalog-read-only", value.RevokedCode);
    }
}
