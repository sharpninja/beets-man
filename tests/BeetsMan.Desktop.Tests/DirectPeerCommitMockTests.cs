using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.DirectPeerCommitAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Proves the direct commit and receipt assertions before the record journal is implemented.</summary>
/// <remarks>2026-11-29: Add mock-first behavior for TEST-PEERSYNC-001 committed record and conflict handling.</remarks>
public sealed class DirectPeerCommitMockTests
{
    [Fact]
    public void CommittedRatingPreservesLineageAndAcknowledgments() => Verify(Observe());

    [Theory]
    [InlineData("leaked stage")]
    [InlineData("duplicate commit")]
    [InlineData("lost root operation")]
    [InlineData("invalid baseline ancestry")]
    [InlineData("advanced on rollback")]
    [InlineData("receipt survived rollback")]
    [InlineData("duplicate replay effect")]
    [InlineData("changed replay accepted")]
    [InlineData("sequence gap accepted")]
    [InlineData("missing ancestry accepted")]
    [InlineData("echoed remote origin")]
    [InlineData("divergent conflict identity")]
    [InlineData("lost competing version")]
    [InlineData("divergent resolution")]
    [InlineData("resolution kept both heads")]
    [InlineData("revoked write accepted")]
    public void RejectsIncorrectRecordObservations(string defect)
    {
        var good = Observe();
        var bad = defect switch
        {
            "leaked stage" => good with { BeforeLocalCommit = 1 },
            "duplicate commit" => good with { AfterLocalCommit = 2 },
            "lost root operation" => good with { ActualRootOperation = Guid.Empty },
            "invalid baseline ancestry" => good with { BaselineParents = 0 },
            "advanced on rollback" => good with { AfterForcedRollback = 1 },
            "receipt survived rollback" => good with { RollbackLeftReceipt = true },
            "duplicate replay effect" => good with { AfterReplay = 2 },
            "changed replay accepted" => good with { ChangedReplay = "accepted" },
            "sequence gap accepted" => good with { Gap = "accepted" },
            "missing ancestry accepted" => good with { MissingParent = "accepted" },
            "echoed remote origin" => good with { ReceivedEchoed = true },
            "divergent conflict identity" => good with { RightConflictId = new string('B', 64) },
            "lost competing version" => good with { CompetingRatings = [3] },
            "divergent resolution" => good with { RightResolved = 4 },
            "resolution kept both heads" => good with { RemainingHeads = 2 },
            "revoked write accepted" => good with { RevokedReceive = "accepted" },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        Assert.ThrowsAny<XunitException>(() => Verify(bad));
    }

    private static Observations Observe()
    {
        Guid operation = new("4f839939-4dde-40cf-ace7-775388ac8f0d");
        var conflict = new string('A', 64);
        return new(0, 1, operation, operation, 1, 0, 0, false, 1, 1, true,
            "direct-peer-operation-intent-mismatch", "direct-peer-operation-sequence-gap", "direct-peer-record-missing-parent", false,
            conflict, conflict, [3, 4], 5, 5, 1, "direct-peer-record-authority-unavailable");
    }
}
