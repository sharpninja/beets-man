using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Proves continuous-result and complete-selection assertions with a test-owned music source.</summary>
/// <remarks>2026-12-04: Start the pre-code contracts for TEST-MUSICGRID-001 and FR-MUSICGRID-001#ac-continuous-scroll and ac-select-drag-group.</remarks>
public sealed class MusicGridContractMockTests
{
    private const int PreviousPageLimit = 100;
    private const int MatchedRowCount = 137;
    private const int ViewportSize = 12;

    /// <summary>Loads the final match using a viewport range of the same result across all four grid hosts.</summary>
    /// <remarks>2026-12-04: Reject a truncated result, a range reset and stale-result reuse for FR-MUSICGRID-001#ac-continuous-scroll.</remarks>
    [Theory]
    [InlineData("Library")]
    [InlineData("Search")]
    [InlineData("SavedPlaylist")]
    [InlineData("Queue")]
    public void MusicGridContinuousScroll(string surface) => VerifyContinuousScroll(new Fixture(), surface);

    /// <summary>Rejects an apparently successful source when it violates the continuous-result contract.</summary>
    /// <remarks>2026-12-04: Run the same TEST-MUSICGRID-001 assertions against each wrong result.</remarks>
    [Theory]
    [InlineData("Truncate", "whole filtered count")]
    [InlineData("ResetRange", "same result at the requested offset")]
    [InlineData("StaleRead", "superseded result")]
    [InlineData("ReuseFilteredResult", "Changing the filter must create a new result")]
    [InlineData("PageAction", "no page actions")]
    public void ContinuousScrollRejectsWrongFixture(string defect, string expectedFailure)
    {
        var error = Assert.ThrowsAny<XunitException>(() => VerifyContinuousScroll(new Fixture(defect), "Library"));
        Assert.Contains(expectedFailure, error.Message, StringComparison.Ordinal);
    }

    /// <summary>Exercises both group input paths with ordered duplicate occurrences beyond the realized rows.</summary>
    /// <remarks>2026-12-04: Exercise the selection and drag contract for FR-MUSICGRID-001#ac-select-drag-group.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MusicGridSelectsAndDragsCompleteGroup(bool drag) => VerifyCompleteGroup(new Fixture(), drag);

    /// <summary>Rejects clipped, deduplicated and reversed group memberships with the same assertions.</summary>
    /// <remarks>2026-12-04: Prove discriminating TEST-MUSICGRID-001 controls before binding a production grid.</remarks>
    [Theory]
    [InlineData("OnlyRealized", false)]
    [InlineData("OnlyRealized", true)]
    [InlineData("Deduplicate", true)]
    [InlineData("Reverse", true)]
    public void CompleteGroupRejectsWrongFixture(string defect, bool drag)
    {
        var error = Assert.ThrowsAny<XunitException>(() => VerifyCompleteGroup(new Fixture(defect), drag));
        Assert.Contains("complete ordered group", error.Message, StringComparison.Ordinal);
    }

    /// <summary>Reads successive offsets and verifies the pinned result identity and sort-change invalidation.</summary>
    internal static void VerifyContinuousScroll(IMusicGridObservation source, string surface)
    {
        var opened = source.Open(surface, "Match", descending: false, groupByArtist: false);
        Assert.True(opened.Count == MatchedRowCount, "The result must expose the whole filtered count.");
        Assert.True(!opened.HasPageActions, "The continuously scrolling grid must expose no page actions.");
        Assert.Equal(ExpectedKey(1), opened.Initial[0]);
        Assert.Equal(ExpectedKey(ViewportSize), opened.Initial[^1]);

        foreach (var start in new[] { ViewportSize, PreviousPageLimit - 2, MatchedRowCount - 3 })
        {
            var range = source.Read(opened.Result, start, ViewportSize);
            var expected = Enumerable.Range(start + 1, Math.Min(ViewportSize, MatchedRowCount - start)).Select(ExpectedKey);
            Assert.True(range is not null && range.Result == opened.Result && range.Start == start && range.Keys.SequenceEqual(expected),
                "Viewport movement must read the same result at the requested offset.");
        }

        var reversed = source.Open(surface, "Match", descending: true, groupByArtist: false);
        Assert.NotEqual(opened.Result, reversed.Result);
        Assert.Equal(MatchedRowCount, reversed.Count);
        Assert.Equal(ExpectedKey(MatchedRowCount), reversed.Initial[0]);
        Assert.Null(source.SelectGroup(opened.Result, "North", drag: false));
        Assert.True(source.Read(opened.Result, 0, ViewportSize) is null, "A superseded result must reject a later range read.");

        var filtered = source.Open(surface, "Other", descending: true, groupByArtist: false);
        Assert.True(filtered.Result != reversed.Result, "Changing the filter must create a new result.");
        Assert.Equal(8, filtered.Count);
        Assert.Equal(ExpectedKey(145), filtered.Initial[0]);
        Assert.Equal(ExpectedKey(138), filtered.Initial[^1]);
        Assert.Null(source.Read(reversed.Result, 0, ViewportSize));
    }

