using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Defines the sizing, wrapping, and gesture invariants expected in both desktop grids.</summary>
/// <remarks>2026-11-27: Pin independent observations for TEST-LIBRARY-005 and FR-LIBRARY-003#ac-fit-and-wrap.</remarks>
internal static class GridFitWrapAssertions
{
    internal sealed record Fit(double Width, double MinWidth, double MaxWidth, double HeaderWidth, double LongestWidth,
        bool LongestRowWasOutsideViewport, double[] NeighborWidthsBefore, double[] NeighborWidthsAfter, int Sorts, int Activations);

    internal sealed record Wrapped(double SingleLineHeight, double ActualRowHeight, int TextLines, bool EntireValuePresent);

    /// <summary>Requires a fitted divider to consider the entire loaded source and preserve unrelated widths and actions.</summary>
    internal static void VerifyFit(Fit observation)
    {
        Assert.True(observation.LongestRowWasOutsideViewport, "The fitting fixture must put its longest value outside the viewport.");
        var expected = Math.Clamp(Math.Max(observation.HeaderWidth, observation.LongestWidth), observation.MinWidth, observation.MaxWidth);
        Assert.InRange(observation.Width, expected - 2, expected + 2);
        Assert.Equal(observation.NeighborWidthsBefore.Length, observation.NeighborWidthsAfter.Length);
        Assert.All(observation.NeighborWidthsBefore.Select((width, index) => (width, index)), neighbor =>
            Assert.InRange(observation.NeighborWidthsAfter[neighbor.index], neighbor.width - 1, neighbor.width + 1));
        Assert.Equal(0, observation.Sorts);
        Assert.Equal(0, observation.Activations);
    }

    /// <summary>Requires the row to grow and retain the complete value without clipping or ellipsizing.</summary>
    internal static void VerifyWrap(Wrapped observation)
    {
        Assert.True(observation.EntireValuePresent);
        Assert.True(observation.TextLines > 1);
        Assert.True(observation.ActualRowHeight > observation.SingleLineHeight + 5);
    }
}
