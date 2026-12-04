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
    [InlineData("DropOffscreenSelection", "preserve selection and focus by occurrence")]
    [InlineData("FocusSameTrackWrongOccurrence", "preserve selection and focus by occurrence")]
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

    /// <summary>Rejects an unchanged or clipped selection, incorrect drag payload, or incomplete playlist draft update.</summary>
    /// <remarks>2026-12-04: Discriminate grid and destination effects for FR-MUSICGRID-001#ac-select-drag-group and TEST-MUSICGRID-001.</remarks>
    [Theory]
    [InlineData("ReturnWithoutSelection", false, "selection must contain every group occurrence")]
    [InlineData("SelectOnlyRealizedRows", false, "selection must contain every group occurrence")]
    [InlineData("StartClippedDrag", true, "drag must carry the complete ordered group")]
    [InlineData("DropDeduplicated", true, "draft command must keep exact group occurrence keys")]
    [InlineData("SkipDraftCommand", true, "draft command must keep exact group occurrence keys")]
    [InlineData("DropWrongOrder", true, "draft must append the complete ordered recording sequence")]
    public void GroupEffectRejectsWrongFixture(string defect, bool drag, string expected)
    {
        var failure = Assert.ThrowsAny<XunitException>(() => VerifyCompleteGroup(new Fixture(defect), drag));
        Assert.Contains(expected, failure.Message, StringComparison.Ordinal);
    }

    /// <summary>Rejects stale click and drag for an otherwise valid group after either a filter or sort change.</summary>
    /// <remarks>2026-12-04: Bind action scope to current result identity for TR-MUSICGRID-ARCH-001#ac-contract.</remarks>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void MusicGridRequiresCurrentGroupIdentity(bool changeFilter, bool drag) =>
        VerifySupersededGroup(new Fixture(), changeFilter, drag);

    /// <summary>Rejects a stale effect even when its caller receives a null result.</summary>
    /// <remarks>2026-12-04: Verify the dispatch and destination probes distinguish stale effects for TEST-MUSICGRID-001.</remarks>
    [Theory]
    [InlineData("ApplyStaleGroup", false, false)]
    [InlineData("ApplyStaleGroup", true, true)]
    [InlineData("DispatchThenRejectStaleGroup", false, true)]
    [InlineData("DispatchThenRejectStaleGroup", true, false)]
    public void SupersededGroupRejectsWrongFixture(string defect, bool changeFilter, bool drag)
    {
        var error = Assert.ThrowsAny<XunitException>(() => VerifySupersededGroup(new Fixture(defect), changeFilter, drag));
        Assert.Contains("reject its stale action without dispatch", error.Message, StringComparison.Ordinal);
    }

    /// <summary>Reads successive offsets and verifies the pinned result identity and sort-change invalidation.</summary>
    internal static void VerifyContinuousScroll(IMusicGridObservation source, string surface)
    {
        var opened = source.Open(surface, "Match", descending: false, groupByArtist: false);
        Assert.True(opened.Count == MatchedRowCount, "The result must expose the whole filtered count.");
        Assert.True(!opened.HasPageActions, "The continuously scrolling grid must expose no page actions.");
        Assert.Equal(ExpectedKey(1), opened.Initial[0]);
        Assert.Equal(ExpectedKey(ViewportSize), opened.Initial[^1]);
        RowKey[] selection = [ExpectedKey(3), ExpectedKey(8)];
        source.Select(opened.Result, selection, selection[0]);

        foreach (var start in new[] { ViewportSize, 88, PreviousPageLimit - 2, MatchedRowCount - 3, 0 })
        {
            var range = source.Read(opened.Result, start, ViewportSize);
            var expected = Enumerable.Range(start + 1, Math.Min(ViewportSize, MatchedRowCount - start)).Select(ExpectedKey);
            Assert.True(range is not null && range.Result == opened.Result && range.Start == start && range.Keys.SequenceEqual(expected),
                "Viewport movement must read the same result at the requested offset.");
            var visible = source.ReadViewport();
            Assert.Equal(opened.Result, visible.Result);
            Assert.Equal(start, visible.Start);
            Assert.True(visible.Focus == selection[0] && visible.Selection.SequenceEqual(selection),
                "Viewport movement must preserve selection and focus by occurrence, including when the same recording appears in another row.");
        }

        var reversed = source.Open(surface, "Match", descending: true, groupByArtist: false);
        Assert.NotEqual(opened.Result, reversed.Result);
        Assert.Equal(MatchedRowCount, reversed.Count);
        Assert.Equal(ExpectedKey(MatchedRowCount), reversed.Initial[0]);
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
        var expected = Enumerable.Range(1, 110).Select(ExpectedKey).ToArray();
        Assert.True(keys is not null && keys.SequenceEqual(expected),
            "The complete ordered group must include unrealized rows and distinct repeated occurrences.");
        Assert.True(source.ReadViewport().Selection.SequenceEqual(expected),
            "The grid selection must contain every group occurrence in order, including unrealized rows.");
        var originalDraft = source.ReadDraftCatalogIds();
        Assert.Empty(source.DraftAdditions);
        if (drag)
        {
            Assert.True(source.PendingDrag.SequenceEqual(expected), "A group-header drag must carry the complete ordered group.");
            source.DropIntoDraft();
            Assert.True(source.DraftAdditions.Count == 1 && source.DraftAdditions[0].SequenceEqual(expected),
                "The draft command must keep exact group occurrence keys in their display order.");
            Assert.True(source.ReadDraftCatalogIds().SequenceEqual(originalDraft.Concat(expected.Select(key => key.CatalogId))),
                "The playlist draft must append the complete ordered recording sequence including repeats.");
            Assert.Empty(source.PendingDrag);
        }
        else
        {
            Assert.Empty(source.PendingDrag);
            Assert.Empty(source.DraftAdditions);
        }
        Assert.Equal(before, source.ReadStoredOrder());
    }

    internal static void VerifySupersededGroup(IMusicGridObservation source, bool changeFilter, bool drag)
    {
        const string name = "South";
        var before = source.Open("Library", "Match", descending: false, groupByArtist: true);
        Assert.Contains(before.Groups, group => group.Name is name && group.Count == 26);
        Assert.Equal(Enumerable.Range(111, 26).Select(ExpectedKey), source.SelectGroup(before.Result, name, drag));
        Assert.Equal(new GroupAction(before.Result, name, drag), Assert.Single(source.GroupActions));

        var current = source.Open("Library", changeFilter ? "Other" : "Match", descending: !changeFilter, groupByArtist: true);
        Assert.NotEqual(before.Result, current.Result);
        Assert.Contains(current.Groups, group => group.Name is name && group.Count == (changeFilter ? 8 : 26));
        Assert.True(source.SelectGroup(before.Result, name, drag) is null && source.GroupActions.Count == 1 &&
            source.ReadViewport().Selection.Length == 0 && source.PendingDrag.Count == 0 && source.DraftAdditions.Count == 0,
            "An existing group must reject its stale action without dispatch to selection or drag.");
        var expected = changeFilter ? Enumerable.Range(138, 8) : Enumerable.Range(111, 26).Reverse();
        Assert.Equal(expected.Select(ExpectedKey), source.SelectGroup(current.Result, name, drag));
        Assert.Equal(new GroupAction(current.Result, name, drag), source.GroupActions[1]);
        Assert.Equal(2, source.GroupActions.Count);
    }

    private static RowKey ExpectedKey(int occurrence) => new(occurrence == 91 ? 3 : occurrence, occurrence);

    /// <summary>Supplies the observations shared by the mock suite and the later production binding.</summary>
    internal interface IMusicGridObservation
    {
        OpenedGrid Open(string surface, string filter, bool descending, bool groupByArtist);
        GridRange? Read(Guid result, int start, int count);
        void Select(Guid result, RowKey[] selection, RowKey focus);
        Viewport ReadViewport();
        RowKey[]? SelectGroup(Guid result, string group, bool drag);
        IReadOnlyList<GroupAction> GroupActions { get; }
        IReadOnlyList<RowKey> PendingDrag { get; }
        IReadOnlyList<RowKey[]> DraftAdditions { get; }
        void DropIntoDraft();
        int[] ReadDraftCatalogIds();
        RowKey[] ReadStoredOrder();
    }

    internal sealed record RowKey(int CatalogId, int OccurrenceId);
    internal sealed record GroupBoundary(string Name, int Start, int Count);
    internal sealed record OpenedGrid(Guid Result, int Count, RowKey[] Initial, GroupBoundary[] Groups, bool HasPageActions);
    internal sealed record GridRange(Guid Result, int Start, RowKey[] Keys);
    internal sealed record Viewport(Guid Result, int Start, RowKey[] Selection, RowKey? Focus);
    internal sealed record GroupAction(Guid Result, string Group, bool Drag);

    private sealed class Fixture(string? defect = null) : IMusicGridObservation
    {
        private static readonly SourceRow[] Stored = Enumerable.Range(1, 145)
            .Select(occurrence => new SourceRow(new(occurrence == 91 ? 3 : occurrence, occurrence),
                occurrence <= 137 ? $"Match {occurrence:D3}" : $"Other {occurrence:D3}",
                occurrence <= 110 ? "North" : occurrence == 137 ? null : "South"))
            .ToArray();

        private SourceRow[] rows = [];
        private Guid active;
        private int viewportStart;
        private RowKey[] selection = [];
        private RowKey? focused;
        private readonly List<GroupAction> groupActions = [];
        private readonly DraftFixture draft = new();
        private RowKey[] pendingDrag = [];

        public IReadOnlyList<GroupAction> GroupActions => groupActions;
        public IReadOnlyList<RowKey> PendingDrag => pendingDrag;
        public IReadOnlyList<RowKey[]> DraftAdditions => draft.Additions;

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
            viewportStart = 0;
            selection = [];
            focused = null;
            pendingDrag = [];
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
            var keys = rows.Skip(offset).Take(count).Select(row => row.Key).ToArray();
            viewportStart = offset;
            if (defect is "DropOffscreenSelection")
                selection = selection.Where(keys.Contains).ToArray();
            if (defect is "FocusSameTrackWrongOccurrence" && focused is { } previous &&
                Array.Find(keys, key => key.CatalogId == previous.CatalogId) is { } replacement)
                focused = replacement;
            return new(result, offset, keys);
        }

        public void Select(Guid result, RowKey[] selected, RowKey focus)
        {
            if (result != active)
                return;
            selection = selected;
            focused = focus;
        }

        public Viewport ReadViewport() => new(active, viewportStart, selection, focused);

        public RowKey[]? SelectGroup(Guid result, string group, bool drag)
        {
            if (result != active && defect is not "ApplyStaleGroup")
            {
                if (defect is "DispatchThenRejectStaleGroup")
                    groupActions.Add(new(result, group, drag));
                return null;
            }

            var keys = rows.Where(row => string.Equals(row.Artist ?? "Unknown", group, StringComparison.Ordinal)).Select(row => row.Key);
            groupActions.Add(new(result, group, drag));
            var members = defect switch
            {
                "OnlyRealized" => keys.Take(ViewportSize).ToArray(),
                "Deduplicate" when drag => keys.DistinctBy(key => key.CatalogId).ToArray(),
                "Reverse" when drag => keys.Reverse().ToArray(),
                _ => keys.ToArray()
            };
            if (defect is not "ReturnWithoutSelection")
                selection = defect is "SelectOnlyRealizedRows" ? members.Take(ViewportSize).ToArray() : members;
            if (drag)
                pendingDrag = defect is "StartClippedDrag" ? members.Take(ViewportSize).ToArray() : members;
            return members;
        }

        public void DropIntoDraft()
        {
            if (pendingDrag.Length == 0)
                return;
            if (defect is not "SkipDraftCommand")
            {
                var payload = defect is "DropDeduplicated" ? pendingDrag.DistinctBy(key => key.CatalogId).ToArray() : pendingDrag;
                draft.Append(payload, defect is "DropWrongOrder");
            }
            pendingDrag = [];
        }

        public int[] ReadDraftCatalogIds() => [.. draft.CatalogIds];

        public RowKey[] ReadStoredOrder() => Stored.Select(row => row.Key).ToArray();
    }

    private sealed class DraftFixture
    {
        public List<int> CatalogIds { get; } = [137];
        public List<RowKey[]> Additions { get; } = [];

        public void Append(RowKey[] payload, bool reorder)
        {
            Additions.Add(payload.ToArray());
            IEnumerable<RowKey> applied = reorder ? payload.Reverse() : payload;
            CatalogIds.AddRange(applied.Select(key => key.CatalogId));
        }
    }

    private sealed record SourceRow(RowKey Key, string Title, string? Artist);
}
