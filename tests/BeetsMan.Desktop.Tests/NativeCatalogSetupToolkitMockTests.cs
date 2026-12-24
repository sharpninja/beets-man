using Xunit;
using Xunit.Sdk;
using static BeetsMan.Desktop.Tests.NativeCatalogSetupToolkitEvidence;

namespace BeetsMan.Desktop.Tests;

/// <summary>Pins the approved native Settings catalog selection, migration and repair workflow before its Toolkit binding.</summary>
public sealed class NativeCatalogSetupToolkitMockTests
{
    [Theory]
    [InlineData("valid", null)]
    [InlineData("write during preview", "preview stays read-only")]
    [InlineData("select changed paths", "select the displayed locations")]
    [InlineData("reuse canceled selection", "discard the exact preview")]
    [InlineData("activate pending migration", "Keep the previous profile active")]
    public void SelectionRequiresAnExplicitCurrentPreview(string fault, string? rejected)
    {
        var paths = new Paths("/settings/beets.yaml", "/catalog/native.db", "/music");
        var proposed = new Selection(Guid.NewGuid(), paths);
        var trace = new SelectionTrace(proposed, fault == "write during preview", fault == "reuse canceled selection" ? proposed : null,
            fault == "select changed paths" ? proposed with { Locations = paths with { Catalog = "/private/different.db" } } : proposed,
            fault == "activate pending migration");
        Verify(rejected, () => AssertSelection(trace, proposed));
    }

    [Theory]
    [InlineData("valid", null)]
    [InlineData("skip mapping check", "prepare the exact owner before review")]
    [InlineData("hide unresolved entry", "review every reference")]
    [InlineData("cancel commits", "Cancel leaves the previous profile")]
    [InlineData("approve newer digest", "Apply the displayed review identity")]
    [InlineData("drop unresolved at cutover", "retain unresolved references")]
    [InlineData("open before activation", "open the verified native catalog")]
    public void MigrationApprovesTheDisplayedMappingsAndKeepsUnresolvedReferences(string fault, string? rejected)
    {
        var entries = Enumerable.Range(1, 6).Select(index => new Entry(index, CanApply: index <= 4)).ToArray();
        var review = new MigrationReview(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 7, new('A', 64), entries);
        var receipt = new AcceptedMigration(review.ProfileId, review.LocalCatalogId, review.BindingRevision + 1, 4,
            fault == "drop unresolved at cutover" ? 0 : 2);
        var trace = new MigrationTrace(fault != "skip mapping check", fault == "hide unresolved entry" ? entries[..5] : entries,
            fault == "cancel commits", review.Id, fault == "approve newer digest" ? new('B', 64) : review.Digest, receipt,
            fault != "open before activation");
        Verify(rejected, () => AssertMigration(trace, review));
    }

    [Theory]
    [InlineData("valid", null)]
    [InlineData("discard retained owner", "keep the retained owner")]
    [InlineData("repair bypasses preview", "review the repaired candidate")]
    [InlineData("retry chooses new owner", "retry only the retained locations")]
    public void RepairUsesAnotherCandidateOnlyForAnUnboundProfile(string fault, string? rejected)
    {
        var owner = new Paths("/settings/beets.yaml", "/catalog/native.db", "/music");
        var repaired = new Paths("/settings/recovered.yaml", "/catalog/native.db", "/music");
        var trace = new RepairTrace(owner.Configuration, "native-config-include-unavailable", fault == "discard retained owner" ? null : owner,
            fault == "retry chooses new owner" ? repaired : owner, fault != "repair bypasses preview", repaired);
        Verify(rejected, () => AssertRepair(trace, owner, repaired));
    }

    private static void Verify(string? rejected, Action assertions)
    {
        if (rejected is null)
            assertions();
        else
            Assert.Contains(rejected, Assert.ThrowsAny<XunitException>(assertions).Message, StringComparison.Ordinal);
    }
}

internal static class NativeCatalogSetupToolkitEvidence
{
    internal sealed record Paths(string Configuration, string Catalog, string Root);
    internal sealed record Selection(Guid Id, Paths Locations);
    internal sealed record SelectionTrace(Selection Preview, bool PreviewWrote, Selection? CanceledSelection, Selection? Confirmed, bool ActiveBeforeApproval);
    internal sealed record Entry(int Id, bool CanApply);
    internal sealed record MigrationReview(Guid Id, Guid ProfileId, Guid LocalCatalogId, long BindingRevision, string Digest, Entry[] Entries);
    internal sealed record AcceptedMigration(Guid ProfileId, Guid LocalCatalogId, long BindingRevision, int Applied, int Retained);
    internal sealed record MigrationTrace(bool RefreshedBeforeReview, Entry[] Displayed, bool CanceledMigrated, Guid ApprovedId,
        string ApprovedDigest, AcceptedMigration Result, bool OpenedOnlyAfterActivation);
    internal sealed record RepairTrace(string ConfigurationPath, string Problem, Paths? RetainedAfterFailure, Paths? RetriedBoundOwner,
        bool PreviewedNewCandidate, Paths NewCandidate);

    internal static void AssertSelection(SelectionTrace trace, Selection proposal)
    {
        Assert.True(trace.Preview == proposal && !trace.PreviewWrote, "Native catalog preview stays read-only.");
        Assert.True(trace.CanceledSelection is null, "Cancel must discard the exact preview.");
        Assert.True(trace.Confirmed == proposal, "Confirm can select the displayed locations only.");
        Assert.False(trace.ActiveBeforeApproval, "Keep the previous profile active until reference migration is approved.");
    }

    internal static void AssertMigration(MigrationTrace trace, MigrationReview review)
    {
        Assert.True(trace.RefreshedBeforeReview, "Refresh to prepare the exact owner before review.");
        Assert.True(trace.Displayed.SequenceEqual(review.Entries), "Show and review every reference including the unresolved rows.");
        Assert.False(trace.CanceledMigrated, "Cancel leaves the previous profile unchanged.");
        Assert.True((trace.ApprovedId, trace.ApprovedDigest) == (review.Id, review.Digest), "Apply the displayed review identity and digest.");
        Assert.True(trace.Result == new AcceptedMigration(review.ProfileId, review.LocalCatalogId, review.BindingRevision + 1, 4, 2),
            "Verify the same owner and retain unresolved references.");
        Assert.True(trace.OpenedOnlyAfterActivation, "Only open the verified native catalog after activation.");
    }

    internal static void AssertRepair(RepairTrace trace, Paths owner, Paths repaired)
    {
        Assert.Equal(owner.Configuration, trace.ConfigurationPath);
        Assert.Equal("native-config-include-unavailable", trace.Problem);
        Assert.True(trace.RetainedAfterFailure == owner, "On repair failure keep the retained owner.");
        Assert.True(trace.RetriedBoundOwner == owner, "A bound repair can retry only the retained locations.");
        Assert.True(trace.PreviewedNewCandidate && trace.NewCandidate == repaired, "An unbound repair must review the repaired candidate before selection.");
    }
}
