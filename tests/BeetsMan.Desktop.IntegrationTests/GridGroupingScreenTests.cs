using System.Collections.Immutable;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Grpc.Core;
using Xunit;
using static BeetsMan.Desktop.Tests.GridGroupingScreenAssertions;
using GroupSelection = BeetsMan.Desktop.Tests.GroupingSelectionTransitionMockTests;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Drives Library grouping navigation and Queue grouping using the action-only RemoteControl fixture.</summary>
/// <remarks>2026-11-27: Bind STB03 and STB04 to TEST-LIBRARY-005 and FR-LIBRARY-003#ac-music-grouping.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
[Trait("Category", "Integration")]
public sealed class GridGroupingScreenTests
{
    private static readonly string[] EditablePickerProperties = ["ComboBox.SelectedIndex", "ComboBox.IsDropDownOpen"];
    private static readonly CatalogGrouping[] GroupChoices = [CatalogGrouping.Artist, CatalogGrouping.Album, CatalogGrouping.Genre, CatalogGrouping.Year];
    private static readonly Guid[] EntryIds = [Id(1, 6), Id(2, 6), Id(3, 6), Id(4, 6)];
    private static readonly Guid[] TrackIds = [Id(1, 7), Id(2, 7), Id(3, 7), Id(3, 7)];
    private static readonly Guid SavedPlaylistId = Id(1, 8);
    private static readonly CatalogRow[] FixtureRows =
    [
        new(TrackIds[0], "Low Current", [TrackIds[0]], "Juniper Static", "Low Current", "Indie") { Year = 2021, PlaylistEntryId = EntryIds[0] },
        new(TrackIds[1], "Branch Signal", [TrackIds[1]], "The Switchyards", "Quiet Stations", "   ") { PlaylistEntryId = EntryIds[1] },
        new(TrackIds[2], "Harbor Lights", [TrackIds[2]], "Lena Vale", "Northern Lines", "Rock") { Year = 2018, PlaylistEntryId = EntryIds[2] },
        new(TrackIds[3], "Harbor Lights", [TrackIds[3]], " lena vale ", "northern lines", "ROCK") { Year = 2018, PlaylistEntryId = EntryIds[3] }
    ];