    /// <summary>Verifies selection and drag use the full ordered group without mutating the underlying occurrence order.</summary>
    internal static void VerifyCompleteGroup(IMusicGridObservation source, bool drag)
    {
        var opened = source.Open("SavedPlaylist", "Match", descending: false, groupByArtist: true);
        var before = source.ReadStoredOrder();
        var group = Assert.Single(opened.Groups, candidate => candidate.Name is "North");
        Assert.Equal(0, group.Start);
        Assert.Equal(110, group.Count);
        Assert.Contains(opened.Groups, candidate => candidate.Name is "Unknown" && candidate.Count == 1);
        Assert.Equal(ViewportSize, opened.Initial.Length);

        var keys = source.SelectGroup(opened.Result, group.Name, drag);
        var expected = Enumerable.Range(1, 110).Select(ExpectedKey);
        Assert.True(keys is not null && keys.SequenceEqual(expected),
            "The complete ordered group must include unrealized rows and distinct repeated occurrences.");
        Assert.Equal(before, source.ReadStoredOrder());
    }

    private static RowKey ExpectedKey(int occurrence) => new(occurrence == 91 ? 3 : occurrence, occurrence);

    /// <summary>Supplies the observations shared by the mock suite and the later production binding.</summary>
    internal interface IMusicGridObservation
    {
        OpenedGrid Open(string surface, string filter, bool descending, bool groupByArtist);
        GridRange? Read(Guid result, int start, int count);
        RowKey[]? SelectGroup(Guid result, string group, bool drag);
        RowKey[] ReadStoredOrder();
    }

    internal sealed record RowKey(int CatalogId, int OccurrenceId);
    internal sealed record GroupBoundary(string Name, int Start, int Count);
    internal sealed record OpenedGrid(Guid Result, int Count, RowKey[] Initial, GroupBoundary[] Groups, bool HasPageActions);
    internal sealed record GridRange(Guid Result, int Start, RowKey[] Keys);

    private sealed class Fixture(string? defect = null) : IMusicGridObservation
    {
        private static readonly SourceRow[] Stored = Enumerable.Range(1, 145)
            .Select(occurrence => new SourceRow(new(occurrence == 91 ? 3 : occurrence, occurrence),
                occurrence <= 137 ? $"Match {occurrence:D3}" : $"Other {occurrence:D3}",
                occurrence <= 110 ? "North" : occurrence == 137 ? null : "South"))
            .ToArray();

        private SourceRow[] rows = [];
        private Guid active;

        public OpenedGrid Open(string surface, string filter, bool descending, bool groupByArtist)
        {
            Assert.Contains(surface, new[] { "Library", "Search", "SavedPlaylist", "Queue" }, StringComparer.Ordinal);
            var filtered = Stored.Where(row => row.Title.StartsWith(filter, StringComparison.Ordinal));
            var ordered = descending
                ? filtered.OrderByDescending(row => row.Title, StringComparer.Ordinal)
                : filtered.OrderBy(row => row.Title, StringComparer.Ordinal);
            rows = groupByArtist ? ordered.OrderBy(row => row.Artist ?? "Unknown", StringComparer.Ordinal).ToArray() : ordered.ToArray();
            if (defect is "Truncate")
                rows = rows.Take(PreviousPageLimit).ToArray();

            if (defect is not "ReuseFilteredResult" || filter is not "Other")
                active = Guid.NewGuid();
            var groups = new List<GroupBoundary>();
            var start = 0;
            if (groupByArtist)
            {
                foreach (var group in rows.GroupBy(row => row.Artist ?? "Unknown", StringComparer.Ordinal))
                {
                    var count = group.Count();
                    groups.Add(new(group.Key, start, count));
                    start += count;
                }
            }

            return new(active, rows.Length, rows.Take(ViewportSize).Select(row => row.Key).ToArray(), [.. groups], defect is "PageAction");
        }

        public GridRange? Read(Guid result, int start, int count)
        {
            if (result != active && defect is not "StaleRead")
                return null;

            var offset = defect is "ResetRange" ? 0 : start;
            return new(result, offset, rows.Skip(offset).Take(count).Select(row => row.Key).ToArray());
        }

        public RowKey[]? SelectGroup(Guid result, string group, bool drag)
        {
            if (result != active)
                return null;

            var keys = rows.Where(row => string.Equals(row.Artist ?? "Unknown", group, StringComparison.Ordinal)).Select(row => row.Key);
            return defect switch
            {
                "OnlyRealized" => keys.Take(ViewportSize).ToArray(),
                "Deduplicate" when drag => keys.DistinctBy(key => key.CatalogId).ToArray(),
                "Reverse" when drag => keys.Reverse().ToArray(),
                _ => keys.ToArray()
            };
        }

        public RowKey[] ReadStoredOrder() => Stored.Select(row => row.Key).ToArray();
    }

    private sealed record SourceRow(RowKey Key, string Title, string? Artist);
}
