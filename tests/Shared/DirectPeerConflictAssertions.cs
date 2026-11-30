using Xunit;

namespace BeetsMan.Testing;

/// <summary>Checks the catalog, retained conflict and resolution receipts exposed by desktop commands.</summary>
/// <remarks>2026-11-29: Verify TEST-PEERSYNC-001 live reads and conflict CQRS for FR-PEERSYNC-001#ac-committed-records.</remarks>
internal static class DirectPeerConflictAssertions
{
    /// <summary>Contains observations from both catalog projections and the reviewed conflict command.</summary>
    internal sealed record Observations(int? Before, int? LeftInConflict, int? RightInConflict, string LeftConflictId,
        string RightConflictId, int LeftCount, int RightCount, int?[] CompetingRatings, string StaleReview,
        bool SameReceiptAfterRestart, string ChangedReplay, int? LeftFinal, int? RightFinal, int RemainingConflicts, int? PrivateRating,
        bool TombstoneVisible);

    /// <summary>Verifies that live reads keep the last common version until exact reviewed resolution arrives.</summary>
    internal static void Verify(Observations result)
    {
        Assert.Equal(2, result.Before);
        Assert.Equal(2, result.LeftInConflict);
        Assert.Equal(2, result.RightInConflict);
        Assert.Matches("^[0-9A-F]{64}$", result.LeftConflictId);
        Assert.Equal(result.LeftConflictId, result.RightConflictId);
        Assert.Equal(1, result.LeftCount);
        Assert.Equal(1, result.RightCount);
        Assert.Equal(new int?[] { 3, 4 }, result.CompetingRatings);
        Assert.Equal("direct-peer-conflict-changed", result.StaleReview);
        Assert.True(result.SameReceiptAfterRestart);
        Assert.Equal("direct-peer-operation-intent-mismatch", result.ChangedReplay);
        Assert.Equal(5, result.LeftFinal);
        Assert.Equal(5, result.RightFinal);
        Assert.Equal(0, result.RemainingConflicts);
        Assert.Equal(1, result.PrivateRating);
        Assert.False(result.TombstoneVisible);
    }
}
