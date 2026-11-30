using Xunit;
using Xunit.Sdk;
using static BeetsMan.Desktop.Tests.GridFitWrapAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Proves the grid fit and wrapping probes reject wrong outcomes before binding them to Avalonia.</summary>
/// <remarks>2026-11-27: Mock gate for TEST-LIBRARY-005 and FR-LIBRARY-003#ac-fit-and-wrap.</remarks>
public sealed class GridFitWrapMockTests
{
    private static readonly Fit Correct = new(312, 145, 460, 132, 312, true, [48, 74, 96], [48, 74, 96], 0, 0);
    private static readonly Wrapped Multiline = new(32, 63, 3, true);

    /// <summary>Checks content fitting with the normal, minimum, and maximum effective widths.</summary>
    [Fact]
    public void GridFitAndWrap_MatchesContract()
    {
        VerifyFit(Correct);
        VerifyFit(Correct with { LongestWidth = 89, Width = 145 });
        VerifyFit(Correct with { LongestWidth = 821, Width = 460 });
        VerifyWrap(Multiline);
    }

    /// <summary>Discriminates clipped text, viewport-only fitting, changed neighbors, and accidental actions.</summary>
    [Fact]
    public void RejectsIncorrectSizingAndGestures()
    {
        Fit[] wrong =
        [
            Correct with { Width = 180 }, Correct with { Width = 505 }, Correct with { LongestRowWasOutsideViewport = false },
            Correct with { NeighborWidthsAfter = [48, 109, 96] }, Correct with { Sorts = 1 }, Correct with { Activations = 1 }
        ];
        Assert.All(wrong, result => Assert.ThrowsAny<XunitException>(() => VerifyFit(result)));
        Wrapped[] broken =
        [
            Multiline with { EntireValuePresent = false }, Multiline with { TextLines = 1 }, Multiline with { ActualRowHeight = 32 }
        ];
        Assert.All(broken, result => Assert.ThrowsAny<XunitException>(() => VerifyWrap(result)));
    }
}
