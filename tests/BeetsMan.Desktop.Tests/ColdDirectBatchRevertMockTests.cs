using Xunit;
using Xunit.Sdk;
using static BeetsMan.Desktop.Tests.MixedNativeBatchPublicationAssertions;

namespace BeetsMan.Desktop.Tests;

public sealed class ColdDirectBatchRevertMockTests
{
    [Theory]
    [InlineData("reverted", false)]
    [InlineData("stale-library-batch-review", false)]
    [InlineData("direct-peer-catalog-origin-invalid", false)]
    [InlineData("native-replica-catalog-binding-changed", false)]
    [InlineData("cancelled", false)]
    [InlineData("library-batch-commit-in-progress", true)]
    public void PersistedDirectAdmissionRoutesOnlyTheExactLocalBatch(string expected, bool entered)
    {
        var (before, after) = Model(expected, entered);
        VerifyColdDirectRevert(before, after, before.Direct.Scope, before.Direct.Batch, before.Direct.Commit!.Value,
            before.Direct.Review!.Value, before.Direct.Children, expected, entered);
    }

    [Theory]
    [InlineData("exact enrolled Direct approval")]
    [InlineData("ordinary batch untouched")]
    [InlineData("independent stock read stays blocked")]
    [InlineData("exact routed outcome")]
    [InlineData("no external effects")]
    [InlineData("only Direct private state cleared")]
    [InlineData("fenced Direct batch untouched")]
    public void OracleRejectsWrongBindingAndEffects(string expected)
    {
        var mode = expected == "fenced Direct batch untouched" ? "stale-library-batch-review" : "reverted";
        var (before, after) = Model(mode, false);
        var changed = expected == "exact enrolled Direct approval" ? before with { Direct = before.Ordinary } : before;
        after = expected switch
        {
            "ordinary batch untouched" => after with { Ordinary = after.Ordinary with { PrivateCopy = null } },
            "independent stock read stays blocked" => after with { StockBlocked = false },
            "exact routed outcome" => after with { Outcome = "native-inspection-unavailable" },
            "no external effects" => after with { OwnerCalls = 1 },
            "only Direct private state cleared" => after with { Direct = after.Direct with { PrivateCopy = before.Direct.PrivateCopy } },
            "fenced Direct batch untouched" => after with { Direct = after.Direct with { Children = [] } },
            _ => after
        };
        var failure = Record.Exception(() => VerifyColdDirectRevert(changed, after, before.Direct.Scope, before.Direct.Batch,
            before.Direct.Commit!.Value, before.Direct.Review!.Value, before.Direct.Children, mode, false));
        Assert.Contains(expected, Assert.IsAssignableFrom<XunitException>(failure).Message, StringComparison.Ordinal);
    }

    private static (ColdDirectBatchObservation Before, ColdDirectBatchObservation After) Model(string outcome, bool entered)
    {
        var local = Guid.NewGuid();
        var ordinary = new ColdDirectBatchState($"library/{local:N}", Guid.NewGuid(), null, Guid.NewGuid(), [Guid.NewGuid()],
            "ordinary receipt", "Absent", "ordinary private copy", false);
        var direct = new ColdDirectBatchState($"direct/{Guid.NewGuid():N}/{local:N}", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            [Guid.NewGuid(), Guid.NewGuid()], "direct receipts", "Staged", "direct private copy", entered);
        ColdDirectBatchObservation before = new("retained", direct, ordinary, "stock", "audio", "empty publication surfaces", 0, true);
        var state = outcome == "reverted"
            ? direct with { Batch = Guid.NewGuid(), Commit = null, Review = null, Children = [], NativeReviewState = "Cancelled", PrivateCopy = null }
            : direct;
        return (before, before with { Outcome = outcome, Direct = state });
    }
}
