using BeetsMan.Desktop.Application.PeerSync;
using Xunit;

namespace BeetsMan.Testing;

/// <summary>Checks source capture and authenticated initial transfer from both local sync workspaces.</summary>
/// <remarks>2026-11-29: Share TEST-PEERSYNC-001 transfer assertions between mocks and real adapters for FR-PEERSYNC-001#ac-library-baseline.</remarks>
internal static class DirectPeerBaselineTransferAssertions
{
    /// <summary>Records the externally observable start, pinned capture, and peer acknowledgment states.</summary>
    internal sealed record Observations(Guid ReceiverCatalog, Guid SourceCatalog, DirectPeerSyncStage? WaitingForSourceSelection,
        Guid? WaitingSnapshotId, Guid CapturedSnapshot, Guid ReopenedSnapshot, string CapturedTitle, string ReopenedTitle,
        Guid? SourceActiveSnapshot, Guid? TargetActiveSnapshot, Guid? SourceBinding, Guid? TargetBinding, int VerifiedTargetRows,
        long? SourceCursor, long? TargetSourceCursor, bool ReceiverFinalized, bool SourceSawExactReceipt, bool PreservedLargePlaylist,
        bool SourceIncludedPrivateDraft, bool OwnCatalogPreserved);

    /// <summary>Requires the same durable baseline and independently configured local catalogs at both endpoints.</summary>
    internal static void Verify(Observations observation, int expectedRows, string expectedTitle)
    {
        Assert.Equal(DirectPeerSyncStage.Admitted, observation.WaitingForSourceSelection);
        Assert.Null(observation.WaitingSnapshotId);
        Assert.NotEqual(Guid.Empty, observation.CapturedSnapshot);
        Assert.Equal(observation.CapturedSnapshot, observation.ReopenedSnapshot);
        Assert.Equal(expectedTitle, observation.CapturedTitle);
        Assert.Equal(expectedTitle, observation.ReopenedTitle);
        Assert.Equal(observation.CapturedSnapshot, observation.SourceActiveSnapshot);
        Assert.Equal(observation.CapturedSnapshot, observation.TargetActiveSnapshot);
        Assert.NotEqual(observation.SourceCatalog, observation.ReceiverCatalog);
        Assert.Equal(observation.SourceCatalog, observation.SourceBinding);
        Assert.Equal(observation.ReceiverCatalog, observation.TargetBinding);
        Assert.Equal(expectedRows, observation.VerifiedTargetRows);
        Assert.Equal(0, observation.SourceCursor);
        Assert.Equal(observation.SourceCursor, observation.TargetSourceCursor);
        Assert.True(observation.ReceiverFinalized);
        Assert.True(observation.SourceSawExactReceipt);
        Assert.True(observation.PreservedLargePlaylist);
        Assert.False(observation.SourceIncludedPrivateDraft);
        Assert.True(observation.OwnCatalogPreserved);
    }
}
