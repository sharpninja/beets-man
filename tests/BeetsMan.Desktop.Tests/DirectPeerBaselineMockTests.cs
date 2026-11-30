using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Testing;
using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.DirectPeerBaselineAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Supplies expected baseline observations independently of the receiver journal.</summary>
/// <remarks>2026-11-29: Prove positive and negative baseline assertions for TEST-PEERSYNC-001 before implementing the receiver.</remarks>
public sealed class DirectPeerBaselineMockTests
{
    /// <summary>Discriminates a safe snapshot publication for either reviewed destination.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BaselineStagesReopensAndPublishesBothCursors(bool separate) => Verify(Observe(separate), separate);

    /// <summary>Rejects incomplete observations and lost catalog identity at each storage boundary.</summary>
    [Theory]
    [InlineData("early binding")]
    [InlineData("lost offset")]
    [InlineData("invalid page persisted")]
    [InlineData("published before activation")]
    [InlineData("verification lost on restart")]
    [InlineData("checkpoint missing")]
    [InlineData("local origin misaligned")]
    [InlineData("rewritten identity")]
    [InlineData("unrelated catalog overwritten")]
    [InlineData("duplicate job")]
    [InlineData("activation replay lost")]
    public void BaselineRejectsIncorrectState(string defect)
    {
        var good = Observe(separate: true);
        var bad = defect switch
        {
            "early binding" => good with { Partial = good.Activated },
            "lost offset" => good with { Reopened = good.Reopened with { VerifiedRows = 0 } },
            "invalid page persisted" => good with { AfterInvalid = good.Verified },
            "published before activation" => good with { Verified = good.Activated },
            "verification lost on restart" => good with { ReopenedBeforeActivation = good.Partial },
            "checkpoint missing" => good with { Activated = good.Activated with { SourceCheckpoint = null } },
            "local origin misaligned" => good with { Activated = good.Activated with { LocalCheckpoint = 27 } },
            "rewritten identity" => good with { Activated = good.Activated with { VisibleTracks = [TrackOne, Snapshot] } },
            "unrelated catalog overwritten" => good with { Activated = good.Activated with { OtherTracks = [TrackOne, TrackTwo] } },
            "duplicate job" => good with { ReplayedJob = Snapshot },
            "activation replay lost" => good with { Replayed = good.Verified },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        Assert.ThrowsAny<XunitException>(() => Verify(bad, separate: true));
    }

    /// <summary>Validates that the assertions distinguish all unsafe data and replay outcomes.</summary>
    [Fact]
    public void BaselineRejectsMismatchedScopeAndPayload()
    {
        var good = new Rejections("direct-peer-baseline-authority-unavailable", "direct-peer-baseline-destination-unavailable",
            "direct-peer-operation-reused", "direct-peer-baseline-offset-mismatch", "direct-peer-baseline-authority-unavailable",
            "direct-peer-baseline-snapshot-mismatch", "direct-peer-baseline-row-mismatch", "direct-peer-baseline-digest-mismatch",
            "direct-peer-baseline-authority-unavailable");
        Verify(good);
        foreach (var bad in new[] { good with { PendingAuthority = "accepted" }, good with { NonemptyDestination = "accepted" },
            good with { ChangedOperation = "accepted" }, good with { Gap = "accepted" }, good with { WrongKey = "accepted" },
            good with { ChangedManifest = "accepted" }, good with { ChangedRow = "accepted" }, good with { BadFinalDigest = "accepted" },
            good with { RevokedActivation = "accepted" } })
            Assert.ThrowsAny<XunitException>(() => Verify(bad));
    }

    private static Sequence Observe(bool separate)
    {
        var prior = separate ? new[] { TrackOne } : [];
        var staged = new State(null, Snapshot, 1, DirectPeerSyncStage.StagingBaseline, null, null, [], prior);
        var verified = new State(null, Snapshot, 2, DirectPeerSyncStage.VerifiedBaseline, null, null, [], prior);
        var published = new State(separate ? SeparateCatalog : ExistingCatalog, Snapshot, 2, DirectPeerSyncStage.Incremental, 27, 0,
            [TrackOne, TrackTwo], prior);
        var job = Guid.Parse("ad007414-6931-4471-a22a-720e9301e5e4");
        return new(staged, staged, staged, verified, verified, published, published, job, job);
    }
}
