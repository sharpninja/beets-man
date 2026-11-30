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

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Drives Group by in both real grids using the action-only RemoteControl fixture.</summary>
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

    /// <summary>Follows grouping choices and the Year cursor with a filtered, repeated saved playlist.</summary>
    /// <remarks>2026-11-27: Keep both selected occurrences and controls visible for TEST-LIBRARY-005.</remarks>
    [Fact]
    public async Task LibraryGroupingRetainsFilterSortAndOccurrenceOnTheNextPage()
    {
        var stop = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var port = new GroupingCatalog();
            var dispatcher = new RequestDispatcher.Builder().RegisterQuery<BrowseCatalog, CatalogPage>(port).Build();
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
                await library.BrowseCommand.ExecuteAsync(new(CatalogCategory.Tracks, filter, sort));
                var grid = FindGrid(root, "Library.Details");
                window.UpdateLayout();
                var both = grid.ItemsSource!.Cast<LibraryView.LibraryDetail>().Where(row => row.Catalog.Id == TrackIds[2]);
                foreach (var row in both)
                    grid.SelectedItems.Add(row);
                await SetPickerAsync(client, headers, deadline, "Library.GroupBy", "IsDropDownOpen", "true", stop);
                RemoteControlIntegrationTests.CaptureEvidence(window, "stb03-library-group-menu.png");
                await SetPickerAsync(client, headers, deadline, "Library.GroupBy", "IsDropDownOpen", "false", stop);

                foreach (var choice in GroupChoices)
                {
                    await SetPickerAsync(client, headers, deadline, "Library.GroupBy", "SelectedIndex", ChoiceIndex(choice), stop);
                    await Assert.IsAssignableFrom<Task>(library.GroupCatalogCommand.ExecutionTask).WaitAsync(stop);
                    Assert.Equal(new BrowseCatalog(CatalogCategory.Tracks, filter, sort with { Grouping = choice }), port.Last);
                    window.UpdateLayout();
                    var expected = Expected(choice);
                    if (choice == CatalogGrouping.Year)
                        expected = expected with { Headings = expected.Headings[..^1], Positions = expected.Positions[..^1] };
                    Assert.Equal(expected.Headings, Headings(grid));
                    Assert.Equal(expected.Positions, grid.ItemsSource!.Cast<LibraryView.LibraryDetail>().Select(row => EntryPosition(row.SelectionId)));
                    Assert.Equal([EntryIds[2], EntryIds[3]], grid.SelectedItems.Cast<LibraryView.LibraryDetail>().Select(row => row.SelectionId));
                    RemoteControlIntegrationTests.CaptureEvidence(window, $"stb03-library-group-{choice.ToString().ToLowerInvariant()}.png");
                }

                await ClickAsync(client, headers, deadline, "Library.NextPage", stop);
                await Assert.IsAssignableFrom<Task>(library.BrowseCommand.ExecutionTask).WaitAsync(stop);
                Assert.Equal(new BrowseCatalog(CatalogCategory.Tracks, filter, sort with { Grouping = CatalogGrouping.Year }, "year-next"), port.Last);
                window.UpdateLayout();
                Assert.Equal(["Unknown"], Headings(grid));
                Assert.Equal(EntryIds[1], Assert.Single(grid.ItemsSource!.Cast<LibraryView.LibraryDetail>()).SelectionId);
                RemoteControlIntegrationTests.CaptureEvidence(window, "stb03-library-group-later.png");

                await SetPickerAsync(client, headers, deadline, "Library.GroupBy", "SelectedIndex", "0", stop);
                await Assert.IsAssignableFrom<Task>(library.GroupCatalogCommand.ExecutionTask).WaitAsync(stop);
                Assert.Equal(new BrowseCatalog(CatalogCategory.Tracks, filter, sort), port.Last);
                Assert.Empty(Headings(grid));
                RemoteControlIntegrationTests.CaptureEvidence(window, "stb03-library-group-none.png");
            }, stop, EditablePickerProperties);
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

    /// <summary>Supplies the approved ordering and cursor independently of the UI implementation.</summary>
    private sealed class GroupingCatalog : IQueryHandler<BrowseCatalog, CatalogPage>
    {
        internal BrowseCatalog? Last { get; private set; }

        public Task<Outcome<CatalogPage>> HandleAsync(BrowseCatalog query, RequestContext context, CancellationToken token)
        {
            if (query.Category == CatalogCategory.Playlists)
                return Task.FromResult<Outcome<CatalogPage>>(new Outcome<CatalogPage>.Success(new(query.Category, query.Filter, query.Sort, 3, [])));
            Last = query;
            var all = Expected(query.Sort.Grouping).Positions;
            var order = query.Page is not null ? [2] : query.Sort.Grouping == CatalogGrouping.Year ? all[..^1] : all;
            var rows = order.Select(index => FixtureRows[index - 1]).ToImmutableArray();
            var next = query.Sort.Grouping == CatalogGrouping.Year && query.Page is null ? "year-next" : null;
            return Task.FromResult<Outcome<CatalogPage>>(new Outcome<CatalogPage>.Success(new(query.Category, query.Filter, query.Sort, 3, rows, next)));
        }
    }
}
