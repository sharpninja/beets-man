using BeetsMan.Desktop.Application.Library;
using Xunit;
using Xunit.Sdk;
using static BeetsMan.Desktop.Tests.GridGroupingScreenAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Proves that the grouping screen checks discriminate fixture outcomes before binding the views.</summary>
/// <remarks>2026-11-27: Exercise the Library and Queue display observations for TEST-LIBRARY-005.</remarks>
public sealed class GridGroupingScreenMockTests
{
    /// <summary>Passes the mock screen projection for each grouping and the return to plain playback order.</summary>
    [Theory]
    [InlineData(CatalogGrouping.None)]
    [InlineData(CatalogGrouping.Artist)]
    [InlineData(CatalogGrouping.Album)]
    [InlineData(CatalogGrouping.Genre)]
    [InlineData(CatalogGrouping.Year)]
    public void MusicGroups_MatchContract(CatalogGrouping grouping)
    {
        Projection fixture = grouping switch
        {
            CatalogGrouping.None => new([], [1, 2, 3, 4], true),
            CatalogGrouping.Artist => new(["Juniper Static", "Lena Vale", "The Switchyards"], [1, 3, 4, 2], false),
            CatalogGrouping.Album => new(["Low Current", "Northern Lines", "Quiet Stations"], [1, 3, 4, 2], false),
            CatalogGrouping.Genre => new(["Indie", "Rock", "Unknown"], [1, 3, 4, 2], false),
            _ => new(["2018", "2021", "Unknown"], [3, 4, 1, 2], false)
        };
        Verify(grouping, fixture);
    }

    /// <summary>Rejects a dropped duplicate, unknown first, missing heading or grouped reorder.</summary>
    [Fact]
    public void RejectsIncompleteOrMutableGrouping()
    {
        var year = Expected(CatalogGrouping.Year);
        Projection[] wrong =
        [
            year with { Positions = [3, 1, 2] },
            year with { Positions = [4, 3, 1, 2] },
            year with { Headings = ["Unknown", "2018", "2021"] },
            year with { Headings = ["2018", "2021"] },
            year with { CanReorder = true }
        ];
        Assert.All(wrong, result => Assert.ThrowsAny<XunitException>(() => Verify(CatalogGrouping.Year, result)));
    }
}
