using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Defines the ordered page contract for catalog grouping without depending on its production implementation.</summary>
/// <remarks>2026-11-27: Establish inputs and expected results for FR-LIBRARY-003#ac-music-grouping and TEST-LIBRARY-005.</remarks>
internal static class CatalogGroupingAssertions
{
    internal sealed record Track(int Key, string Title, string? Artist, string? Album, string? Genre, int? Year);
    internal sealed record Observation(int[][] Pages, (int Occurrence, int? Year)[] Years, bool OtherGroupingCursorRejected, int[] SavedOrder);
    internal sealed record Page((int Occurrence, int? Year)[] Rows, string? Next, bool CursorRejected = false);

    internal static readonly Track[] Tracks =
    [
        new(1, "Set Zulu", "Amber", "B-Side", "Jazz", 1998),
        new(2, "Set Alpha", "Zulu", "A-Side", "Rock", 2002),
        new(3, "Set Beta", "Amber", "B-Side", "Jazz", 2002),
        new(4, "Set Gamma", null, null, null, null),
        new(6, "Set Echo", "Amber", "A-Side", "Rock", 1998),
        new(7, "Unrelated", "Amber", "B-Side", "Jazz", 1998)
    ];

    internal static readonly int[] PlaylistTracks = [1, 2, 3, 4, 1, 6, 7];

    /// <summary>Reads each advertised page and tries the first cursor with another grouping before resuming.</summary>
    internal static async Task VerifyReadAsync(string grouping, bool descending, Func<string, bool, string?, Task<Page>> browse,
        Func<Task<int[]>> readSavedOrder)
    {
        var pages = new List<int[]>();
        var years = new List<(int Occurrence, int? Year)>();
        string? cursor = null;
        string? first = null;
        for (var index = 0; index < 3; index++)
        {
            var page = await browse(grouping, descending, cursor);
            Assert.False(page.CursorRejected);
            pages.Add([.. page.Rows.Select(row => row.Occurrence)]);
            years.AddRange(page.Rows);
            cursor = page.Next;
            if (index == 0)
                first = Assert.IsType<string>(cursor);
            if (index == 1)
                Assert.NotNull(cursor);
        }
        Assert.Null(cursor);
        var changed = await browse(grouping == "None" ? "Artist" : "None", descending, first);
        Verify(grouping, descending, new([.. pages], [.. years.OrderBy(row => row.Occurrence)], changed.CursorRejected, await readSavedOrder()));
    }

    /// <summary>Returns independently pinned expected order including page breaks, null-year legacy metadata and untouched playlist order.</summary>
    internal static Observation Expected(string grouping, bool descending)
    {
        int[] order = (grouping, descending) switch
        {
            ("None", false) => [2, 3, 6, 4, 1, 5],
            ("Artist", false) => [3, 6, 1, 5, 2, 4],
            ("Album", false) => [2, 6, 3, 1, 5, 4],
            ("Genre", false) => [3, 1, 5, 2, 6, 4],
            ("Year", false) => [6, 1, 5, 2, 3, 4],
            ("Year", true) => [1, 5, 6, 3, 2, 4],
            _ => throw new ArgumentException("Unsupported grouping fixture.", nameof(grouping))
        };
        return new([.. order.Chunk(2)],
            [(1, 1998), (2, 2002), (3, 2002), (4, null), (5, 1998), (6, 1998)], true, [1, 2, 3, 4, 5, 6, 7]);
    }

    /// <summary>Verifies the same page, occurrence, revision-independent metadata and cursor checks for fixture and LiteDB results.</summary>
    internal static void Verify(string grouping, bool descending, Observation observed)
    {
        var expected = Expected(grouping, descending);
        Assert.Equal(expected.Pages.Length, observed.Pages.Length);
        Assert.All(expected.Pages.Select((page, index) => (page, index)),
            item => Assert.Equal(item.page.AsEnumerable(), observed.Pages[item.index]));
        Assert.Equal(expected.Years.AsEnumerable(), observed.Years);
        Assert.True(observed.OtherGroupingCursorRejected, "Changing the grouping must invalidate the page cursor.");
        Assert.Equal(expected.SavedOrder.AsEnumerable(), observed.SavedOrder);
    }
}
