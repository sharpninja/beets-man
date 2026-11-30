using Xunit;

namespace BeetsMan.Testing;

/// <summary>Checks scoped queue order, receipts, and private catalog isolation.</summary>
/// <remarks>2026-11-30: Bind FR-PLAYER-001#ac-queue-autosave and TEST-PEERSYNC-001 to the same selected shared playlist.</remarks>
internal static class DirectPeerSharedQueueAssertions
{
    internal sealed record Observations(Guid[] Original, Guid[] Published, Guid[] Private, Guid[] RemoteWhileStaged,
        bool LoadedShared, bool DirectReceipt, bool StagedReceipt, bool ReviewedReceipt, bool RestoredScope,
        bool RecoveredSave, bool ReplayUnchanged, string? IncorrectScope, string? UnavailablePlayback);

    internal static void Verify(Observations value)
    {
        Assert.Equal(3, value.Original.Distinct().Count());
        Assert.Equal(value.Original.Reverse(), value.Published);
        Assert.Equal(value.Original, value.Private);
        Assert.Equal(value.Original.Reverse(), value.RemoteWhileStaged);
        Assert.True(value.LoadedShared);
        Assert.True(value.DirectReceipt);
        Assert.True(value.StagedReceipt);
        Assert.True(value.ReviewedReceipt);
        Assert.True(value.RestoredScope);
        Assert.True(value.RecoveredSave);
        Assert.True(value.ReplayUnchanged);
        Assert.Equal("queue-catalog-selection-changed", value.IncorrectScope);
        Assert.Equal("shared-media-unavailable", value.UnavailablePlayback);
    }
}
