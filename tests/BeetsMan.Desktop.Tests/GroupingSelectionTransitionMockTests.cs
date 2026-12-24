using BeetsMan.Desktop.Application.Library;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Specifies occurrence selection across a grouping change that clears the pending grid.</summary>
/// <remarks>2026-12-15: FR-MUSICGRID-001#ac-shared-control and ac-library-navigation-grouping preserve repeated occurrences only within the same catalog and filter.</remarks>
public sealed class GroupingSelectionTransitionMockTests
{
    private static readonly Guid RepeatedTrack = new(3, 7, 0, 0, 0, 0, 0, 0, 0, 0, 0);
    private static readonly Guid ThirdEntry = new(3, 6, 0, 0, 0, 0, 0, 0, 0, 0, 0);
    private static readonly Guid FourthEntry = new(4, 6, 0, 0, 0, 0, 0, 0, 0, 0, 0);

    [Theory]
    [InlineData(null, null)]
    [InlineData("uncached loses keys", "Regrouping must retain both exact playlist occurrences.")]
    [InlineData("record conflation", "Regrouping must retain both exact playlist occurrences.")]
    [InlineData("different filter", "Changing the filter must clear occurrence selection.")]
    [InlineData("different catalog", "Changing the catalog must clear occurrence selection.")]
    [InlineData("actions during load", "Pending selection must have no actionable result.")]
    public void RegroupingRetainsOnlyTheCurrentDatasetSelection(string? defect, string? rejection)
    {
        MusicGridRowKey[] selected = [new(RepeatedTrack, ThirdEntry), new(RepeatedTrack, FourthEntry)];
        var mock = new Observation(defect switch
        {
            "uncached loses keys" => [],
            "record conflation" => [selected[0]],
            _ => selected
        }, defect == "different filter" ? selected : [], defect == "different catalog" ? selected : [],
            defect == "actions during load");
        if (rejection is null)
            Verify(mock);
        else
            Assert.Contains(rejection, Assert.ThrowsAny<XunitException>(() => Verify(mock)).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("selection cleared", null, null)]
    [InlineData("request superseded", null, null)]
    [InlineData("selection cleared", "restore visible occurrence", "A late resolution must leave the visible selection clear.")]
    [InlineData("selection cleared", "restore actionable track", "A late resolution must leave the actionable selection clear.")]
    [InlineData("request superseded", "restore visible occurrence", "A late resolution must leave the visible selection clear.")]
    [InlineData("request superseded", "restore actionable track", "A late resolution must leave the actionable selection clear.")]
    public void LateResolutionRespectsSelectionChanges(string action, string? defect, string? rejection)
    {
        Assert.True(action is "selection cleared" or "request superseded");
        MusicGridRowKey[] visible = defect == "restore visible occurrence" ? [new(RepeatedTrack, ThirdEntry)] : [];
        Guid[] actionable = defect == "restore actionable track" ? [RepeatedTrack] : [];
        if (rejection is null)
            VerifyLateResolution(visible, actionable);
        else
            Assert.Contains(rejection, Assert.ThrowsAny<XunitException>(() => VerifyLateResolution(visible, actionable)).Message,
                StringComparison.Ordinal);
    }

    internal static void Verify(Observation actual)
    {
        MusicGridRowKey[] expected = [new(RepeatedTrack, ThirdEntry), new(RepeatedTrack, FourthEntry)];
        Assert.True(actual.AfterGrouping.SequenceEqual(expected), "Regrouping must retain both exact playlist occurrences.");
        Assert.True(actual.AfterFilter.Length == 0, "Changing the filter must clear occurrence selection.");
        Assert.True(actual.AfterCatalog.Length == 0, "Changing the catalog must clear occurrence selection.");
        Assert.False(actual.PendingActionsAllowed, "Pending selection must have no actionable result.");
    }

    internal static void VerifyLateResolution(MusicGridRowKey[] visible, Guid[] actionable)
    {
        Assert.True(visible.Length == 0, "A late resolution must leave the visible selection clear.");
        Assert.True(actionable.Length == 0, "A late resolution must leave the actionable selection clear.");
    }

    internal sealed record Observation(MusicGridRowKey[] AfterGrouping, MusicGridRowKey[] AfterFilter, MusicGridRowKey[] AfterCatalog,
        bool PendingActionsAllowed);
}
