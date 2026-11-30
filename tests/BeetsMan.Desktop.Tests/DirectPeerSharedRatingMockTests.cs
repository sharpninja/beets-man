using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.DirectPeerSharedRatingAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Checks the shared-catalog rating observations with independent accepted and rejected results.</summary>
/// <remarks>2026-11-30: Provide the mock gate for TEST-PEERSYNC-001 receiver authoring assertions.</remarks>
public sealed class DirectPeerSharedRatingMockTests
{
    [Fact]
    public void SharedRatingKeepsPrivateCatalogAndBatchIsolated() => Verify(Observe());

    [Theory]
    [InlineData("private row selected")]
    [InlineData("private row changed")]
    [InlineData("reverse delivery lost")]
    [InlineData("batch overlay missing")]
    [InlineData("batch leaked")]
    [InlineData("revert lost")]
    [InlineData("approved batch lost")]
    [InlineData("base revision missing")]
    [InlineData("revision did not move")]
    [InlineData("receipt changed")]
    [InlineData("batch identity collision")]
    [InlineData("stale edit accepted")]
    [InlineData("wrong selection fell back")]
    [InlineData("changed replay accepted")]
    [InlineData("revocation bypassed")]
    public void RejectsIncorrectSharedRatingBehavior(string defect)
    {
        var correct = Observe();
        var wrong = defect switch
        {
            "private row selected" => correct with { InitialShared = 5 },
            "private row changed" => correct with { FinalPrivate = 2 },
            "reverse delivery lost" => correct with { RemoteAfterEdit = 1 },
            "batch overlay missing" => correct with { LocalDuringBatch = 3 },
            "batch leaked" => correct with { RemoteDuringBatch = 4 },
            "revert lost" => correct with { LocalAfterRevert = 4 },
            "approved batch lost" => correct with { RemoteAfterApproval = 3 },
            "base revision missing" => correct with { InitialRevision = 0 },
            "revision did not move" => correct with { CommittedRevision = correct.InitialRevision },
            "receipt changed" => correct with { SameReceipt = false },
            "batch identity collision" => correct with { SameIdBatchIsolated = false },
            "stale edit accepted" => correct with { StaleCode = null },
            "wrong selection fell back" => correct with { WrongBindingCode = null },
            "changed replay accepted" => correct with { ChangedReplayCode = null },
            "revocation bypassed" => correct with { RevokedEditCode = null },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        Assert.ThrowsAny<XunitException>(() => Verify(wrong));
    }

    private static Observations Observe() => new(1, 5, 3, 4, 3, 3, 2, 5, 1, 2, true, true, "stale-track-rating",
        "direct-peer-catalog-unavailable", "operation-intent-mismatch", "direct-peer-catalog-read-only");
}
