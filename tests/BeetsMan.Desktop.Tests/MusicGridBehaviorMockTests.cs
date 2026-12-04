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
    /// <remarks>2026-12-04: Verify the shared control and distinguish sort, resize, activation, and drag for FR-MUSICGRID-001#ac-shared-control.</remarks>
    [Fact]
    public void MusicGridSharedBehaviors() => VerifySharedBehaviors(new GridFixture());

    /// <summary>Moves the same filtered result between ranges and exercises rating gestures on realized rows.</summary>
    /// <remarks>2026-12-04: Preserve width, exact selection, and pointer and keyboard rating for FR-MUSICGRID-001#ac-shared-control.</remarks>
    [Fact]
    public void MusicGridSharedBehaviorsRetainsViewportState() => VerifyViewportState(new GridFixture());

    /// <summary>Fits independently measured headings and unrealized titles, then wraps the complete visible title.</summary>
    /// <remarks>2026-12-04: Exercise divider gestures, width limits, and row layout for FR-MUSICGRID-001#ac-shared-control.</remarks>
    [Theory]
    [InlineData("LongestValue")]
    [InlineData("WiderHeading")]
    [InlineData("MaximumWidth")]
    public void MusicGridSharedBehaviorsFitsAndWraps(string scenario) => VerifyColumnGeometry(new ColumnGeometryFixture(), scenario);

    /// <summary>Exercises a drag reorder and the same gesture while grouping disables it.</summary>
    /// <remarks>2026-12-04: Verify supported occurrence reorder and underlying order for FR-MUSICGRID-001#ac-shared-control.</remarks>
    [Theory]
    [InlineData("PlaylistEditor")]
    [InlineData("Queue")]
    [InlineData("CompactQueue")]
    public void MusicGridSharedBehaviorsReordersOnlyInSupportedState(string host) => VerifyReorder(new GridFixture(), host);

    /// <summary>Verifies all Library grouping destinations, missing metadata and independent Queue grouping.</summary>
    /// <remarks>2026-12-04: Retain complete filtered membership and repeated Queue occurrence identity for FR-MUSICGRID-001#ac-library-navigation-grouping.</remarks>
    [Theory]
    [InlineData(CatalogGrouping.Artist)]
    [InlineData(CatalogGrouping.Album)]
    [InlineData(CatalogGrouping.Genre)]
    [InlineData(CatalogGrouping.Year)]
    public void MusicGridSharedBehaviorsGroupsFromNavigation(CatalogGrouping grouping) => VerifyGrouping(new GridFixture(), grouping);

    /// <summary>Exercises pointer, keyboard, and clear writes together with stale reload and explicit retry.</summary>
    /// <remarks>2026-12-04: Observe duplicate rows and independent favorite and media owners for FR-MUSICGRID-001#ac-rating.</remarks>
    [Fact]
    public void MusicGridSharedBehaviorsKeepsRatingRecoveryExplicit() => VerifyRatingRecovery(new RatingFixture());

    /// <summary>Proves the shared behavior checks reject each distinct test-owned fault.</summary>
    /// <remarks>2026-12-04: Verify the shared-action negative controls for TEST-MUSICGRID-001.</remarks>
    [Theory]
    [InlineData("OwnControl")]
    [InlineData("SwapColumns")]
    [InlineData("NumberIsPosition")]
    [InlineData("FixedMinimum")]
    [InlineData("ActivateWrongOccurrence")]
    [InlineData("ChangeStoredOrder")]
    [InlineData("MissingSortCommand")]
    [InlineData("MissingResizeEffect")]
    [InlineData("MissingActivationCommand")]
    [InlineData("DragNeverBegins")]
    public void SharedBehaviorsRejectsWrongFixture(string defect) =>
        Assert.ThrowsAny<XunitException>(() => VerifySharedBehaviors(new GridFixture(defect)));

    /// <summary>Rejects incorrect measurement, divider side effects, clipping, or unchanged row geometry.</summary>
    /// <remarks>2026-12-04: Match actual wrong-fit and wrong-wrap effects to their expected TEST-MUSICGRID-001 assertions.</remarks>
    [Theory]
    [InlineData("FitRealizedOnly", "LongestValue", "Fit must measure the heading and offscreen title")]
    [InlineData("FitIgnoresHeading", "WiderHeading", "Fit must measure the heading and offscreen title")]
    [InlineData("FitIgnoresMaximum", "MaximumWidth", "Fit must measure the heading and offscreen title")]
    [InlineData("FitChangesNeighbor", "LongestValue", "Fit must preserve neighboring widths")]
    [InlineData("FitTriggersSort", "LongestValue", "Fit must not sort or activate a row")]
    [InlineData("FitActivatesRow", "LongestValue", "Fit must not sort or activate a row")]
    [InlineData("WrapClipsText", "LongestValue", "Wrapped layout must retain the complete title")]
    [InlineData("NoRowGrowth", "LongestValue", "wrapped cell must increase its row height")]
    public void ColumnGeometryRejectsWrongFixture(string defect, string scenario, string expected)
    {
        var rejection = Assert.ThrowsAny<XunitException>(() => VerifyColumnGeometry(new ColumnGeometryFixture(defect), scenario));
        Assert.Contains(expected, rejection.Message, StringComparison.Ordinal);
    }

    /// <summary>Rejects lost width, wrong occurrence context, or missing rating commands after scrolling.</summary>
    /// <remarks>2026-12-04: Pin the TEST-MUSICGRID-001 controls for viewport state and both rating gestures.</remarks>
    [Theory]
    [InlineData("ResetManualWidth", "manual title width")]
    [InlineData("LoseRangeRatingAccess", "rating input must remain")]
    [InlineData("LoseRangeSelection", "viewport must keep selected occurrences")]
    [InlineData("WrongRangeRatingTarget", "rating input must remain")]
    [InlineData("IgnorePointerRating", "Pointer and keyboard gestures must each dispatch")]
    [InlineData("ApplyRatingToPreviousRow", "Pointer and keyboard gestures must each dispatch")]
    public void ViewportStateRejectsWrongFixture(string defect, string expected)
    {
        var rejection = Assert.ThrowsAny<XunitException>(() => VerifyViewportState(new GridFixture(defect)));
        Assert.Contains(expected, rejection.Message, StringComparison.Ordinal);
    }

    /// <summary>Rejects a missing ungrouped reorder or a reorder while groups are active.</summary>
    /// <remarks>2026-12-04: Demonstrate both sides of the supported reorder contract for TEST-MUSICGRID-001.</remarks>
    [Theory]
    [InlineData("DropReorder", "apply the ordered reorder command")]
    [InlineData("GroupedReorder", "grouping must prohibit reorder")]
    public void ReorderRejectsWrongFixture(string defect, string expected)
    {
        var rejection = Assert.ThrowsAny<XunitException>(() => VerifyReorder(new GridFixture(defect), "Queue"));
        Assert.Contains(expected, rejection.Message, StringComparison.Ordinal);
    }

    /// <summary>Proves invalid grouping routes and incomplete grouping fail the same observations.</summary>
    /// <remarks>2026-12-04: Verify partial groups, foreign filtered rows, and collapsed Queue occurrences are rejected by TEST-MUSICGRID-001.</remarks>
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
    [InlineData("CopyCheckAcrossOccurrences", "preserve checks by occurrence")]
    [InlineData("DeduplicateQueueTracks", "display both occurrences")]
    public void GroupingRejectsWrongFixture(string defect, string expected)
    {
        var rejection = Assert.ThrowsAny<XunitException>(() => VerifyGrouping(new GridFixture(defect), CatalogGrouping.Genre));
        Assert.Contains(expected, rejection.Message, StringComparison.Ordinal);
    }

    /// <summary>Rejects a grid that labels a different metadata field's groups as the selected destination.</summary>
    /// <remarks>2026-12-04: Discriminate field-specific membership for FR-MUSICGRID-001#ac-library-navigation-grouping.</remarks>
    [Theory]
    [InlineData("UseArtistPartitionForAlbum", CatalogGrouping.Album)]
    [InlineData("UseGenrePartitionForYear", CatalogGrouping.Year)]
    public void GroupingPartitionRejectsWrongFixture(string defect, CatalogGrouping grouping)
    {
        var failure = Assert.ThrowsAny<XunitException>(() => VerifyGrouping(new GridFixture(defect), grouping));
        Assert.Contains("include every filtered occurrence", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>Proves a stale proposal cannot become accepted without an explicit revision-checked retry.</summary>
    /// <remarks>2026-12-04: Verify stale and retry negative controls for TEST-MUSICGRID-001.</remarks>
    [Theory]
    [InlineData("RestoreRejectedProposal", "Update both occurrences of the rated recording")]
    [InlineData("ImplicitRetry", "Reload must retain the exact ledger without submitting another request")]
    [InlineData("WrongRevision", "stale rating command must still address the intended track")]
    [InlineData("LoseAcceptedOnRestart", "Update both occurrences of the rated recording")]
    [InlineData("ImplicitReopenWrite", "Reopen must retain the exact ledger without submitting another request")]
    [InlineData("ClearAnotherTrack", "Clear must target the selected occurrence and send a null rating")]
    public void RatingRecoveryRejectsWrongFixture(string defect, string expected)
    {
        var failure = Assert.ThrowsAny<XunitException>(() => VerifyRatingRecovery(new RatingFixture(defect)));
        Assert.Contains(expected, failure.Message, StringComparison.Ordinal);
    }

    /// <summary>Rejects an isolated rating update that writes through another owner or misses a repeated row.</summary>
    /// <remarks>2026-12-04: Verify negative controls for rating identity, persistence, favorites, and untouched audio under TEST-MUSICGRID-001.</remarks>
    [Theory]
    [InlineData("LeaveDuplicateStale", "Update both occurrences of the rated recording")]
    [InlineData("UpdateUnrelatedTrack", "underlying unrelated track")]
    [InlineData("RateEveryVisibleTrack", "unrelated visible row")]
    [InlineData("StaleCommandTargetsAnotherTrack", "stale rating command must still address the intended track")]
    [InlineData("LinkFavoriteToRating", "preserve independent favorites")]
    [InlineData("WriteAudioDuringRating", "preserve the original audio bytes")]
    public void RatingIsolationRejectsWrongFixture(string defect, string expected)
    {
        var failure = Assert.ThrowsAny<XunitException>(() => VerifyRatingRecovery(new RatingFixture(defect)));
        Assert.Contains(expected, failure.Message, StringComparison.Ordinal);
    }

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

            source.Select([12, 13]);
            Assert.Equal(new[] { 12, 13 }, source.SelectedOccurrences);
            Assert.Equal(13, source.Activate(13));
            source.BeginSelectionDrag();
            Assert.Equal(new[] { 12, 13 }, source.ReadDragSelection());
            Assert.Equal(new[] { 11, 12, 13 }, source.ReadStoredOrder());
            Assert.Equal(CatalogSortKey.Title, Assert.Single(source.TitleSorts));
            Assert.Equal(new[] { initialMinimum, paddedMinimum, largerFont, 138 }, source.TitleResizes);
            Assert.Equal(new RowActivation(13, 8), Assert.Single(source.Activations));
            Assert.Empty(source.RatingGestures);
        }
    }

    internal static void VerifyColumnGeometry(IColumnGeometryObservation source, string scenario)
    {
        const int longTitleOffset = 18;
        var header = scenario is "WiderHeading" ? "The full recording title" : "Title";
        const string wrapTitle = "A long visible title";
        var longTitle = scenario is "MaximumWidth" ? new string('X', 75) : "Longest offscreen title";
        var titles = Enumerable.Repeat("Short", 24).ToArray();
        titles[1] = wrapTitle;
        titles[longTitleOffset] = longTitle;

        foreach (var host in GridHosts)
        {
            source.Open(host, header, titles);
            var before = source.ReadTitleGeometry();
            var visible = source.VisibleOffsets;
            Assert.Contains(1, visible);
            Assert.DoesNotContain(longTitleOffset, visible);
            var headerWidth = source.MeasureNaturalWidth(header);
            var longest = source.MeasureNaturalWidth(longTitle);
            var actionsBefore = source.ReadActions();
            source.DoubleClickTitleDivider();
            var fitted = source.ReadTitleGeometry();
            var actionsAfter = source.ReadActions();
            var observation = new GridFitWrapAssertions.Fit(fitted.Width, fitted.Minimum, fitted.Maximum,
                headerWidth, longest, !visible.Contains(longTitleOffset), before.NeighborWidths, fitted.NeighborWidths,
                actionsAfter.Sorts - actionsBefore.Sorts, actionsAfter.Activations - actionsBefore.Activations);
            var expected = Math.Clamp(Math.Max(headerWidth, longest), before.Minimum, before.Maximum);
            Assert.True(Math.Abs(fitted.Width - expected) <= 2 && source.MeasuredForFit.Contains(header, StringComparer.Ordinal) &&
                source.MeasuredForFit.Contains(longTitle, StringComparer.Ordinal), "Fit must measure the heading and offscreen title within effective limits.");
            Assert.True(before.NeighborWidths.SequenceEqual(fitted.NeighborWidths), "Fit must preserve neighboring widths.");
            Assert.True(actionsBefore.Sorts == actionsAfter.Sorts && actionsBefore.Activations == actionsAfter.Activations,
                "Fit must not sort or activate a row.");
            Assert.Equal(actionsBefore with { Fits = actionsBefore.Fits + 1 }, actionsAfter);
            GridFitWrapAssertions.VerifyFit(observation);

            source.DragTitleDivider(before.Minimum);
            Assert.Equal(before.Minimum, source.ReadTitleGeometry().Width);
            Assert.Equal(actionsAfter with { Resizes = actionsAfter.Resizes + 1 }, source.ReadActions());
            var shortCell = source.ReadTitleCell(0);
            var wrapped = source.ReadTitleCell(1);
            var fullText = string.Equals(wrapTitle, string.Concat(wrapped.Lines), StringComparison.Ordinal);
            Assert.True(fullText, "Wrapped layout must retain the complete title.");
            Assert.True(wrapped.Lines.Length > 1 && wrapped.RowHeight > shortCell.RowHeight + 5,
                "A wrapped cell must increase its row height.");
            GridFitWrapAssertions.VerifyWrap(new(shortCell.RowHeight, wrapped.RowHeight, wrapped.Lines.Length, fullText));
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
            Assert.Equal(1137, source.FocusRating(1137)?.Occurrence);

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
                var priorCount = source.RatingGestures.Count;
                source.ClickRatingStar(visible[0], 4);
                source.PressRatingKey(5);
                RatingGesture[] expected = [new("Pointer", visible[0], visible[0], 4), new("Keyboard", visible[0], visible[0], 5)];
                Assert.True(source.RatingGestures.Skip(priorCount).SequenceEqual(expected),
                    "Pointer and keyboard gestures must each dispatch the rating for that exact realized recording.");
                Assert.Single(source.TitleSorts);
                Assert.Empty(source.Activations);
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
        var expected = ExpectedLibraryGroups(grouping);
        Assert.True(report.Headings.SequenceEqual(expected.Select(group => group.Heading), StringComparer.Ordinal),
            "Headings must put missing values under Unknown.");
        Assert.False(report.HasLibraryGroupPicker, "Library grouping belongs in navigation.");
        Assert.Equal(grouping, report.LibraryGrouping);
        Assert.NotEqual(sorted.Result, report.Result);
        var descending = Enumerable.Range(1001, 137).Reverse().ToArray();
        Assert.True(report.DisplayOrder.SequenceEqual(expected.SelectMany(group => group.Occurrences)),
            "Group membership must include every filtered occurrence in display order.");
        Assert.Equal(expected.Select(group => group.Occurrences.Length), report.GroupSizes);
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
        Assert.True(queue.DisplayOrder.SequenceEqual([13, 11, 12]), "Queue grouping must display both occurrences of the same recording.");
        Assert.Equal(new[] { 2, 1 }, queue.GroupSizes);
        Assert.Equal(report.DisplayOrder, source.ReadLibraryGroups().DisplayOrder);
        Assert.Equal(grouping, source.ReadLibraryGroups().LibraryGrouping);
        Assert.Equal(report.Result, source.ReadLibraryGroups().Result);
        Assert.Equal(new[] { new QueueCheck(11, 8, true), new QueueCheck(12, 9, true), new QueueCheck(13, 8, false) }, checks);

        var ungrouped = source.NavigateLibraryGroup(CatalogGrouping.None);
        Assert.Empty(ungrouped.Headings);
        Assert.Equal(descending, ungrouped.DisplayOrder);
        Assert.Equal(queue.DisplayOrder, source.ReadQueueGroups().DisplayOrder);
    }

    private static (string Heading, int[] Occurrences)[] ExpectedLibraryGroups(CatalogGrouping grouping)
    {
        static int[] Descending(int start, int count, params int[] omitted) => Enumerable.Range(start, count).Except(omitted).Reverse().ToArray();
        return grouping switch
        {
            CatalogGrouping.Artist => [("North", Enumerable.Range(0, 68).Select(i => 1135 - i * 2).ToArray()),
                ("South", Enumerable.Range(0, 67).Select(i => 1134 - i * 2).ToArray()), ("Unknown", [1137, 1136])],
            CatalogGrouping.Album => [("A-Sides", Descending(1001, 64, 1025)), ("B-Sides", Descending(1065, 73, 1100)), ("Unknown", [1100, 1025])],
            CatalogGrouping.Genre => [("Indie", Enumerable.Range(1, 45).Except([30]).Reverse().Select(i => 1000 + 3 * i).ToArray()),
                ("Jazz", Enumerable.Range(1001, 136).Where(id => (id - 1000) % 3 != 0).Reverse().ToArray()), ("Unknown", [1137, 1090])],
            CatalogGrouping.Year => [("2023", Descending(1001, 31, 1012)), ("2024", Descending(1032, 106, 1064)), ("Unknown", [1064, 1012])],
            _ => throw new ArgumentOutOfRangeException(nameof(grouping))
        };
    }

    /// <summary>Verifies exact edit requests and accepted ratings across duplicate occurrences and reopening.</summary>
    internal static void VerifyRatingRecovery(IRatingObservation source)
    {
        var unrelated = source.ReadUnrelatedTrack();
        Assert.Equal(new OtherTrackRating(9, 3, 6), unrelated);
        var audio = source.ReadAudioBytes();
        var favorites = source.ReadFavorites();
        Assert.Equal(new[] { new FavoriteState(8, false), new FavoriteState(9, true) }, favorites);
        RatingWrite[] ledger = [new("Pointer", 13, 8, 4, 12), new("Keyboard", 11, 8, 2, 13),
            new("Keyboard", 11, 8, 2, 14), new("Clear", 13, 8, null, 15)];

        Assert.Empty(source.Writes);
        CheckState(null, 12);
        source.Write("Pointer", 13, 4, 12);
        Assert.Equal(ledger.Take(1), source.Writes);
        CheckState(4, 13);

        source.StageCompetingRating(5);
        source.Write("Keyboard", 11, 2, 13);
        Assert.True(source.Writes.SequenceEqual(ledger.Take(2)),
            "A stale rating command must still address the intended track and revision.");
        CheckState(4, 13, "stale-track-rating");
        source.Reload();
        Assert.True(source.Writes.SequenceEqual(ledger.Take(2)), "Reload must retain the exact ledger without submitting another request.");
        CheckState(5, 14);

        source.Write("Keyboard", 11, 2, 14);
        Assert.Equal(ledger.Take(3), source.Writes);
        CheckState(2, 15);
        source.Reopen();
        Assert.True(source.Writes.SequenceEqual(ledger.Take(3)), "Reopen must retain the exact ledger without submitting another request.");
        CheckState(2, 15);
        source.Write("Clear", 13, null, 15);
        Assert.True(source.Writes.SequenceEqual(ledger), "Clear must target the selected occurrence and send a null rating at the latest revision.");
        CheckState(null, 16);
        source.Reopen();
        Assert.True(source.Writes.SequenceEqual(ledger), "Reopen must retain the exact ledger without submitting another request.");
        CheckState(null, 16);

        void CheckState(int? rating, long revision, string? feedback = null)
        {
            var projection = source.Read();
            var unaffected = new VisibleRating(12, 9, unrelated.Value, unrelated.Revision);
            Assert.Equal(feedback, projection.Feedback);
            Assert.True(source.ReadUnrelatedTrack() == unrelated, "The underlying unrelated track must retain its own value and revision.");
            Assert.True(projection.Rows.Contains(unaffected), "The unrelated visible row must retain its displayed rating and identity.");
            Assert.True(projection.Rows.SequenceEqual([new VisibleRating(11, 8, rating, revision), unaffected, new VisibleRating(13, 8, rating, revision)]),
                "Update both occurrences of the rated recording and keep all three projected identities.");
            Assert.True(source.ReadFavorites().SequenceEqual(favorites) && source.FavoriteWrites.Count == 0,
                "Rating edits must preserve independent favorites without attempting a favorite write.");
            Assert.True(source.ReadAudioBytes().SequenceEqual(audio) && source.AudioWriteLengths.Count == 0,
                "Rating edits must preserve the original audio bytes without attempting a media write.");
        }
    }

    /// <summary>Provides the measured grid and selection interactions for the later production binding.</summary>
    internal interface IGridObservation
    {
        GridView Open(string host, string? filter = null);
        GridView SortByTitle();
        GridViewport ScrollTo(int start);
        RatingTarget? FocusRating(int occurrence);
        void ClickRatingStar(int occurrence, int stars);
        void PressRatingKey(int stars);
        double ResizeTitle(double width, double fontSize, double padding);
        void Select(int[] occurrenceIds);
        IReadOnlyList<int> SelectedOccurrences { get; }
        int Activate(int occurrenceId);
        void BeginSelectionDrag();
        int[] ReadDragSelection();
        int[] ReadStoredOrder();
        IReadOnlyList<CatalogSortKey> TitleSorts { get; }
        IReadOnlyList<double> TitleResizes { get; }
        IReadOnlyList<RowActivation> Activations { get; }
        IReadOnlyList<RatingGesture> RatingGestures { get; }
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

    internal interface IColumnGeometryObservation
    {
        void Open(string host, string header, string[] titles);
        IReadOnlyList<int> VisibleOffsets { get; }
        IReadOnlyList<string> MeasuredForFit { get; }
        double MeasureNaturalWidth(string text);
        ColumnGeometry ReadTitleGeometry();
        GridActions ReadActions();
        void DoubleClickTitleDivider();
        void DragTitleDivider(double width);
        TitleCell ReadTitleCell(int offset);
    }

    /// <summary>Provides the observable revision-bound rating operations for the later production binding.</summary>
    internal interface IRatingObservation
    {
        IReadOnlyList<RatingWrite> Writes { get; }
        RatingState Read();
        OtherTrackRating ReadUnrelatedTrack();
        FavoriteState[] ReadFavorites();
        byte[] ReadAudioBytes();
        IReadOnlyList<FavoriteState> FavoriteWrites { get; }
        IReadOnlyList<int> AudioWriteLengths { get; }
        void StageCompetingRating(int rating);
        void Write(string gesture, int occurrence, int? value, long revision);
        void Reload();
        void Reopen();
    }

    internal sealed record GridView(string Control, string[] Columns, int[] Occurrences, int?[] Numbers, Guid Result, int ResultCount);
    internal sealed record GridViewport(GridView Grid, double TitleWidth, int[] Selection);
    internal sealed record RatingTarget(int Occurrence, bool PointerEnabled, bool KeyboardEnabled);
    internal sealed record RowActivation(int Occurrence, int CatalogTrack);
    internal sealed record RatingGesture(string Input, int Occurrence, int CatalogTrack, int Stars);
    internal sealed record ColumnGeometry(double Width, double Minimum, double Maximum, double[] NeighborWidths);
    internal sealed record GridActions(int Sorts, int Activations, int Fits, int Resizes);
    internal sealed record TitleCell(string[] Lines, double RowHeight);
    internal sealed record ReorderGesture(int Occurrence, int Before);
    internal sealed record GroupView(string[] Headings, int[] DisplayOrder, int[] GroupSizes, bool HasLibraryGroupPicker,
        CatalogGrouping LibraryGrouping, Guid Result);
    internal sealed record QueueGroups(string[] Headings, int[] DisplayOrder, int[] GroupSizes, CatalogGrouping Grouping);
    internal sealed record QueueCheck(int Occurrence, int CatalogTrack, bool IsChecked);
    internal sealed record RatingState(VisibleRating[] Rows, string? Feedback);
    internal sealed record VisibleRating(int Occurrence, int Track, int? Value, long Revision);
    internal sealed record RatingWrite(string Gesture, int Occurrence, int Track, int? Value, long Revision);
    internal sealed record OtherTrackRating(int Track, int? Value, long Revision);
    internal sealed record FavoriteState(int Track, bool Favorite);

    private sealed class GridFixture(string? defect = null) : IGridObservation
    {
        private static readonly Row[] Rows =
        [
            new(11, "Zulu", 7, "North", "A-Sides", "Indie", 2024, 8),
            new(12, "Alpha", null, "South", "B-Sides", null, null, 9),
            new(13, "Zulu", 7, "North", "A-Sides", "Indie", 2024, 8)
        ];
        private static readonly Row[] FilteredCatalog = [.. Enumerable.Range(1, 137).Select(index => new Row(1000 + index,
            $"Match {138 - index:D3}", index, index > 135 ? null : index % 2 == 0 ? "South" : "North",
            index is 25 or 100 ? null : index <= 64 ? "A-Sides" : "B-Sides",
            index is 90 or 137 ? null : index % 3 == 0 ? "Indie" : "Jazz",
            index is 12 or 64 ? null : index <= 31 ? 2023 : 2024)), new(900, "Other 000", 1, "South", "B-Sides", "Rock", 2023)];

        private readonly List<int> stored = [11, 12, 13];
        private readonly List<ReorderGesture> reorders = [];
        private readonly GridActionProbe commands = new();
        private readonly SavedPlaylistFixture playlist = new([11, 12, 13]);
        private readonly QueueFixture queue = new([13, 12, 11], [new(11, 8, true), new(12, 9, true), new(13, 8, false)]);
        private string host = "";
        private Row[] ordered = [];
        private Row[] realized = [];
        private Guid result;
        private int rangeStart;
        private int? ratingFocus;
        private int? priorRatingFocus;
        private double titleWidth = 91;
        private CatalogGrouping libraryGrouping;
        private CatalogGrouping reorderGrouping;

        public IReadOnlyList<int> SelectedOccurrences { get; private set; } = [];
        public IReadOnlyList<ReorderGesture> ReorderCommands => reorders;
        public IReadOnlyList<CatalogSortKey> TitleSorts => commands.Sorts;
        public IReadOnlyList<double> TitleResizes => commands.Resizes;
        public IReadOnlyList<RowActivation> Activations => commands.Activations;
        public IReadOnlyList<RatingGesture> RatingGestures => commands.Ratings;

        public GridView Open(string name, string? filter = null)
        {
            host = name;
            ordered = filter is null ? Rows : FilteredCatalog.Where(row => row.Title.StartsWith(filter, StringComparison.Ordinal)).ToArray();
            SelectedOccurrences = [];
            ratingFocus = null;
            priorRatingFocus = null;
            commands.Clear();
            stored.Clear();
            stored.AddRange(Rows.Select(row => row.Occurrence));
            result = Guid.NewGuid();
            titleWidth = 91;
            return ScrollTo(0).Grid;
        }

        public GridView SortByTitle()
        {
            ordered = ordered.OrderBy(row => row.Title, StringComparer.Ordinal).ToArray();
            if (defect is not "MissingSortCommand")
                commands.Sorts.Add(CatalogSortKey.Title);
            if (defect is "ChangeStoredOrder")
            {
                stored.Clear();
                stored.AddRange(ordered.Select(row => row.Occurrence));
            }
            result = Guid.NewGuid();
            return ScrollTo(0).Grid;
        }

        public GridViewport ScrollTo(int start)
        {
            if (start != rangeStart)
                priorRatingFocus = ratingFocus;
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
            ratingFocus = rangeStart > 0 && defect is "WrongRangeRatingTarget" ? realized[^1].Occurrence : occurrence;
            return new(ratingFocus.Value,
                rangeStart == 0 || defect is not "LoseRangeRatingAccess", true);
        }

        public void ClickRatingStar(int occurrence, int stars)
        {
            if (defect is "IgnorePointerRating")
                return;
            var row = realized.Single(candidate => candidate.Occurrence == occurrence);
            commands.Ratings.Add(new("Pointer", row.Occurrence, row.CatalogTrack ?? row.Occurrence, stars));
        }

        public void PressRatingKey(int stars)
        {
            if (ratingFocus is not { } focus)
                return;
            var row = defect is "ApplyRatingToPreviousRow" && priorRatingFocus is { } staleFocus
                ? ordered.Single(candidate => candidate.Occurrence == staleFocus)
                : realized.Single(candidate => candidate.Occurrence == focus);
            commands.Ratings.Add(new("Keyboard", row.Occurrence, row.CatalogTrack ?? row.Occurrence, stars));
        }

        public double ResizeTitle(double width, double fontSize, double padding)
        {
            titleWidth = Math.Max(width, defect is "FixedMinimum" ? 30 : Math.Ceiling(3 * fontSize + 2 * padding));
            if (defect is not "MissingResizeEffect")
                commands.Resizes.Add(titleWidth);
            return titleWidth;
        }

        public void Select(int[] occurrenceIds) => SelectedOccurrences = occurrenceIds;
        public int Activate(int occurrenceId)
        {
            var row = ordered.Single(candidate => candidate.Occurrence == (defect is "ActivateWrongOccurrence" ? 11 : occurrenceId));
            if (defect is not "MissingActivationCommand")
                commands.Activations.Add(new(row.Occurrence, row.CatalogTrack ?? row.Occurrence));
            return row.Occurrence;
        }

        public void BeginSelectionDrag()
        {
            if (defect is not "DragNeverBegins")
                commands.Drag = [.. SelectedOccurrences];
        }

        public int[] ReadDragSelection() => commands.Drag.ToArray();
        public int[] ReadStoredOrder() => [.. stored];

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
            if (defect is "UseArtistPartitionForAlbum" && libraryGrouping is CatalogGrouping.Album)
                candidates = candidates.Select(row => row with { Album = row.Artist switch { "North" => "A-Sides", "South" => "B-Sides", _ => null } });
            if (defect is "UseGenrePartitionForYear" && libraryGrouping is CatalogGrouping.Year)
                candidates = candidates.Select(row => row with { Year = row.Genre switch { "Indie" => 2023, "Jazz" => 2024, _ => null } });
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
            if (defect is "DeduplicateQueueTracks")
                queueRows = queueRows.DistinctBy(row => row.CatalogTrack);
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
                queue.Checks[1] = queue.Checks[1] with { IsChecked = false };
            if (defect is "CopyCheckAcrossOccurrences")
            {
                var byCatalog = queue.Checks.GroupBy(check => check.CatalogTrack).ToDictionary(group => group.Key, group => group.First().IsChecked);
                for (var i = 0; i < queue.Checks.Length; i++)
                    queue.Checks[i] = queue.Checks[i] with { IsChecked = byCatalog[queue.Checks[i].CatalogTrack] };
            }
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

    private sealed class GridActionProbe
    {
        public List<CatalogSortKey> Sorts { get; } = [];
        public List<double> Resizes { get; } = [];
        public List<RowActivation> Activations { get; } = [];
        public List<RatingGesture> Ratings { get; } = [];
        public int[] Drag { get; set; } = [];

        public void Clear()
        {
            Sorts.Clear();
            Resizes.Clear();
            Activations.Clear();
            Ratings.Clear();
            Drag = [];
        }
    }

    private sealed class ColumnGeometryFixture(string? defect = null) : IColumnGeometryObservation
    {
        private const double Minimum = 70;
        private const double Maximum = 180;
        private const int Padding = 16;
        private const int CharacterWidth = 6;
        private const int LineHeight = 20;
        private readonly List<string> actions = [];
        private readonly TextMetricFixture metrics = new(Padding, CharacterWidth);
        private string heading = "";
        private string[] titles = [];
        private double titleWidth;
        private double[] neighbors = [];

        public IReadOnlyList<int> VisibleOffsets => Enumerable.Range(0, Math.Min(12, titles.Length)).ToArray();
        public IReadOnlyList<string> MeasuredForFit => metrics.Requests;

        public void Open(string host, string header, string[] titles)
        {
            Assert.Contains(host, GridHosts, StringComparer.Ordinal);
            heading = header;
            this.titles = titles.ToArray();
            titleWidth = 98;
            neighbors = [56, 80];
            actions.Clear();
            metrics.Requests.Clear();
        }

        public double MeasureNaturalWidth(string text) => metrics.WidthOf(text);
        public ColumnGeometry ReadTitleGeometry() => new(titleWidth, Minimum, Maximum, neighbors.ToArray());
        public GridActions ReadActions() => new(actions.Count(action => action is "SortTitle"), actions.Count(action => action is "ActivateRow"),
            actions.Count(action => action is "FitTitle"), actions.Count(action => action is "ResizeTitle"));

        public void DoubleClickTitleDivider()
        {
            actions.Add("FitTitle");
            var candidates = defect is "FitRealizedOnly" ? VisibleOffsets.Select(index => titles[index]) : titles;
            if (defect is not "FitIgnoresHeading")
                candidates = candidates.Prepend(heading);
            var measured = candidates.Max(metrics.MeasureForFit);
            titleWidth = Math.Clamp(measured, Minimum, defect is "FitIgnoresMaximum" ? double.PositiveInfinity : Maximum);
            if (defect is "FitChangesNeighbor")
                neighbors[0] = titleWidth;
            if (defect is "FitTriggersSort")
                actions.Add("SortTitle");
            if (defect is "FitActivatesRow")
                actions.Add("ActivateRow");
        }

        public void DragTitleDivider(double width)
        {
            actions.Add("ResizeTitle");
            titleWidth = Math.Clamp(width, Minimum, Maximum);
        }

        public TitleCell ReadTitleCell(int offset)
        {
            var charactersPerLine = Math.Max(1, (int)((titleWidth - Padding) / CharacterWidth));
            var lines = titles[offset].Chunk(charactersPerLine).Select(part => new string(part)).ToArray();
            var visible = defect is "WrapClipsText" ? lines.Take(1).ToArray() : lines;
            return new(visible, defect is "NoRowGrowth" ? LineHeight : LineHeight * lines.Length);
        }
    }

    private sealed class TextMetricFixture(int padding, int characterWidth)
    {
        public List<string> Requests { get; } = [];
        public double WidthOf(string text) => padding + text.Length * characterWidth;

        public double MeasureForFit(string text)
        {
            Requests.Add(text);
            return WidthOf(text);
        }
    }

    private sealed record Row(int Occurrence, string Title, int? Number, string? Artist, string? Album, string? Genre, int? Year,
        int? CatalogTrack = null);
    private sealed record SavedPlaylistFixture(int[] Occurrences);

    private sealed class QueueFixture(int[] occurrences, QueueCheck[] checks)
    {
        public int[] Occurrences { get; } = occurrences;
        public QueueCheck[] Checks { get; } = checks;
        public CatalogGrouping Grouping { get; set; }
    }

    private sealed class RatingFixture(string? defect = null) : IRatingObservation
    {
        private static readonly Dictionary<int, int> TrackByOccurrence = new() { [11] = 8, [12] = 9, [13] = 8 };
        private readonly List<RatingWrite> writes = [];
        private readonly Dictionary<int, OtherTrackRating> catalog = new() { [8] = new(8, null, 12), [9] = new(9, 3, 6) };
        private readonly Dictionary<int, VisibleRating> visible = new()
            { [11] = new(11, 8, null, 12), [12] = new(12, 9, 3, 6), [13] = new(13, 8, null, 12) };
        private readonly FavoriteFixture favorites = new();
        private readonly AudioFixture audio = new();
        private int? rejectedProposal;
        private string? error;

        public IReadOnlyList<RatingWrite> Writes => writes;
        public RatingState Read() => new(visible.Values.OrderBy(row => row.Occurrence).ToArray(), error);
        public OtherTrackRating ReadUnrelatedTrack() => catalog[9];
        public FavoriteState[] ReadFavorites() => favorites.Read();
        public byte[] ReadAudioBytes() => audio.Read();
        public IReadOnlyList<FavoriteState> FavoriteWrites => favorites.Writes;
        public IReadOnlyList<int> AudioWriteLengths => audio.WriteLengths;

        public void StageCompetingRating(int rating)
        {
            var competing = catalog[8];
            catalog[8] = competing with { Value = rating, Revision = competing.Revision + 1 };
        }

        public void Write(string gesture, int occurrence, int? value, long revision)
        {
            var track = defect is "StaleCommandTargetsAnotherTrack" && writes.Count == 1 || defect is "ClearAnotherTrack" && gesture is "Clear"
                ? 9 : TrackByOccurrence[occurrence];
            writes.Add(new(gesture, occurrence, track, value, defect is "WrongRevision" && writes.Count == 1 ? revision - 1 : revision));
            var accepted = catalog[track];
            if (revision != accepted.Revision)
            {
                rejectedProposal = value;
                error = "stale-track-rating";
                return;
            }

            catalog[track] = accepted with { Value = value, Revision = accepted.Revision + 1 };
            if (defect is "UpdateUnrelatedTrack")
                catalog[9] = catalog[9] with { Value = value };
            if (defect is "LinkFavoriteToRating")
                favorites.Set(new(track, value.HasValue));
            if (defect is "WriteAudioDuringRating")
            {
                var original = audio.Read();
                var changed = original.ToArray();
                changed[0] = (byte)(changed[0] ^ 1);
                audio.Replace(changed);
                audio.Replace(original);
            }
            Reload();
        }

        public void Reload()
        {
            if (defect is "ImplicitRetry" && error is not null)
                writes.Add(new("Keyboard", 11, 8, rejectedProposal, catalog[8].Revision));
            foreach (var (row, track) in TrackByOccurrence)
            {
                if (defect is "LeaveDuplicateStale" && row == 11)
                    continue;
                var sourceTrack = defect is "RateEveryVisibleTrack" ? 8 : track;
                var stored = catalog[sourceTrack];
                var proposed = defect is "RestoreRejectedProposal" && error is not null && track == 8 ? rejectedProposal : stored.Value;
                visible[row] = new(row, track, proposed, stored.Revision);
            }
            error = null;
        }

        public void Reopen()
        {
            if (defect is "LoseAcceptedOnRestart")
                catalog[8] = catalog[8] with { Value = null };
            if (defect is "ImplicitReopenWrite")
                writes.Add(writes[^1]);
            Reload();
        }
    }

    private sealed class FavoriteFixture
    {
        private readonly Dictionary<int, bool> favorites = new() { [8] = false, [9] = true };
        public List<FavoriteState> Writes { get; } = [];
        public FavoriteState[] Read() => favorites.OrderBy(entry => entry.Key).Select(entry => new FavoriteState(entry.Key, entry.Value)).ToArray();

        public void Set(FavoriteState update)
        {
            Writes.Add(update);
            favorites[update.Track] = update.Favorite;
        }
    }

    private sealed class AudioFixture
    {
        private byte[] content = [18, 25, 37, 54, 100, 12];
        public List<int> WriteLengths { get; } = [];
        public byte[] Read() => content.ToArray();

        public void Replace(byte[] bytes)
        {
            WriteLengths.Add(bytes.Length);
            content = bytes.ToArray();
        }
    }
}
