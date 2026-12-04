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

    /// <summary>Proves invalid grouping routes and incomplete grouping fail the same observations.</summary>
    [Theory]
    [InlineData("ToolbarGrouping")]
    [InlineData("MissingUnknown")]
    [InlineData("GroupsQueueToo")]
    public void GroupingRejectsWrongFixture(string defect) =>
        Assert.ThrowsAny<XunitException>(() => VerifyGrouping(new GridFixture(defect), CatalogGrouping.Genre));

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

    /// <summary>Checks represented group membership, independent Queue state, and the original saved/playback order.</summary>
    internal static void VerifyGrouping(IGridObservation source, CatalogGrouping grouping)
    {
        var report = source.NavigateLibraryGroup(grouping);
        string[] expected = grouping switch
        {
            CatalogGrouping.Artist => ["North", "South"],
            CatalogGrouping.Album => ["A-Sides", "B-Sides"],
            CatalogGrouping.Genre => ["Indie", "Unknown"],
            CatalogGrouping.Year => ["2024", "Unknown"],
            _ => []
        };
        Assert.Equal(expected, report.Headings);
        Assert.False(report.HasLibraryGroupPicker);
        Assert.Equal(grouping, report.LibraryGrouping);
        Assert.Equal(CatalogGrouping.None, report.QueueGrouping);
        Assert.Equal(new[] { 11, 13, 12 }, report.DisplayOrder);
        Assert.Equal(new[] { 11, 12, 13 }, report.SavedOrder);
        Assert.Equal(new[] { 13, 12, 11 }, report.PlaybackOrder);
        Assert.Equal(new[] { 11, 13 }, report.CheckedOccurrences);
        var queue = source.GroupQueue(CatalogGrouping.Year);
        Assert.Equal(CatalogGrouping.Year, queue.QueueGrouping);
        Assert.Equal(grouping, queue.LibraryGrouping);
        Assert.Equal(report.PlaybackOrder, queue.PlaybackOrder);
        Assert.Equal(report.CheckedOccurrences, queue.CheckedOccurrences);
        Assert.Empty(source.NavigateLibraryGroup(CatalogGrouping.None).Headings);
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
        GridView Open(string host);
        GridView SortByTitle();
        double ResizeTitle(double width, double fontSize, double padding);
        GridFitWrapAssertions.Fit FitTitle();
        GridFitWrapAssertions.Wrapped ReadWrappedTitle();
        void Select(int[] occurrenceIds);
        IReadOnlyList<int> SelectedOccurrences { get; }
        int Activate(int occurrenceId);
        int[] ReadDragSelection();
        int[] ReadStoredOrder();
        GroupView NavigateLibraryGroup(CatalogGrouping grouping);
        GroupView GroupQueue(CatalogGrouping grouping);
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

    internal sealed record GridView(string Control, string[] Columns, int[] Occurrences, int?[] Numbers);
    internal sealed record GroupView(string[] Headings, int[] DisplayOrder, bool HasLibraryGroupPicker, CatalogGrouping LibraryGrouping,
        CatalogGrouping QueueGrouping, int[] SavedOrder, int[] PlaybackOrder, int[] CheckedOccurrences);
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
        private string host = "";
        private CatalogGrouping libraryGrouping;
        private CatalogGrouping queueGrouping;

        public IReadOnlyList<int> SelectedOccurrences { get; private set; } = [];

        public GridView Open(string name)
        {
            host = name;
            SelectedOccurrences = [];
            return Project(Rows);
        }

        public GridView SortByTitle() => Project(Rows.OrderBy(row => row.Title, StringComparer.Ordinal));

        public double ResizeTitle(double width, double fontSize, double padding) =>
            Math.Max(width, defect is "FixedMinimum" ? 30 : Math.Ceiling(3 * fontSize + 2 * padding));

        public GridFitWrapAssertions.Fit FitTitle() => new(defect is "BadFit" ? 66 : 142, 70, 180, 66, 142, true, [56, 80], [56, 80], 0, 0);
        public GridFitWrapAssertions.Wrapped ReadWrappedTitle() => new(20, defect is "NoWrap" ? 20 : 42, 2, true);
        public void Select(int[] occurrenceIds) => SelectedOccurrences = occurrenceIds;
        public int Activate(int occurrenceId) => defect is "ActivateWrongOccurrence" ? 11 : occurrenceId;
        public int[] ReadDragSelection() => [.. SelectedOccurrences];
        public int[] ReadStoredOrder() => defect is "ChangeStoredOrder" ? [12, 11, 13] : [11, 12, 13];

        public GroupView NavigateLibraryGroup(CatalogGrouping grouping)
        {
            libraryGrouping = grouping;
            if (defect is "GroupsQueueToo")
                queueGrouping = grouping;
            return Groups();
        }

        public GroupView GroupQueue(CatalogGrouping grouping)
        {
            queueGrouping = grouping;
            return Groups();
        }

        private GridView Project(IEnumerable<Row> rows)
        {
            var ordered = rows.ToArray();
            string[] columns = defect is "SwapColumns" ? ["Title", "#", "Length", "Rating", "Contributing artist", "Album", "Genre"] :
                ["#", "Title", "Length", "Rating", "Contributing artist", "Album", "Genre"];
            return new(defect is "OwnControl" && host is "Queue" ? "QueueGrid" : "MusicGridControl", columns,
                ordered.Select(row => row.Occurrence).ToArray(),
                ordered.Select((row, index) => defect is "NumberIsPosition" ? index + 1 : row.Number).ToArray());
        }

        private GroupView Groups()
        {
            var groups = Rows.GroupBy(GroupKey, StringComparer.Ordinal)
                .OrderBy(group => group.Key is "Unknown")
                .ThenBy(group => group.Key, StringComparer.Ordinal)
                .ToArray();
            string[] headings = libraryGrouping == CatalogGrouping.None ? [] :
                groups.Where(group => defect is not "MissingUnknown" || group.Key is not "Unknown").Select(group => group.Key).ToArray();
            var order = groups.SelectMany(group => group).Select(row => row.Occurrence).ToArray();
            return new(headings, order,
                defect is "ToolbarGrouping", libraryGrouping, queueGrouping, [11, 12, 13], [13, 12, 11], [11, 13]);
        }

        private string GroupKey(Row row) => libraryGrouping switch
        {
            CatalogGrouping.Artist => row.Artist,
            CatalogGrouping.Album => row.Album,
            CatalogGrouping.Genre => row.Genre ?? "Unknown",
            CatalogGrouping.Year => row.Year?.ToString(CultureInfo.InvariantCulture) ?? "Unknown",
            _ => string.Empty
        };
    }

    private sealed record Row(int Occurrence, string Title, int? Number, string Artist, string Album, string? Genre, int? Year);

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
