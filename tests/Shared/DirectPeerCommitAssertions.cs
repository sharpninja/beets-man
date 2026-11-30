using BeetsMan.Desktop.Application.PeerSync;
using Xunit;

namespace BeetsMan.Testing;

/// <summary>Verifies that catalog commits, ancestry, receipts, and convergence preserve the direct sync contract.</summary>
/// <remarks>2026-11-29: Share TEST-PEERSYNC-001 observations for FR-PEERSYNC-001#ac-committed-records.</remarks>
internal static class DirectPeerCommitAssertions
{
    /// <summary>Captures publication boundaries, rejected replays, and the two peers' resulting heads.</summary>
    internal sealed record Observations(long BeforeLocalCommit, long AfterLocalCommit, Guid RootOperation, Guid ActualRootOperation,
        int BaselineParents, long BeforeReceive, long AfterForcedRollback, bool RollbackLeftReceipt, long AfterReceive, long AfterReplay,
        bool ReplayedReceiptMatches, string ChangedReplay, string Gap, string MissingParent, bool ReceivedEchoed, string LeftConflictId,
        string RightConflictId, int?[] CompetingRatings, int? LeftResolved, int? RightResolved, int RemainingHeads, string RevokedReceive);

    /// <summary>Requires durable at-least-once effects and exact shared lineage without leaking local drafts.</summary>
    internal static void Verify(Observations value)
    {
        Assert.Equal(0, value.BeforeLocalCommit);
        Assert.Equal(1, value.AfterLocalCommit);
        Assert.NotEqual(Guid.Empty, value.RootOperation);
        Assert.Equal(value.RootOperation, value.ActualRootOperation);
        Assert.Equal(1, value.BaselineParents);
        Assert.Equal(0, value.BeforeReceive);
        Assert.Equal(value.BeforeReceive, value.AfterForcedRollback);
        Assert.False(value.RollbackLeftReceipt);
        Assert.Equal(1, value.AfterReceive);
        Assert.Equal(value.AfterReceive, value.AfterReplay);
        Assert.True(value.ReplayedReceiptMatches);
        Assert.Equal("direct-peer-operation-intent-mismatch", value.ChangedReplay);
        Assert.Equal("direct-peer-operation-sequence-gap", value.Gap);
        Assert.Equal("direct-peer-record-missing-parent", value.MissingParent);
        Assert.False(value.ReceivedEchoed);
        Assert.Matches("^[0-9A-F]{64}$", value.LeftConflictId);
        Assert.Equal(value.LeftConflictId, value.RightConflictId);
        Assert.Equal(new int?[] { 3, 4 }, value.CompetingRatings);
        Assert.Equal(5, value.LeftResolved);
        Assert.Equal(value.LeftResolved, value.RightResolved);
        Assert.Equal(1, value.RemainingHeads);
        Assert.Equal("direct-peer-record-authority-unavailable", value.RevokedReceive);
    }
}
