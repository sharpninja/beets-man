using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.DirectPeerConflictAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Proves the live catalog and exact review assertions before the conflict commands are implemented.</summary>
/// <remarks>2026-11-29: Exercise mock and negative controls for TEST-PEERSYNC-001.</remarks>
public sealed class DirectPeerConflictMockTests
{
    [Fact]
    public void ReviewedConflictConvergesIntoLiveCatalog() => Verify(Observe());

    [Theory]
    [InlineData("ignored previous shared edit")]
    [InlineData("picked an unresolved left head")]
    [InlineData("picked an unresolved right head")]
    [InlineData("diverged conflict identifiers")]
    [InlineData("summary did not count retained conflicts")]
    [InlineData("missed competing value")]
    [InlineData("accepted stale review")]
    [InlineData("lost exact receipt")]
    [InlineData("accepted changed replay")]
    [InlineData("did not publish resolution")]
    [InlineData("kept resolved conflict open")]
    [InlineData("changed the private catalog")]
    [InlineData("left deleted record visible")]
    public void IncorrectConflictObservationFails(string defect)
    {
        var good = Observe();
        var bad = defect switch
        {
            "ignored previous shared edit" => good with { Before = 1 },
            "picked an unresolved left head" => good with { LeftInConflict = 3 },
            "picked an unresolved right head" => good with { RightInConflict = 4 },
            "diverged conflict identifiers" => good with { RightConflictId = new string('A', 64) },
            "summary did not count retained conflicts" => good with { LeftCount = 0 },
            "missed competing value" => good with { CompetingRatings = [3] },
            "accepted stale review" => good with { StaleReview = "accepted" },
            "lost exact receipt" => good with { SameReceiptAfterRestart = false },
            "accepted changed replay" => good with { ChangedReplay = "accepted" },
            "did not publish resolution" => good with { RightFinal = 2 },
            "kept resolved conflict open" => good with { RemainingConflicts = 1 },
            "changed the private catalog" => good with { PrivateRating = 5 },
            "left deleted record visible" => good with { TombstoneVisible = true },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        Assert.ThrowsAny<XunitException>(() => Verify(bad));
    }

    private static Observations Observe() => new(2, 2, 2, new string('F', 64), new string('F', 64), 1, 1, [3, 4],
        "direct-peer-conflict-changed", true, "direct-peer-operation-intent-mismatch", 5, 5, 0, 1, false);
}
