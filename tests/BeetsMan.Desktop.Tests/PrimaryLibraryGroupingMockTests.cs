using BeetsMan.Desktop.Application.Library;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Pins the shared track result reached by the approved primary Library navigation.</summary>
/// <remarks>2026-12-15: FR-MUSICGRID-001#ac-library-navigation-grouping, ac-continuous-scroll and TEST-MUSICGRID-001 observe track rows as well as headings.</remarks>
public sealed class PrimaryLibraryGroupingMockTests
{
    [Theory]
    [InlineData(CatalogGrouping.Artist, "correct", null)]
    [InlineData(CatalogGrouping.Album, "correct", null)]
    [InlineData(CatalogGrouping.Artist, "artist entities", "The primary destination must show track rows.")]
    [InlineData(CatalogGrouping.Album, "album entities", "The primary destination must show track rows.")]
    [InlineData(CatalogGrouping.Artist, "headings only", "The group must render track rows below its header.")]
    [InlineData(CatalogGrouping.Album, "headings only", "The group must render track rows below its header.")]
    [InlineData(CatalogGrouping.Artist, "secondary shortcut", "The primary navigation item must stay selected.")]
    [InlineData(CatalogGrouping.Album, "first range only", "The result must retain every filtered track.")]
    [InlineData(CatalogGrouping.Artist, "changed result", "The last track must belong to the original continuous result.")]
    [InlineData(CatalogGrouping.Album, "no playback", "The rendered fixture tracks must be playable.")]
    public void PrimaryDestinationsRetainPlayableTracks(CatalogGrouping grouping, string behavior, string? rejection)
    {
        var observed = SimulateTracks(grouping);
        observed = behavior switch
        {
            "artist entities" => observed with { Category = CatalogCategory.Artists, Columns = ["Artist"] },
            "album entities" => observed with { Category = CatalogCategory.Albums, Columns = ["Album", "Album artist"] },
            "headings only" => observed with { VisibleTracks = [], VisiblePlayableTracks = [] },
            "secondary shortcut" => observed with { SelectedNavigation = $"Library.Group.{grouping}" },
            "first range only" => observed with { TrackIds = observed.TrackIds[..64] },
            "changed result" => observed with { TailResultId = Guid.Empty },
            "no playback" => observed with { VisiblePlayableTracks = [] },
            "correct" => observed,
            _ => throw new ArgumentOutOfRangeException(nameof(behavior))
        };

        if (rejection is null)
            Verify(grouping, observed);
        else
            Assert.Contains(rejection, Assert.ThrowsAny<XunitException>(() => Verify(grouping, observed)).Message,
                StringComparison.Ordinal);
    }

    internal static string NavigationId(CatalogGrouping grouping) => grouping switch
    {
        CatalogGrouping.Artist => "Library.Artists",
        CatalogGrouping.Album => "Library.Albums",
        _ => throw new ArgumentOutOfRangeException(nameof(grouping))
    };

    internal static void Verify(CatalogGrouping grouping, GroupedTracks observed)
    {
        Assert.True(observed.Category == CatalogCategory.Tracks, "The primary destination must show track rows.");
        Assert.True(string.Equals(NavigationId(grouping), observed.SelectedNavigation, StringComparison.Ordinal),
            "The primary navigation item must stay selected.");
        Assert.Equal(grouping, observed.Grouping);
        Assert.Equal(new[] { "#", "Title", "Length", "Rating", "Contributing artist", "Album", "Genre" }, observed.Columns);
        Assert.True(observed.ResultId != Guid.Empty && observed.ResultId == observed.TailResultId,
            "The last track must belong to the original continuous result.");

        var expected = ExpectedGrid(grouping);
        var expectedIds = expected.SelectMany(group => group.Members).ToArray();
        Assert.True(observed.TrackIds.SequenceEqual(expectedIds), "The result must retain every filtered track.");
        Assert.Equal(expected.Select(group => (group.Title, group.Members.Length)), observed.Groups);
        Assert.True(observed.VisibleTracks.Length > 0 &&
            observed.VisibleTracks.All(key => expectedIds.Contains(key)),
            "The group must render track rows below its header.");
        Assert.True(observed.VisibleTracks.SequenceEqual(observed.VisiblePlayableTracks), "The rendered fixture tracks must be playable.");
    }

    private static (string Title, int[] Members)[] ExpectedGrid(CatalogGrouping grouping)
    {
        static int[] Descending(int start, int count, int omit) =>
            Enumerable.Range(start, count).Where(id => id != omit).Reverse().ToArray();

        return grouping switch
        {
            CatalogGrouping.Artist => [("North", Enumerable.Range(0, 68).Select(index => 1135 - 2 * index).ToArray()),
                ("South", Enumerable.Range(0, 67).Select(index => 1134 - 2 * index).ToArray()), ("Unknown", [1137, 1136])],
            CatalogGrouping.Album => [("A-Sides", Descending(1001, 64, 1025)),
                ("B-Sides", Descending(1065, 73, 1100)), ("Unknown", [1100, 1025])],
            _ => throw new ArgumentOutOfRangeException(nameof(grouping))
        };
    }

    private static GroupedTracks SimulateTracks(CatalogGrouping grouping)
    {
        string Metadata(int number) => grouping switch
        {
            CatalogGrouping.Artist when number <= 135 => number % 2 == 0 ? "South" : "North",
            CatalogGrouping.Album when number is not (25 or 100) => number <= 64 ? "A-Sides" : "B-Sides",
            _ => "Unknown"
        };
        var groups = Enumerable.Range(1, 137).Reverse().GroupBy(Metadata)
            .OrderBy(group => group.Key, StringComparer.Ordinal).ToArray();
        var resultId = new Guid("793a7447-bd1c-4706-9c51-84c44f064860");
        return new(CatalogCategory.Tracks, grouping,
            grouping == CatalogGrouping.Artist ? "Library.Artists" : "Library.Albums",
            ["#", "Title", "Length", "Rating", "Contributing artist", "Album", "Genre"], resultId, resultId,
            [.. groups.SelectMany(group => group).Select(number => 1000 + number)],
            [.. groups.Select(group => (group.Key, group.Count()))], [.. groups[0].Take(4).Select(number => 1000 + number)],
            [.. groups[0].Take(4).Select(number => 1000 + number)]);
    }

    internal sealed record GroupedTracks(CatalogCategory Category, CatalogGrouping Grouping, string SelectedNavigation,
        string[] Columns, Guid ResultId, Guid TailResultId, int[] TrackIds, (string Title, int Count)[] Groups,
        int[] VisibleTracks, int[] VisiblePlayableTracks);
}
