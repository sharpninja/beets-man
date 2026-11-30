using Xunit;

namespace BeetsMan.Testing;

/// <summary>Checks normal rating commands against a selected shared catalog and its private batch.</summary>
/// <remarks>2026-11-30: Bind TEST-PEERSYNC-001 to reverse authoring, isolated catalog selection and committed-only batches.</remarks>
internal static class DirectPeerSharedRatingAssertions
{
    internal sealed record Observations(int? InitialShared, int? InitialPrivate, int? RemoteAfterEdit, int? LocalDuringBatch,
        int? RemoteDuringBatch, int? LocalAfterRevert, int? RemoteAfterApproval, int? FinalPrivate, long InitialRevision,
        long CommittedRevision, bool SameReceipt, bool SameIdBatchIsolated, string? StaleCode, string? WrongBindingCode, string? ChangedReplayCode, string? RevokedEditCode);

    internal static void Verify(Observations actual)
    {
        Assert.Equal(1, actual.InitialShared);
        Assert.Equal(5, actual.InitialPrivate);
        Assert.Equal(3, actual.RemoteAfterEdit);
        Assert.Equal(4, actual.LocalDuringBatch);
        Assert.Equal(3, actual.RemoteDuringBatch);
        Assert.Equal(3, actual.LocalAfterRevert);
        Assert.Equal(2, actual.RemoteAfterApproval);
        Assert.Equal(5, actual.FinalPrivate);
        Assert.True(actual.InitialRevision > 0);
        Assert.True(actual.CommittedRevision > actual.InitialRevision);
        Assert.True(actual.SameReceipt);
        Assert.True(actual.SameIdBatchIsolated);
        Assert.Equal("stale-track-rating", actual.StaleCode);
        Assert.Equal("direct-peer-catalog-unavailable", actual.WrongBindingCode);
        Assert.Equal("operation-intent-mismatch", actual.ChangedReplayCode);
        Assert.Equal("direct-peer-catalog-read-only", actual.RevokedEditCode);
    }
}