    /// <summary>Follows Library grouping navigation with a complete filtered, repeated saved playlist.</summary>
    /// <remarks>2026-11-27: Keep both selected occurrences and controls visible for TEST-LIBRARY-005.</remarks>
    /// <remarks>2026-12-15: FR-MUSICGRID-001#ac-library-navigation-grouping and TEST-MUSICGRID-001 use the primary Artists and Albums destinations with the same grouping assertions.</remarks>
    [Fact]
    public async Task LibraryGroupingRetainsTheFilterSortAndOccurrencesInOneResult()
    {
        var stop = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var port = new GroupingCatalog();
            var dispatcher = ContinuousTestCatalog.Register(new RequestDispatcher.Builder(), port).Build();
            var services = new PresentationServices(dispatcher, new AvaloniaUiScheduler());
            var playback = new PlaybackPresentation(Guid.NewGuid());
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            var root = new LibraryView(library, draft);
            var window = new Window { Width = 1260, Height = 770, Content = root };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                var filter = new CatalogFilter("r", PlaylistId: SavedPlaylistId);
                var sort = new CatalogSort(CatalogSortKey.PlaylistOrder);
                await library.OpenMusicGridCommand.ExecuteAsync(new(CatalogCategory.Tracks, filter, sort));
                var grid = FindGrid(root, "Library.Details");
                window.UpdateLayout();
                var both = grid.ItemsSource!.Cast<LibraryView.LibraryDetail>().Where(row => row.Catalog.Id == TrackIds[2]);
                foreach (var row in both)
                    grid.SelectedItems.Add(row);
                foreach (var choice in GroupChoices)
                {
                    var destination = choice switch
                    {
                        CatalogGrouping.Artist => "Library.Artists",
                        CatalogGrouping.Album => "Library.Albums",
                        _ => $"Library.Group.{choice}"
                    };
                    await ClickAsync(client, headers, deadline, destination, stop);
                    await Assert.IsAssignableFrom<Task>(library.NavigateLibraryGroupCommand.ExecutionTask).WaitAsync(stop);
                    Assert.Equal(new BrowseCatalog(CatalogCategory.Tracks, filter, sort with { Grouping = choice }), port.Last);
                    window.UpdateLayout();
                    var expected = Expected(choice);
                    Assert.Equal(expected.Headings, Headings(grid));
                    Assert.Equal(expected.Positions, grid.ItemsSource!.Cast<LibraryView.LibraryDetail>().Select(row => EntryPosition(row.SelectionId)));
                    Assert.Equal([EntryIds[2], EntryIds[3]], grid.SelectedItems.Cast<LibraryView.LibraryDetail>().Select(row => row.SelectionId));
                    RemoteControlIntegrationTests.CaptureEvidence(window, $"stb03-library-group-{choice.ToString().ToLowerInvariant()}.png");
                }

                var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, stop);
                Assert.DoesNotContain(snapshot.Nodes, node => node.IsVisible && node.AutomationId is "Library.GroupBy" or "Library.NextPage");
                var grouped = library.MusicResult?.ResultId;
                await ClickAsync(client, headers, deadline, "Library.Tracks", stop);
                await Assert.IsAssignableFrom<Task>(library.NavigateLibraryTracksCommand.ExecutionTask).WaitAsync(stop);
                Assert.Equal(new BrowseCatalog(CatalogCategory.Tracks, filter, sort), port.Last);
                Assert.NotEqual(grouped, library.MusicResult?.ResultId);
                Assert.Empty(library.MusicResult!.Groups);
                window.UpdateLayout();
                Assert.Empty(Headings(grid));
                Assert.Equal(EntryIds, grid.ItemsSource!.Cast<LibraryView.LibraryDetail>().Select(row => row.SelectionId));
            }, stop);
            return true;
        }, stop);
    }

    /// <summary>Preserves exact selected occurrences through pending regrouping on the same catalog and filter.</summary>
    /// <remarks>2026-12-15: Bind FR-MUSICGRID-001#ac-shared-control and TEST-MUSICGRID-001 with identical occurrence IDs in a different catalog or filter.</remarks>
    [Fact]
    public async Task UncachedGroupTransitionRetainsSelectionOnlyWithinItsDataset()
    {
        var stop = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var port = new GroupingCatalog();
            var dispatcher = ContinuousTestCatalog.Register(new RequestDispatcher.Builder(), port).Build();
            var services = new PresentationServices(dispatcher, new AvaloniaUiScheduler());
            var playback = new PlaybackPresentation(Guid.NewGuid());
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            var root = new LibraryView(library, draft);
            var window = new Window { Width = 1260, Height = 770, Content = root };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                var grid = FindGrid(root, "Library.Details");
                var filter = new CatalogFilter("r", PlaylistId: SavedPlaylistId);
                var sort = new CatalogSort(CatalogSortKey.PlaylistOrder);
                await OpenAsync(filter, sort);
                SelectRepeated();

                var loading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                port.PauseNextResult = loading;
                await ClickAsync(client, headers, deadline, "Library.Artists", stop);
                var artist = Assert.IsAssignableFrom<Task>(library.NavigateLibraryGroupCommand.ExecutionTask);
                Assert.False(artist.IsCompleted);
                var pendingActionsAllowed = library.HasActionableMusicResult;
                loading.SetResult();
                await artist.WaitAsync(stop);
                var afterGrouping = SelectedTracks();

                await OpenAsync(filter with { Text = "different" }, sort with { Grouping = CatalogGrouping.Artist });
                var afterFilter = SelectedTracks();

                await OpenAsync(new(), new(CatalogSortKey.TrackNumber));
                SelectRepeated();
                var beforeCatalog = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                port.PauseNextResult = beforeCatalog;
                await ClickAsync(client, headers, deadline, "Library.Albums", stop);
                var album = Assert.IsAssignableFrom<Task>(library.NavigateLibraryGroupCommand.ExecutionTask);
                Assert.False(album.IsCompleted);
                await library.ChangeCatalogAsync(new(Guid.NewGuid(), Guid.NewGuid()), stop);
                beforeCatalog.TrySetResult();
                await album.WaitAsync(stop);
                var afterCatalog = SelectedTracks();

                GroupSelection.Verify(new(afterGrouping, afterFilter, afterCatalog, pendingActionsAllowed));

                Task OpenAsync(CatalogFilter criteria, CatalogSort order) =>
                    library.OpenMusicGridCommand.ExecuteAsync(new(CatalogCategory.Tracks, criteria, order)).WaitAsync(stop);

                void SelectRepeated()
                {
                    window.UpdateLayout();
                    foreach (var row in grid.ItemsSource!.Cast<LibraryView.LibraryDetail>().Where(item => item.Catalog.Id == TrackIds[2]))
                        grid.SelectedItems.Add(row);
                }

                MusicGridRowKey[] SelectedTracks() => [.. grid.SelectedItems.Cast<LibraryView.LibraryDetail>()
                    .Select(row => new MusicGridRowKey(row.Catalog.Id, row.Catalog.PlaylistEntryId))];
            }, stop);
            return true;
        }, stop);
    }

    /// <summary>Checks a delayed off-viewport restoration after the selection has changed or the result has been replaced.</summary>
    /// <remarks>2026-12-15: FR-MUSICGRID-001#ac-shared-control and FR-DESKTOPNAV-001#ac-latest-navigation keep both visible and actionable selection current.</remarks>
    /// <remarks>2026-12-15: TEST-MUSICGRID-001 uses a bounded receive size for this large rendered grid snapshot.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateGroupSelectionDoesNotOverrideClearOrNewResult(bool supersede)
    {
        var stop = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var catalog = ContinuousTestCatalog.Register(new RequestDispatcher.Builder(), new GroupingCatalog(withOffscreenRows: true)).Build();
            var selection = new DelayedSelectionDispatcher(catalog, stop);
            var scheduler = new ObservedScheduler();
            var services = new PresentationServices(selection, scheduler);
            var playback = new PlaybackPresentation(Guid.NewGuid());
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            var root = new LibraryView(library, draft);
            var window = new Window { Width = 1260, Height = 770, Content = root };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                var filter = new CatalogFilter("r", PlaylistId: SavedPlaylistId);
                var sort = new CatalogSort(CatalogSortKey.PlaylistOrder);
                await library.OpenMusicGridCommand.ExecuteAsync(new(CatalogCategory.Tracks, filter, sort));
                var grid = FindGrid(root, "Library.Details");
                window.UpdateLayout();
                foreach (var row in grid.ItemsSource!.Cast<LibraryView.LibraryDetail>().Where(item => item.Catalog.Id == TrackIds[2]))
                    grid.SelectedItems.Add(row);
                await ClickAsync(client, headers, deadline, "Library.Artists", stop);
                await Assert.IsAssignableFrom<Task>(library.NavigateLibraryGroupCommand.ExecutionTask).WaitAsync(stop);
                await selection.Captured.Task.WaitAsync(TimeSpan.FromSeconds(12), stop);

                if (supersede)
                    await library.OpenMusicGridCommand.ExecuteAsync(new(CatalogCategory.Tracks, filter with { Text = "different" }, sort));
                else
                {
                    grid.SelectedItems.Add(grid.ItemsSource!.Cast<LibraryView.LibraryDetail>().First(row => row.IsLoaded));
                    grid.SelectedItems.Clear();
                }

                var posted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                scheduler.ObserveNext = posted;
                selection.Release.SetResult();
                await posted.Task.WaitAsync(TimeSpan.FromSeconds(12), stop);
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(static () => { }, Avalonia.Threading.DispatcherPriority.ApplicationIdle);
                GroupSelection.VerifyLateResolution([.. grid.SelectedItems.Cast<LibraryView.LibraryDetail>()
                    .Select(row => new MusicGridRowKey(row.Catalog.Id, row.Catalog.PlaylistEntryId))], [.. library.SelectedIds]);
                Assert.Null(library.MusicSelection);
            }, stop, maxSnapshotBytes: 16 * 1024 * 1024);
            return true;
        }, stop);
    }

    /// <summary>Projects the same queue in both layouts and restores reorder only in playback order.</summary>
    /// <remarks>2026-11-27: Verify exact occurrence retention and no playback or playlist mutation for TEST-LIBRARY-005.</remarks>
    [Fact]
    public async Task QueueGroupingIsSharedAndLeavesPlaybackAndTheSavedOrderIntact()
    {
        var stop = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var playback = new PlaybackPresentation(Guid.NewGuid());
            var entries = EntryIds.Select((entry, index) => new QueueEntry(entry, TrackIds[index])).ToImmutableArray();
            var snapshot = new QueueSnapshot(8, entries, AutoSave: false, new PlaylistVersion(SavedPlaylistId, 7))
            {
                BackingPlaylistName = "Evening Queue"
            };
            var state = new PlaybackState(playback.SessionId, 2, snapshot, PlaybackCapabilities.Transport, TransportStatus.Playing);
            playback.Apply(state);
            var services = new PresentationServices(new RequestDispatcher.Builder().Build(), new AvaloniaUiScheduler());
            using var model = new QueueViewModel(services, playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            CatalogRow? Metadata(Guid id) => FixtureRows.FirstOrDefault(row => row.Id == id);
            var full = new QueueView(model, draft, Metadata, compact: false, () => { });
            var compact = new QueueView(model, draft, Metadata, compact: true, () => { });
            var root = new Grid { ColumnDefinitions = new ColumnDefinitions("*,330") };
            Grid.SetColumn(compact, 1);
            root.Children.Add(full);
            root.Children.Add(compact);
            var window = new Window { Width = 1290, Height = 710, Content = root };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                var expandedGrid = FindGrid(full, "Queue.Order");
                var compactGrid = FindGrid(compact, "Queue.Order");
                model.SelectedEntryIds = [EntryIds[3]];
                await SetPickerAsync(client, headers, deadline, "Queue.GroupBy", "IsDropDownOpen", "true", stop);
                RemoteControlIntegrationTests.CaptureEvidence(window, "stb04-queue-group-menu.png");
                await SetPickerAsync(client, headers, deadline, "Queue.GroupBy", "IsDropDownOpen", "false", stop);
                foreach (var choice in GroupChoices.Append(CatalogGrouping.None))
                {
                    var picker = choice == CatalogGrouping.None ? "Library.Queue.GroupBy" : "Queue.GroupBy";
                    await SetPickerAsync(client, headers, deadline, picker, "SelectedIndex", ChoiceIndex(choice), stop);
                    window.UpdateLayout();
                    Assert.Equal(choice, model.Grouping);
                    Verify(choice, ObserveQueue(full, expandedGrid));
                    Verify(choice, ObserveQueue(compact, compactGrid));
                    Assert.Same(state, playback.State);
                    Assert.Same(snapshot, model.Queue);
                    Assert.Equal(EntryIds[3], Assert.Single(expandedGrid.SelectedItems.Cast<QueueView.QueueRow>()).Entry.EntryId);
                    Assert.Equal(EntryIds[3], Assert.Single(compactGrid.SelectedItems.Cast<QueueView.QueueRow>()).Entry.EntryId);
                    RemoteControlIntegrationTests.CaptureEvidence(window, $"stb04-queue-group-{choice.ToString().ToLowerInvariant()}.png");
                }
            }, stop, EditablePickerProperties);
            return true;
        }, stop);
    }

    /// <summary>Reads the visible queue projection and tests whether a reorder can start.</summary>
    private static Projection ObserveQueue(QueueView queue, DataGrid grid)
    {
        var rows = grid.ItemsSource!.Cast<QueueView.QueueRow>().ToArray();
        return new(Headings(grid), [.. rows.Select(row => row.Index)], queue.CaptureEntry(rows[0]) is not null);
    }

    /// <summary>Reads the realized group headers in visual order.</summary>
    private static string[] Headings(DataGrid grid) =>
        [.. grid.GetVisualDescendants().OfType<DataGridRowGroupHeader>().Where(header => header.IsVisible)
            .OrderBy(header => header.TranslatePoint(default, grid)?.Y ?? double.MaxValue)
            .Select(header => Assert.IsAssignableFrom<DataGridCollectionViewGroup>(header.DataContext).Key.ToString()!)];

    /// <summary>Finds the grid within the expected Library or Queue surface.</summary>
    private static DataGrid FindGrid(Control parent, string id) => Assert.Single(parent.GetVisualDescendants().OfType<DataGrid>(),
        grid => AutomationProperties.GetAutomationId(grid) == id);

    /// <summary>Changes a selected index or popup state through the loopback action service.</summary>
    private static async Task SetPickerAsync(RemoteControl.RemoteControlClient client, Metadata headers, DateTime deadline,
        string id, string property, string value, CancellationToken stop)
    {
        var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, stop);
        var control = Assert.Single(tree.Nodes, node => node.AutomationId == id && node.IsEnabled && node.IsVisible);
        var result = await client.SetPropertyAsync(new SetPropertyRequest { NodeId = control.Id, PropertyName = property, Value = value },
            headers, deadline, stop);
        Assert.True(result.Succeeded, result.Message);
    }

    /// <summary>Invokes the bound next-page button without pointer input.</summary>
    private static async Task ClickAsync(RemoteControl.RemoteControlClient client, Metadata headers, DateTime deadline, string id, CancellationToken stop)
    {
        var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, stop);
        var control = Assert.Single(tree.Nodes, node => node.AutomationId == id && node.IsEnabled && node.IsVisible);
        var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = control.Id }, headers, deadline, stop);
        Assert.True(result.Succeeded, result.Message);
    }

    private static string ChoiceIndex(CatalogGrouping choice) => ((int)choice).ToString(CultureInfo.InvariantCulture);
    private static int EntryPosition(Guid id) => Array.IndexOf(EntryIds, id) + 1;
    private static Guid Id(int key, short kind) => new(key, kind, 0, 0, 0, 0, 0, 0, 0, 0, 0);

    /// <summary>Supplies the approved full ordering independently of the UI implementation.</summary>
    private sealed class GroupingCatalog(bool withOffscreenRows = false) : IQueryHandler<BrowseCatalog, CatalogPage>
    {
        private readonly CatalogRow[] extraRows = withOffscreenRows ? [.. Enumerable.Range(1, 70).Select(index =>
        {
            var track = Id(100 + index, 7);
            return new CatalogRow(track, $"Extra {index:D2}", [track], "Early artist", "Early album")
                { PlaylistEntryId = Id(100 + index, 6) };
        })] : [];

        internal BrowseCatalog? Last { get; private set; }
        internal TaskCompletionSource? PauseNextResult { get; set; }

        public async Task<Outcome<CatalogPage>> HandleAsync(BrowseCatalog query, RequestContext context, CancellationToken token)
        {
            if (query.Category == CatalogCategory.Playlists)
                return new Outcome<CatalogPage>.Success(new(query.Category, query.Filter, query.Sort, 3, []));
            Last = query;
            if (PauseNextResult is { } pause)
            {
                PauseNextResult = null;
                await pause.Task.WaitAsync(token);
            }
            var all = query.Sort.Grouping == CatalogGrouping.None ? [1, 2, 3, 4] : Expected(query.Sort.Grouping).Positions;
            var originalRows = all.Select(index => FixtureRows[index - 1]);
            var rows = (query.Sort.Grouping == CatalogGrouping.None ? originalRows.Concat(extraRows) : extraRows.Concat(originalRows)).ToImmutableArray();
            return new Outcome<CatalogPage>.Success(new(query.Category, query.Filter, query.Sort, 3, rows));
        }
    }

    private sealed class DelayedSelectionDispatcher(IRequestDispatcher catalog, CancellationToken stop) : IRequestDispatcher
    {
        internal TaskCompletionSource Captured { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<Outcome<TResult>> QueryAsync<TResult>(IQuery<TResult> query, RequestContext context, CancellationToken token)
        {
            var outcome = await catalog.QueryAsync(query, context, token);
            if (query is ResolveMusicGridSelection && Captured.TrySetResult())
                await Release.Task.WaitAsync(stop);
            return outcome;
        }

        public Task<Outcome<TResult>> SendAsync<TResult>(ICommand<TResult> command, CommandContext context, CancellationToken token) =>
            catalog.SendAsync(command, context, token);
    }

    private sealed class ObservedScheduler : IUiScheduler
    {
        private readonly AvaloniaUiScheduler scheduler = new();
        internal TaskCompletionSource? ObserveNext { get; set; }

        public Task PostAsync(Action apply, CancellationToken cancellationToken)
        {
            var observed = ObserveNext;
            ObserveNext = null;
            return scheduler.PostAsync(() =>
            {
                apply();
                observed?.TrySetResult();
            }, cancellationToken);
        }
    }
}
