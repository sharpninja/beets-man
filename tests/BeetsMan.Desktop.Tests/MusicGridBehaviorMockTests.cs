using System.Globalization;
using BeetsMan.Desktop.Application.Library;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Defines the required grid presentation, commands, and rating recovery independently of the view.</summary>
/// <remarks>2026-12-04: Prove TEST-MUSICGRID-001 for FR-MUSICGRID-001#ac-shared-control, ac-library-navigation-grouping, and ac-rating before binding the approved screens.</remarks>
public sealed class MusicGridBehaviorMockTests
{
    private static readonly string[] SongColumns = ["#", "Title", "Length", "Rating", "Contributing artist", "Album", "Genre"];
    private static readonly string[] GridHosts = ["Library", "Search", "SavedPlaylist", "PlaylistEditor", "Queue", "CompactQueue"];

    /// <summary>Exercises column gestures, resizing, activation, selection and source order through every current grid host.</summary>
    [Fact]
    public void MusicGridSharedBehaviors() => VerifySharedBehaviors(new GridFixture());

    [Fact]
    public void MusicGridSharedBehaviorsRetainsViewportState() => VerifyViewportState(new GridFixture());

    [Theory]
    [InlineData("PlaylistEditor")]
    [InlineData("Queue")]
    [InlineData("CompactQueue")]
    public void MusicGridSharedBehaviorsReordersOnlyInSupportedState(string host) => VerifyReorder(new GridFixture(), host);

    /// <summary>Verifies all Library grouping destinations, missing metadata and independent Queue grouping.</summary>
    [Theory]
    [InlineData(CatalogGrouping.Artist)]
    [InlineData(CatalogGrouping.Album)]
    [InlineData(CatalogGrouping.Genre)]
    [InlineData(CatalogGrouping.Year)]
    public void MusicGridSharedBehaviorsGroupsFromNavigation(CatalogGrouping grouping) => VerifyGrouping(new GridFixture(), grouping);

    /// <summary>Exercises pointer, keyboard, and clear writes together with stale reload and explicit retry.</summary>
    [Fact]
    public void MusicGridSharedBehaviorsKeepsRatingRecoveryExplicit() => VerifyRatingRecovery(new RatingFixture());

    /// <summary>Proves the shared behavior checks reject each distinct test-owned fault.</summary>
    [Theory]
    [InlineData("OwnControl")]
    [InlineData("SwapColumns")]
    [InlineData("NumberIsPosition")]
    [InlineData("BadFit")]
    [InlineData("NoWrap")]
    [InlineData("FixedMinimum")]
    [InlineData("ActivateWrongOccurrence")]
    [InlineData("ChangeStoredOrder")]
    public void SharedBehaviorsRejectsWrongFixture(string defect) =>
        Assert.ThrowsAny<XunitException>(() => VerifySharedBehaviors(new GridFixture(defect)));

