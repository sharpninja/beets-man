using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.DirectMixedBatchDispositionAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Challenges the Task 2 stock owner oracle before connecting it to native catalog and journal reads.</summary>
/// <remarks>2026-12-12: FR-LIBRARYREPLICA-001#ac-durable-reconciliation and TEST-LIBRARYREPLICA-001#ac-mock-then-bind cover terminal hold and retry recovery.</remarks>
public sealed class DirectMixedBatchStockEvidenceMockTests
{
    private static readonly StockOwner Original = new("First original", "Second original", new string('F', 64));
    private static readonly StockSeal Approved = new(
        Guid.Parse("10000000-0000-0000-0000-000000000001"), Guid.Parse("20000000-0000-0000-0000-000000000002"), 6,
        Guid.Parse("30000000-0000-0000-0000-000000000003"), new string('A', 64), 3, Guid.Parse("40000000-0000-0000-0000-000000000004"),
        Guid.Parse("50000000-0000-0000-0000-000000000005"), Guid.Parse("60000000-0000-0000-0000-000000000006"),
        new string('B', 64), new string('C', 64), "Mixed test playlist");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AcceptsExactReopenedStockOwnerEvidence(bool temporary) =>
        VerifyStock(Observe(temporary), Original, Approved, temporary);

    [Theory]
    [InlineData("first-effect-lost-on-reopen", false)]
    [InlineData("first-effect-rewritten-on-retry", true)]
    [InlineData("missing-native-operation-proof", false)]
    [InlineData("unattributed-competing-edit", false)]
    [InlineData("unintended-media-change", true)]
    [InlineData("overwrite-competing-owner", false)]
    [InlineData("wrong-catalog-approval", false)]
    [InlineData("replaced-approved-child", false)]
    [InlineData("changed-approved-digest", true)]
    [InlineData("early-delivery", false)]
    [InlineData("changed-held-outbox", false)]
    [InlineData("lost-retryable-effect", true)]
    public void RejectsBrokenPhysicalOwnerEvidence(string defect, bool temporary)
    {
        var valid = Observe(temporary);
        var broken = defect switch
        {
            "first-effect-lost-on-reopen" => valid with { BeforeReplay = valid.BeforeReplay with { FirstTitle = "First original" } },
            "first-effect-rewritten-on-retry" => valid with { AfterReplay = valid.AfterReplay with { FirstTitle = "Different first title" } },
            "missing-native-operation-proof" => valid with { FirstProofAfterReplay = false },
            "unattributed-competing-edit" => valid with { CompetingProof = false },
            "unintended-media-change" => valid with { BeforeReplay = valid.BeforeReplay with { UnchangedFilesDigest = new string('E', 64) } },
            "overwrite-competing-owner" => valid with { AfterReplay = valid.AfterReplay with { SecondTitle = "Second approved" } },
            "wrong-catalog-approval" => valid with { ReopenedSeal = Approved with { Catalog = Guid.Empty } },
            "replaced-approved-child" => valid with { AfterSeal = Approved with { SecondChild = Guid.Empty } },
            "changed-approved-digest" => valid with { AfterSeal = Approved with { SecondApprovalDigest = new string('D', 64) } },
            "early-delivery" => valid with { PrematureDelivery = true },
            "changed-held-outbox" => valid with { TerminalOutboxUnchanged = false },
            "lost-retryable-effect" => valid with { AfterReplay = valid.BeforeReplay },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        Assert.ThrowsAny<XunitException>(() => VerifyStock(broken, Original, Approved, temporary));
    }

    private static StockObservation Observe(bool temporary)
    {
        var preReopen = new StockOwner("First approved", temporary ? "Second original" : "Independent newer owner", new string('F', 64));
        var reopened = new StockOwner("First approved", temporary ? "Second approved" : "Independent newer owner", new string('F', 64));
        return new(preReopen, preReopen, reopened, Approved, Approved, Approved, true, true, !temporary, false, !temporary);
    }
}
