using BeetsMan.Desktop.Application.Library;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Proves the expected mapping of the Library grouping command before binding the ViewModel.</summary>
/// <remarks>2026-11-27: Exercise the Toolkit command boundary for FR-LIBRARY-003#ac-music-grouping and TEST-LIBRARY-005.</remarks>
public sealed class CatalogGroupingCommandMockTests
{
    internal static BrowseCatalog Before { get; } = new(CatalogCategory.Tracks,
        new("Harbor", PlaylistId: Guid.Parse("390a6f88-7fc9-45d6-918f-1d2b7aeee820")),
        new(CatalogSortKey.Title, Descending: true) { PreservePlaylistOccurrences = true }, "prior-cursor");

    /// <summary>Rejects a reset filter, altered sort, old cursor or lost grouping.</summary>
    [Fact]
    public void DetectsChangesOutsideGrouping()
    {
        var expected = new BrowseCatalog(CatalogCategory.Tracks, Before.Filter,
            new(CatalogSortKey.Title, Descending: true) { Grouping = CatalogGrouping.Year, PreservePlaylistOccurrences = true });
        VerifyGroupingCommand(expected, CatalogGrouping.Year);
        BrowseCatalog[] wrong =
        [
            expected with { Category = CatalogCategory.Library },
            expected with { Filter = new() },
            expected with { Sort = expected.Sort with { Descending = false } },
            expected with { Sort = expected.Sort with { PreservePlaylistOccurrences = false } },
            expected with { Sort = expected.Sort with { Grouping = CatalogGrouping.Genre } },
            expected with { Page = Before.Page }
        ];
        Assert.All(wrong, actual => Assert.ThrowsAny<XunitException>(() => VerifyGroupingCommand(actual, CatalogGrouping.Year)));
    }

    /// <summary>Checks the actual dispatch against the pinned browse context and selected grouping.</summary>
    internal static void VerifyGroupingCommand(BrowseCatalog actual, CatalogGrouping grouping)
    {
        Assert.Equal(CatalogCategory.Tracks, actual.Category);
        Assert.Equal(Before.Filter, actual.Filter);
        Assert.Equal(new CatalogSort(CatalogSortKey.Title, Descending: true)
        {
            PreservePlaylistOccurrences = true,
            Grouping = grouping
        }, actual.Sort);
        Assert.Null(actual.Page);
    }
}