    [Theory]
    [InlineData("ResetManualWidth", "manual title width")]
    [InlineData("LoseRangeRatingAccess", "rating input must remain")]
    [InlineData("LoseRangeSelection", "viewport must keep selected occurrences")]
    [InlineData("WrongRangeRatingTarget", "rating input must remain")]
    public void ViewportStateRejectsWrongFixture(string defect, string expected)
    {
        var rejection = Assert.ThrowsAny<XunitException>(() => VerifyViewportState(new GridFixture(defect)));
        Assert.Contains(expected, rejection.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("DropReorder", "apply the ordered reorder command")]
    [InlineData("GroupedReorder", "grouping must prohibit reorder")]
    public void ReorderRejectsWrongFixture(string defect, string expected)
    {
        var rejection = Assert.ThrowsAny<XunitException>(() => VerifyReorder(new GridFixture(defect), "Queue"));
        Assert.Contains(expected, rejection.Message, StringComparison.Ordinal);
    }

    /// <summary>Proves invalid grouping routes and incomplete grouping fail the same observations.</summary>
    [Theory]
    [InlineData("ToolbarGrouping", "Library grouping belongs in navigation")]
    [InlineData("MissingUnknown", "missing values under Unknown")]
    [InlineData("GroupsQueueToo", "Library grouping must leave Queue unchanged")]
    [InlineData("ViewportOnlyGrouping", "include every filtered occurrence")]
    [InlineData("IncludeExcludedRow", "missing values under Unknown")]
    [InlineData("EnumOnlyQueueGrouping", "must change visible Queue headings")]
    [InlineData("RewritePlaybackOrder", "preserve playback order")]
    [InlineData("RewriteSavedOrder", "preserve saved playlist order")]
    [InlineData("RewriteChecks", "preserve checks by occurrence")]
    public void GroupingRejectsWrongFixture(string defect, string expected)
    {
        var rejection = Assert.ThrowsAny<XunitException>(() => VerifyGrouping(new GridFixture(defect), CatalogGrouping.Genre));
        Assert.Contains(expected, rejection.Message, StringComparison.Ordinal);
    }

    /// <summary>Proves a stale proposal cannot become accepted without an explicit revision-checked retry.</summary>
    [Theory]
    [InlineData("RestoreRejectedProposal")]
    [InlineData("ImplicitRetry")]
    [InlineData("WrongRevision")]
    [InlineData("LoseAcceptedOnRestart")]
    public void RatingRecoveryRejectsWrongFixture(string defect) =>
        Assert.ThrowsAny<XunitException>(() => VerifyRatingRecovery(new RatingFixture(defect)));

    /// <summary>Checks the same geometry and action observations against each host and the required song descriptor order.</summary>
    internal static void VerifySharedBehaviors(IGridObservation source)
    {
        foreach (var host in GridHosts)
        {
            var opened = source.Open(host);
            Assert.Equal("MusicGridControl", opened.Control);
            Assert.Equal(new[] { 11, 12, 13 }, opened.Occurrences);
            if (host is "Library" or "Search" or "SavedPlaylist")
            {
                Assert.Equal(SongColumns, opened.Columns);
                Assert.Equal(new int?[] { 7, null, 7 }, opened.Numbers);
            }

            var sorted = source.SortByTitle();
            Assert.Equal(new[] { 12, 11, 13 }, sorted.Occurrences);
            if (host is "Library" or "Search" or "SavedPlaylist")
                Assert.Equal(new int?[] { null, 7, 7 }, sorted.Numbers);

            var initialMinimum = source.ResizeTitle(1, fontSize: 12, padding: 4);
            var paddedMinimum = source.ResizeTitle(1, fontSize: 12, padding: 8);
            var largerFont = source.ResizeTitle(1, fontSize: 18, padding: 8);
            Assert.True(initialMinimum > 1 && paddedMinimum > initialMinimum && largerFont > paddedMinimum);
            Assert.Equal(138, source.ResizeTitle(138, fontSize: 18, padding: 8));
            GridFitWrapAssertions.VerifyFit(source.FitTitle());
            GridFitWrapAssertions.VerifyWrap(source.ReadWrappedTitle());

            source.Select([12, 13]);
            Assert.Equal(new[] { 12, 13 }, source.SelectedOccurrences);
            Assert.Equal(13, source.Activate(13));
            Assert.Equal(new[] { 12, 13 }, source.ReadDragSelection());
            Assert.Equal(new[] { 11, 12, 13 }, source.ReadStoredOrder());
        }
    }

    internal static void VerifyViewportState(IGridObservation source)
    {
        foreach (var host in GridHosts)
        {
            var opened = source.Open(host, "Match");
            Assert.Equal(137, opened.ResultCount);
            var sorted = source.SortByTitle();
            Assert.NotEqual(opened.Result, sorted.Result);
            Assert.Equal(Enumerable.Range(1126, 12).Reverse(), sorted.Occurrences);
            var width = source.ResizeTitle(138, fontSize: 18, padding: 8);
            Assert.Equal(138, width);
            int[] selected = [1137, 1135];
            source.Select(selected);

            foreach (var start in new[] { 108, 0 })
            {
                var viewport = source.ScrollTo(start);
                var visible = Enumerable.Range(1126 - start, 12).Reverse().ToArray();
                Assert.Equal(sorted.Result, viewport.Grid.Result);
                Assert.Equal(137, viewport.Grid.ResultCount);
                Assert.Equal(visible, viewport.Grid.Occurrences);
                Assert.True(viewport.TitleWidth == width, "The manual title width must survive a range change.");
                Assert.True(viewport.Selection.SequenceEqual(selected), "The viewport must keep selected occurrences.");
                var rating = source.FocusRating(visible[0]);
                Assert.True(rating is { PointerEnabled: true, KeyboardEnabled: true } && rating.Occurrence == visible[0],
                    "Pointer and keyboard rating input must remain accessible on the exact realized occurrence.");
            }
        }
    }

    internal static void VerifyReorder(IGridObservation source, string host)
    {
        source.Open(host);
        Assert.Equal(new[] { 11, 12, 13 }, source.ReadStoredOrder());
        Assert.True(source.ReorderByDrag(13, before: 11) && source.ReadStoredOrder().SequenceEqual([13, 11, 12]) &&
            source.ReorderCommands.SequenceEqual([new ReorderGesture(13, 11)]),
            "An ungrouped editable grid must apply the ordered reorder command at the exact drop target.");

        source.SetReorderGrouping(CatalogGrouping.Artist);
        Assert.True(!source.ReorderByDrag(12, before: 13) && source.ReadStoredOrder().SequenceEqual([13, 11, 12]) &&
            source.ReorderCommands.Count == 1, "Active grouping must prohibit reorder and retain stored order.");
    }

    /// <summary>Checks complete filtered group membership, independent Queue state, and saved/playback order.</summary>
    internal static void VerifyGrouping(IGridObservation source, CatalogGrouping grouping)
    {
        source.Open("Library", "Match");
        var sorted = source.SortByTitle();
        Assert.Equal(12, source.ScrollTo(108).Grid.Occurrences.Length);
        Assert.Equal(12, source.ScrollTo(0).Grid.Occurrences.Length);
        var originalQueue = source.ReadQueueGroups();
        Assert.Empty(originalQueue.Headings);
        Assert.Equal(new[] { 13, 12, 11 }, originalQueue.DisplayOrder);
        var playback = source.ReadPlaybackOrder();
        var saved = source.ReadSavedOrder();
        var checks = source.ReadQueueChecks();

        var report = source.NavigateLibraryGroup(grouping);
        string[] expected = grouping switch
        {
            CatalogGrouping.Artist => ["North", "South", "Unknown"],
            CatalogGrouping.Album => ["A-Sides", "B-Sides", "Unknown"],
            CatalogGrouping.Genre => ["Indie", "Unknown"],
            CatalogGrouping.Year => ["2024", "Unknown"],
            _ => []
        };
        Assert.True(report.Headings.SequenceEqual(expected, StringComparer.Ordinal), "Headings must put missing values under Unknown.");
        Assert.False(report.HasLibraryGroupPicker, "Library grouping belongs in navigation.");
        Assert.Equal(grouping, report.LibraryGrouping);
        Assert.NotEqual(sorted.Result, report.Result);
        var descending = Enumerable.Range(1001, 137).Reverse().ToArray();
        var known = descending.Skip(2);
        var expectedOrder = grouping is CatalogGrouping.Genre or CatalogGrouping.Year ? known :
            known.Where(id => id % 2 != 0).Concat(known.Where(id => id % 2 == 0));
        Assert.True(report.DisplayOrder.SequenceEqual(expectedOrder.Concat(descending.Take(2))),
            "Group membership must include every filtered occurrence in display order.");
        Assert.Equal(grouping is CatalogGrouping.Genre or CatalogGrouping.Year ? new[] { 135, 2 } : new[] { 68, 67, 2 }, report.GroupSizes);
        var queueAfterLibrary = source.ReadQueueGroups();
        Assert.True(queueAfterLibrary.Grouping == CatalogGrouping.None && queueAfterLibrary.Headings.Length == 0 &&
            queueAfterLibrary.DisplayOrder.SequenceEqual(originalQueue.DisplayOrder), "Library grouping must leave Queue unchanged.");

        source.GroupQueue(CatalogGrouping.Year);
        var queue = source.ReadQueueGroups();
        Assert.True(source.ReadPlaybackOrder().SequenceEqual(playback), "Grouping must preserve playback order.");
        Assert.True(source.ReadSavedOrder().SequenceEqual(saved), "Grouping must preserve saved playlist order.");
        Assert.True(source.ReadQueueChecks().SequenceEqual(checks), "Grouping must preserve checks by occurrence.");
        Assert.Equal(CatalogGrouping.Year, queue.Grouping);
        Assert.True(queue.Headings.SequenceEqual(["2024", "Unknown"], StringComparer.Ordinal), "Queue grouping must change visible Queue headings.");
        Assert.Equal(new[] { 13, 11, 12 }, queue.DisplayOrder);
        Assert.Equal(new[] { 2, 1 }, queue.GroupSizes);
        Assert.Equal(report.DisplayOrder, source.ReadLibraryGroups().DisplayOrder);
        Assert.Equal(grouping, source.ReadLibraryGroups().LibraryGrouping);
        Assert.Equal(report.Result, source.ReadLibraryGroups().Result);
        Assert.Equal(new[] { new QueueCheck(11, true), new QueueCheck(12, true), new QueueCheck(13, false) }, checks);

        var ungrouped = source.NavigateLibraryGroup(CatalogGrouping.None);
        Assert.Empty(ungrouped.Headings);
        Assert.Equal(descending, ungrouped.DisplayOrder);
        Assert.Equal(queue.DisplayOrder, source.ReadQueueGroups().DisplayOrder);
    }

    /// <summary>Verifies exact edit requests and accepted ratings across duplicate occurrences and reopening.</summary>
    internal static void VerifyRatingRecovery(IRatingObservation source)
    {
        source.Write("Pointer", 13, 4, 12);
        Assert.Equal(new RatingWrite("Pointer", 8, 4, 12), Assert.Single(source.Writes));
        Assert.Equal(new RatingState(4, 4, 13, null), source.Read());

        source.StageCompetingRating(5);
        source.Write("Keyboard", 11, 2, 13);
        Assert.Equal(new RatingState(4, 4, 13, "stale-track-rating"), source.Read());
        source.Reload();
        Assert.Equal(2, source.Writes.Count);
        Assert.Equal(new RatingState(5, 5, 14, null), source.Read());

        source.Write("Keyboard", 11, 2, 14);
        Assert.Equal(new RatingWrite("Keyboard", 8, 2, 14), source.Writes[^1]);
        source.Reopen();
        Assert.Equal(new RatingState(2, 2, 15, null), source.Read());
        source.Write("Clear", 13, null, 15);
        source.Reopen();
        Assert.Equal(new RatingState(null, null, 16, null), source.Read());
    }

    /// <summary>Provides the measured grid and selection interactions for the later production binding.</summary>
    internal interface IGridObservation
    {
        GridView Open(string host, string? filter = null);
        GridView SortByTitle();
        GridViewport ScrollTo(int start);
        RatingTarget? FocusRating(int occurrence);
        double ResizeTitle(double width, double fontSize, double padding);
        GridFitWrapAssertions.Fit FitTitle();
        GridFitWrapAssertions.Wrapped ReadWrappedTitle();
        void Select(int[] occurrenceIds);
        IReadOnlyList<int> SelectedOccurrences { get; }
        int Activate(int occurrenceId);
        int[] ReadDragSelection();
        int[] ReadStoredOrder();
        bool ReorderByDrag(int occurrence, int before);
        void SetReorderGrouping(CatalogGrouping grouping);
        IReadOnlyList<ReorderGesture> ReorderCommands { get; }
        GroupView NavigateLibraryGroup(CatalogGrouping grouping);
        GroupView ReadLibraryGroups();
        QueueGroups ReadQueueGroups();
        void GroupQueue(CatalogGrouping grouping);
        int[] ReadSavedOrder();
        int[] ReadPlaybackOrder();
        QueueCheck[] ReadQueueChecks();
    }

    /// <summary>Provides the observable revision-bound rating operations for the later production binding.</summary>
    internal interface IRatingObservation
    {
        IReadOnlyList<RatingWrite> Writes { get; }
        RatingState Read();
        void StageCompetingRating(int rating);
        void Write(string gesture, int occurrence, int? value, long revision);
        void Reload();
        void Reopen();
    }

    internal sealed record GridView(string Control, string[] Columns, int[] Occurrences, int?[] Numbers, Guid Result, int ResultCount);
    internal sealed record GridViewport(GridView Grid, double TitleWidth, int[] Selection);
    internal sealed record RatingTarget(int Occurrence, bool PointerEnabled, bool KeyboardEnabled);
    internal sealed record ReorderGesture(int Occurrence, int Before);
    internal sealed record GroupView(string[] Headings, int[] DisplayOrder, int[] GroupSizes, bool HasLibraryGroupPicker,
        CatalogGrouping LibraryGrouping, Guid Result);
    internal sealed record QueueGroups(string[] Headings, int[] DisplayOrder, int[] GroupSizes, CatalogGrouping Grouping);
    internal sealed record QueueCheck(int Occurrence, bool IsChecked);
    internal sealed record RatingState(int? First, int? Repeated, long Revision, string? Error);
    internal sealed record RatingWrite(string Gesture, int Track, int? Value, long Revision);

    private sealed class GridFixture(string? defect = null) : IGridObservation
    {
        private static readonly Row[] Rows =
        [
            new(11, "Zulu", 7, "North", "A-Sides", "Indie", 2024),
            new(12, "Alpha", null, "South", "B-Sides", null, null),
            new(13, "Zulu", 7, "North", "A-Sides", "Indie", 2024)
        ];
        private static readonly Row[] FilteredCatalog = [.. Enumerable.Range(1, 137).Select(index => new Row(1000 + index,
            $"Match {138 - index:D3}", index, index > 135 ? null : index % 2 == 0 ? "South" : "North",
            index > 135 ? null : index % 2 == 0 ? "B-Sides" : "A-Sides",
            index <= 135 ? "Indie" : null, index <= 135 ? 2024 : null)), new(900, "Other 000", 1, "South", "B-Sides", "Rock", 2023)];

        private readonly List<int> stored = [11, 12, 13];
        private readonly List<ReorderGesture> reorders = [];
        private readonly SavedPlaylistFixture playlist = new([11, 12, 13]);
        private readonly QueueFixture queue = new([13, 12, 11], [new(11, true), new(12, true), new(13, false)]);
        private string host = "";
        private Row[] ordered = [];
        private Row[] realized = [];
        private Guid result;
        private int rangeStart;
        private double titleWidth = 91;
        private CatalogGrouping libraryGrouping;
        private CatalogGrouping reorderGrouping;

        public IReadOnlyList<int> SelectedOccurrences { get; private set; } = [];
        public IReadOnlyList<ReorderGesture> ReorderCommands => reorders;

        public GridView Open(string name, string? filter = null)
        {
            host = name;
            ordered = filter is null ? Rows : FilteredCatalog.Where(row => row.Title.StartsWith(filter, StringComparison.Ordinal)).ToArray();
            SelectedOccurrences = [];
            result = Guid.NewGuid();
            titleWidth = 91;
            return ScrollTo(0).Grid;
        }

        public GridView SortByTitle()
        {
            ordered = ordered.OrderBy(row => row.Title, StringComparer.Ordinal).ToArray();
            result = Guid.NewGuid();
            return ScrollTo(0).Grid;
        }

        public GridViewport ScrollTo(int start)
        {
            rangeStart = start;
            realized = ordered.Skip(start).Take(12).ToArray();
            if (start > 0 && defect is "ResetManualWidth")
                titleWidth = 91;
            if (start > 0 && defect is "LoseRangeSelection")
                SelectedOccurrences = [];
            return new(Project(realized), titleWidth, [.. SelectedOccurrences]);
        }

        public RatingTarget? FocusRating(int occurrence)
        {
            if (!realized.Any(row => row.Occurrence == occurrence))
                return null;
            return new(rangeStart > 0 && defect is "WrongRangeRatingTarget" ? realized[^1].Occurrence : occurrence,
                rangeStart == 0 || defect is not "LoseRangeRatingAccess", true);
        }

        public double ResizeTitle(double width, double fontSize, double padding)
        {
            titleWidth = Math.Max(width, defect is "FixedMinimum" ? 30 : Math.Ceiling(3 * fontSize + 2 * padding));
            return titleWidth;
        }

        public GridFitWrapAssertions.Fit FitTitle() => new(defect is "BadFit" ? 66 : 142, 70, 180, 66, 142, true, [56, 80], [56, 80], 0, 0);
        public GridFitWrapAssertions.Wrapped ReadWrappedTitle() => new(20, defect is "NoWrap" ? 20 : 42, 2, true);
        public void Select(int[] occurrenceIds) => SelectedOccurrences = occurrenceIds;
        public int Activate(int occurrenceId) => defect is "ActivateWrongOccurrence" ? 11 : occurrenceId;
        public int[] ReadDragSelection() => [.. SelectedOccurrences];
        public int[] ReadStoredOrder() => defect is "ChangeStoredOrder" ? [12, 11, 13] : [.. stored];

        public void SetReorderGrouping(CatalogGrouping grouping) => reorderGrouping = grouping;

        public bool ReorderByDrag(int occurrence, int before)
        {
            if (host is not ("PlaylistEditor" or "Queue" or "CompactQueue") ||
                reorderGrouping != CatalogGrouping.None && defect is not "GroupedReorder")
                return false;
            reorders.Add(new(occurrence, before));
            if (defect is not "DropReorder")
            {
                stored.Remove(occurrence);
                stored.Insert(stored.IndexOf(before), occurrence);
            }
            return true;
        }

        public GroupView NavigateLibraryGroup(CatalogGrouping grouping)
        {
            libraryGrouping = grouping;
            result = Guid.NewGuid();
            if (defect is "GroupsQueueToo")
                GroupQueue(grouping);
            if (grouping != CatalogGrouping.None && defect is "RewriteSavedOrder")
                Array.Reverse(playlist.Occurrences);
            return ReadLibraryGroups();
        }

        public GroupView ReadLibraryGroups()
        {
            if (libraryGrouping == CatalogGrouping.None)
                return new([], ordered.Select(row => row.Occurrence).ToArray(), [], defect is "ToolbarGrouping", libraryGrouping, result);

            IEnumerable<Row> candidates = defect switch
            {
                "ViewportOnlyGrouping" => realized,
                "IncludeExcludedRow" => ordered.Append(FilteredCatalog[^1]),
                _ => ordered
            };
            var groups = Groups(candidates, libraryGrouping)
                .Where(group => defect is not "MissingUnknown" || group.Key is not "Unknown").ToArray();
            return new(groups.Select(group => group.Key).ToArray(), groups.SelectMany(group => group).Select(row => row.Occurrence).ToArray(),
                groups.Select(group => group.Count()).ToArray(), defect is "ToolbarGrouping", libraryGrouping, result);
        }

        public QueueGroups ReadQueueGroups()
        {
            if (queue.Grouping == CatalogGrouping.None || defect is "EnumOnlyQueueGrouping")
                return new([], queue.Occurrences.ToArray(), [], queue.Grouping);

            var queueRows = queue.Occurrences.Select(id => Rows.Single(row => row.Occurrence == id));
            var groups = Groups(queueRows, queue.Grouping).ToArray();
            return new(groups.Select(group => group.Key).ToArray(), groups.SelectMany(group => group).Select(row => row.Occurrence).ToArray(),
                groups.Select(group => group.Count()).ToArray(), queue.Grouping);
        }

        public void GroupQueue(CatalogGrouping grouping)
        {
            queue.Grouping = grouping;
            if (defect is "RewritePlaybackOrder")
                Array.Reverse(queue.Occurrences);
            if (defect is "RewriteChecks")
                queue.Checks[^1] = queue.Checks[^1] with { IsChecked = true };
        }

        public int[] ReadSavedOrder() => playlist.Occurrences.ToArray();
        public int[] ReadPlaybackOrder() => queue.Occurrences.ToArray();
        public QueueCheck[] ReadQueueChecks() => queue.Checks.ToArray();

        private GridView Project(Row[] rows)
        {
            string[] columns = defect is "SwapColumns" ? ["Title", "#", "Length", "Rating", "Contributing artist", "Album", "Genre"] :
                ["#", "Title", "Length", "Rating", "Contributing artist", "Album", "Genre"];
            return new(defect is "OwnControl" && host is "Queue" ? "QueueGrid" : "MusicGridControl", columns,
                rows.Select(row => row.Occurrence).ToArray(),
                rows.Select((row, index) => defect is "NumberIsPosition" ? index + 1 : row.Number).ToArray(), result, ordered.Length);
        }

        private static IEnumerable<IGrouping<string, Row>> Groups(IEnumerable<Row> rows, CatalogGrouping grouping) =>
            rows.GroupBy(row => GroupKey(row, grouping), StringComparer.Ordinal)
                .OrderBy(group => group.Key is "Unknown")
                .ThenBy(group => group.Key, StringComparer.Ordinal);

        private static string GroupKey(Row row, CatalogGrouping grouping) => grouping switch
        {
            CatalogGrouping.Artist => row.Artist ?? "Unknown",
            CatalogGrouping.Album => row.Album ?? "Unknown",
            CatalogGrouping.Genre => row.Genre ?? "Unknown",
            CatalogGrouping.Year => row.Year?.ToString(CultureInfo.InvariantCulture) ?? "Unknown",
            _ => string.Empty
        };
    }

    private sealed record Row(int Occurrence, string Title, int? Number, string? Artist, string? Album, string? Genre, int? Year);
    private sealed record SavedPlaylistFixture(int[] Occurrences);

    private sealed class QueueFixture(int[] occurrences, QueueCheck[] checks)
    {
        public int[] Occurrences { get; } = occurrences;
        public QueueCheck[] Checks { get; } = checks;
        public CatalogGrouping Grouping { get; set; }
    }

    private sealed class RatingFixture(string? defect = null) : IRatingObservation
    {
        private readonly List<RatingWrite> writes = [];
        private long durableRevision = 12;
        private long visibleRevision = 12;
        private int? accepted;
        private int? visible;
        private int? rejectedProposal;
        private string? error;

        public IReadOnlyList<RatingWrite> Writes => writes;
        public RatingState Read() => new(visible, visible, visibleRevision, error);

        public void StageCompetingRating(int rating)
        {
            accepted = rating;
            durableRevision++;
        }

        public void Write(string gesture, int occurrence, int? value, long revision)
        {
            writes.Add(new(gesture, occurrence is 11 or 13 ? 8 : 9, value, defect is "WrongRevision" && writes.Count == 2 ? revision - 1 : revision));
            if (revision != durableRevision)
            {
                rejectedProposal = value;
                error = "stale-track-rating";
                return;
            }

            accepted = value;
            durableRevision++;
            Reload();
        }

        public void Reload()
        {
            if (defect is "ImplicitRetry" && error is not null)
                writes.Add(new("Keyboard", 8, rejectedProposal, durableRevision));
            visible = defect is "RestoreRejectedProposal" && error is not null ? rejectedProposal : accepted;
            visibleRevision = durableRevision;
            error = null;
        }

        public void Reopen()
        {
            if (defect is "LoseAcceptedOnRestart")
                accepted = null;
            Reload();
        }
    }
}
