using Xunit;
using Xunit.Sdk;
using static BeetsMan.Desktop.Tests.RetainedMusicDatasetAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Runs the independent positive and rejection controls for retained datasets and grouped-column transitions.</summary>
/// <remarks>2026-12-15: TEST-MUSICGRID-001 and TEST-DESKTOPNAV-001 validate both acceptance and rejection before their production bindings.</remarks>
public sealed class RetainedMusicDatasetMockTests
{
    [Theory]
    [InlineData("Artist", true, false, "Artist", null)]
    [InlineData("Album", true, false, "Album", null)]
    [InlineData("Album", false, true, "Album", null)]
    [InlineData("Artist", true, true, "Artist", "The grouped grid must accept the entity column schema.")]
    [InlineData("Album", true, true, "Album", "The grouped grid must accept the entity column schema.")]
    [InlineData("Artist", true, false, "Title", "The entity list must expose its own columns.")]
    public void NavigationCanReplaceGroupedRowsWithAnEntitySchema(string expected,
        bool representedSpacer, bool bulkReset, string replacement, string? rejection)
    {
        // Avalonia DataGrid prepends its private spacer and offsets public column inserts by one when represented.
        var internalColumns = representedSpacer ? new List<string> { "Spacer", "Title", "Length" } : ["Title", "Length"];
        var firstPublicColumn = representedSpacer ? 1 : 0;
        if (bulkReset)
            internalColumns.Clear();
        else
            while (internalColumns.Count > firstPublicColumn)
                internalColumns.RemoveAt(internalColumns.Count - 1);

        var insertion = Record.Exception(() => internalColumns.Insert(firstPublicColumn, replacement));
        if (representedSpacer && bulkReset)
            Assert.IsType<ArgumentOutOfRangeException>(insertion);
        var actual = internalColumns.Skip(firstPublicColumn).FirstOrDefault();
        if (rejection is null)
            VerifyEntitySchema(insertion is null, actual, expected);
        else
            Assert.Contains(rejection, Assert.ThrowsAny<XunitException>(() =>
                VerifyEntitySchema(insertion is null, actual, expected)).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("artist", null, null)]
    [InlineData("album", null, null)]
    [InlineData("text", null, null)]
    [InlineData("native terms", null, null)]
    [InlineData("native order", null, null)]
    [InlineData("native owner", null, null)]
    [InlineData("native versus browse", null, null)]
    [InlineData("artist", "borrow pending", "A new dataset must open without unrelated rows.")]
    [InlineData("album", "borrow failure", "A failed unseen dataset must remain empty.")]
    [InlineData("text", "borrow on revisit", "Revisiting a different last-successful dataset must start empty.")]
    [InlineData("text", "clear accepted dataset", "A sort must retain the accepted rows of the exact dataset.")]
    [InlineData("native terms", "borrow pending", "A new dataset must open without unrelated rows.")]
    [InlineData("native order", "borrow pending", "A new dataset must open without unrelated rows.")]
    [InlineData("native owner", "borrow pending", "A new dataset must open without unrelated rows.")]
    [InlineData("native versus browse", "borrow pending", "A new dataset must open without unrelated rows.")]
    [InlineData("native terms", "enable retained selection", "A retained result must not allow grid actions.")]
    [InlineData("artist", "late success", "A superseded result must not replace the retained dataset.")]
    [InlineData("album", "retry wrong request", "Retry must resubmit the exact current request.")]
    [InlineData("native terms", "wrong log", "The current failures must be logged once in their destinations.")]
    public void RetainedCacheRejectsWrongDataset(string scenario, string? defect, string? rejection)
    {
        var paths = Cases(scenario);
        var expected = Expected(paths);
        var observation = defect switch
        {
            "borrow pending" => expected with { PendingUnseen = expected.Returning },
            "borrow failure" => expected with { FailedUnseen = expected.FailedReturning },
            "borrow on revisit" => expected with { RevisitingPrior = expected.Returning },
            "clear accepted dataset" => expected with { Returning = expected.PendingUnseen },
            "enable retained selection" => expected with { Returning = expected.Returning with { Selectable = true } },
            "late success" => expected with { AfterLate = expected.First },
            "retry wrong request" => expected with { ExactRetry = false },
            "wrong log" => expected with { LoggedFailures = ["Tracks"] },
            _ => expected
        };
        if (rejection is null)
            Verify(paths, observation);
        else
            Assert.Contains(rejection, Assert.ThrowsAny<XunitException>(() => Verify(paths, observation)).Message, StringComparison.Ordinal);
    }
}
