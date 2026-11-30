using BeetsMan.Desktop.Application.Library;
using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Defines the visible grouping contract independently of the grid implementation.</summary>
/// <remarks>2026-11-27: Pin headings, occurrence order, and queue drag availability for TEST-LIBRARY-005 and FR-LIBRARY-003#ac-music-grouping.</remarks>
internal static class GridGroupingScreenAssertions
{
    internal sealed record Projection(string[] Headings, int[] Positions, bool CanReorder);

    /// <summary>Returns the expected display of the same four occurrences across all group choices.</summary>
    internal static Projection Expected(CatalogGrouping grouping) => grouping switch
    {
        CatalogGrouping.Artist => new(["Juniper Static", "Lena Vale", "The Switchyards"], [1, 3, 4, 2], false),
        CatalogGrouping.Album => new(["Low Current", "Northern Lines", "Quiet Stations"], [1, 3, 4, 2], false),
        CatalogGrouping.Genre => new(["Indie", "Rock", "Unknown"], [1, 3, 4, 2], false),
        CatalogGrouping.Year => new(["2018", "2021", "Unknown"], [3, 4, 1, 2], false),
        _ => new([], [1, 2, 3, 4], true)
    };

    /// <summary>Checks the rendered group order and retains each stable occurrence exactly once.</summary>
    internal static void Verify(CatalogGrouping grouping, Projection observation)
    {
        var expected = Expected(grouping);
        Assert.Equal(expected.Headings, observation.Headings);
        Assert.Equal(expected.Positions, observation.Positions);
        Assert.Equal(expected.CanReorder, observation.CanReorder);
    }
}
