using System.Collections.Immutable;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using LiteDB;
using Xunit;
using static BeetsMan.Desktop.Tests.MusicGridBehaviorMockTests;
using PrimaryGrouping = BeetsMan.Desktop.Tests.PrimaryLibraryGroupingMockTests;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Binds the accepted complete grouping scenario to the mounted Library, Queue, and LiteDB catalog.</summary>
/// <remarks>2026-12-04: Exercise all 137 occurrences and the real Tracks return for FR-MUSICGRID-001.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
[Trait("Category", "Integration")]
public sealed class MusicGridGroupingBindingTests
{
    [Theory]
    [InlineData(CatalogGrouping.Artist)]
    [InlineData(CatalogGrouping.Album)]
    [InlineData(CatalogGrouping.Genre)]
    [InlineData(CatalogGrouping.Year)]
    public Task MusicGridSharedBehaviorsGroupsFromNavigation(CatalogGrouping grouping) =>
        WithGroupingBindingAsync(binding => VerifyGrouping(binding, grouping));

    /// <summary>Opens grouped playable tracks from the primary Artists and Albums navigation.</summary>
    /// <remarks>2026-12-15: FR-MUSICGRID-001#ac-library-navigation-grouping and ac-continuous-scroll bind the approved track view to the actual Library sidebar.</remarks>
    [Theory]
    [InlineData(CatalogGrouping.Artist)]
    [InlineData(CatalogGrouping.Album)]
    public Task PrimaryArtistAndAlbumDestinationsRenderTheirCompleteTrackGroups(CatalogGrouping grouping) =>
        WithGroupingBindingAsync(binding =>
        {
            binding.Open("Library", "Match");
            binding.SortByTitle();
            PrimaryGrouping.Verify(grouping, binding.ReadPrimaryGrouping(grouping));
        });

    private static async Task WithGroupingBindingAsync(Action<GroupingBinding> observe)
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-grid-group-binding-");
        try
        {
            var path = Path.Combine(root.FullName, "catalog.db");
            Seed(path);
            using var store = LiteDbDesktopPlaylistStore.Open(path, false);
            var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
            await session.Dispatch(async () =>
            {
                var catalog = new LiteDbCatalogReader(store, Id(1), root.FullName, () => false);
                using var binding = new GroupingBinding(catalog, token);
                await RemoteControlIntegrationTests.WithRemoteWindowAsync(binding.Window, async (client, headers, deadline) =>
                {
                    binding.Click = async id =>
                    {
                        var tree = await client.GetSnapshotAsync(new(), headers, deadline, token);
                        var control = Assert.Single(tree.Nodes, node => node.AutomationId == id && node.IsVisible && node.IsEnabled);
                        var clicked = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = control.Id }, headers, deadline, token);
                        Assert.True(clicked.Succeeded, clicked.Message);
                    };
                    await Task.Run(() => observe(binding), token);
                }, token, maxSnapshotBytes: 16 * 1024 * 1024);
                return true;
            }, token);
        }
        finally { root.Delete(recursive: true); }
    }

    private static void Seed(string path)
    {
        using (LiteDbDesktopPlaylistStore.Open(path, true)) { }
        using var db = new LiteDatabase(path);
        var artists = db.GetCollection<BsonDocument>("catalog_artists");
        artists.Insert(new BsonDocument { ["_id"] = Id(21), ["LibraryId"] = Id(1), ["Name"] = "North" });
        artists.Insert(new BsonDocument { ["_id"] = Id(22), ["LibraryId"] = Id(1), ["Name"] = "South" });
        var albums = db.GetCollection<BsonDocument>("catalog_albums");
        albums.Insert(new BsonDocument { ["_id"] = Id(31), ["LibraryId"] = Id(1), ["Title"] = "A-Sides" });
        albums.Insert(new BsonDocument { ["_id"] = Id(32), ["LibraryId"] = Id(1), ["Title"] = "B-Sides" });
        var tracks = db.GetCollection<BsonDocument>("catalog_tracks");
        for (var index = 1; index <= 137; index++)
        {
            tracks.Insert(new BsonDocument
            {
                ["_id"] = Id(1000 + index), ["LibraryId"] = Id(1), ["SourceRevision"] = 1L,
                ["Title"] = $"Match {138 - index:D3}", ["TrackNumber"] = index,
                ["ArtistId"] = index > 135 ? BsonValue.Null : new(Id(index % 2 == 0 ? 22 : 21)),
                ["AlbumId"] = index is 25 or 100 ? BsonValue.Null : new(Id(index <= 64 ? 31 : 32)),
                ["Genre"] = index is 90 or 137 ? BsonValue.Null : new(index % 3 == 0 ? "Indie" : "Jazz"),
                ["Year"] = index is 12 or 64 ? BsonValue.Null : new(index <= 31 ? 2023 : 2024)
            });
        }
        tracks.Insert(new BsonDocument { ["_id"] = Id(900), ["LibraryId"] = Id(1), ["Title"] = "Other 000" });
        tracks.Insert(new BsonDocument { ["_id"] = Id(8), ["LibraryId"] = Id(1), ["Title"] = "Zulu", ["Year"] = 2024 });
        tracks.Insert(new BsonDocument { ["_id"] = Id(9), ["LibraryId"] = Id(1), ["Title"] = "Alpha" });
        db.GetCollection<BsonDocument>("catalog_playlists").Insert(new BsonDocument
        {
            ["_id"] = Id(51), ["LibraryId"] = Id(1), ["Name"] = "Saved queue", ["PlaylistRevision"] = 1L,
            ["Entries"] = new BsonArray(SavedEntries.Select(entry => new BsonDocument
            {
                ["EntryId"] = entry.EntryId, ["TrackId"] = entry.TrackId
            }))
        });
    }

    private static readonly ImmutableArray<QueueEntry> SavedEntries = [new(Id(11), Id(8)), new(Id(12), Id(9)), new(Id(13), Id(8))];
    private static Guid Id(int number) => new(number, 19, 0, 0, 0, 0, 0, 0, 0, 0, 0);
    private static int Number(Guid value) => BitConverter.ToInt32(value.ToByteArray());

    private sealed class GroupingBinding : IGridObservation, IDisposable
    {
        private readonly CancellationToken token;
        private readonly LibraryViewModel library;
        private readonly PlaylistDraftViewModel draft;
        private readonly PlaybackPresentation playback;
        private readonly QueueViewModel queue;
        private readonly LibraryView view;
        private readonly QueueView queueView;
        private readonly IRequestDispatcher dispatcher;
        private readonly Guid savedSurface = Guid.NewGuid();

        internal GroupingBinding(LiteDbCatalogReader catalog, CancellationToken token)
        {
            this.token = token;
            dispatcher = new RequestDispatcher.Builder().RegisterQuery<OpenMusicGrid, MusicGridResult>(catalog)
                .RegisterQuery<ReadMusicGridRange, MusicGridRange>(catalog).RegisterQuery<ResolveMusicGridSelection, MusicGridSelection>(catalog).Build();
            var services = new PresentationServices(dispatcher, new AvaloniaUiScheduler());
            playback = new(Guid.NewGuid());
            playback.Apply(new(playback.SessionId, 1,
                new QueueSnapshot(1, SavedEntries.Reverse().ToImmutableArray(), false, new PlaylistVersion(Id(51), 1)),
                PlaybackCapabilities.Transport, TransportStatus.Paused));
            library = new(services, Id(1), playback);
            draft = new(services, Id(1), playback);
            queue = new(services, playback) { SelectedEntryIds = [Id(11), Id(12)] };
            view = new LibraryView(library, draft);
            queueView = new QueueView(queue, draft, track => new CatalogRow(track, Number(track) == 8 ? "Zulu" : "Alpha", [track])
                { Year = Number(track) == 8 ? 2024 : null }, compact: true, () => { });
            var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("*,330"), Children = { view, queueView } };
            Grid.SetColumn(queueView, 1);
            Window = new Window { Width = 1280, Height = 720, Content = layout };
        }

        internal Window Window { get; }
        internal Func<string, Task> Click { get; set; } = null!;
        private MusicGridControl<LibraryView.LibraryDetail> GridControl => Assert.Single(view.GetVisualDescendants()
            .OfType<MusicGridControl<LibraryView.LibraryDetail>>(), child => AutomationProperties.GetAutomationId(child) == "Library.Details");
        private MusicGridControl<QueueView.QueueRow> QueueControl => Assert.Single(queueView.GetVisualDescendants()
            .OfType<MusicGridControl<QueueView.QueueRow>>());

        public GridView Open(string host, string? filter = null) => Wait(async () =>
        {
            Assert.Equal("Library", host);
            await library.OpenMusicGridCommand.ExecuteAsync(new(CatalogCategory.Library, new(filter), new(CatalogSortKey.TrackNumber)));
            return ObserveViewport(0);
        });

        public GridView SortByTitle() => Wait(async () =>
        {
            await library.SortMusicGridCommand.ExecuteAsync(new CatalogSort(CatalogSortKey.Title));
            return ObserveViewport(0);
        });

        public GridViewport ScrollTo(int start) => Wait(async () =>
        {
            var result = Assert.IsType<MusicGridResult>(library.MusicResult);
            await library.ShowMusicGridRangeCommand.ExecuteAsync(new(result.ResultId, start, 12));
            var control = GridControl;
            control.ScrollIntoView(control.ItemsSource!.Cast<LibraryView.LibraryDetail>().ElementAt(start), control.Columns[0]);
            Window.UpdateLayout();
            return new GridViewport(ObserveViewport(start), control.Columns[1].ActualWidth, []);
        });

        public GroupView NavigateLibraryGroup(CatalogGrouping grouping)
        {
            var id = grouping switch
            {
                CatalogGrouping.None => "Library.Tracks",
                CatalogGrouping.Artist or CatalogGrouping.Album => PrimaryGrouping.NavigationId(grouping),
                _ => $"Library.Group.{grouping}"
            };
            Click(id).WaitAsync(token).GetAwaiter().GetResult();
            return Wait(async () =>
            {
                var operation = grouping == CatalogGrouping.None ? library.NavigateLibraryTracksCommand.ExecutionTask :
                    library.NavigateLibraryGroupCommand.ExecutionTask;
                await Assert.IsAssignableFrom<Task>(operation).WaitAsync(token);
                return await ReadGroupView();
            });
        }

        public GroupView ReadLibraryGroups() => Wait(ReadGroupView);

        internal PrimaryGrouping.GroupedTracks ReadPrimaryGrouping(CatalogGrouping grouping)
        {
            var id = PrimaryGrouping.NavigationId(grouping);
            Click(id).WaitAsync(token).GetAwaiter().GetResult();
            return Wait<PrimaryGrouping.GroupedTracks>(async () =>
            {
                var operation = library.RequestedMusicView?.Sort.Grouping == grouping
                    ? library.NavigateLibraryGroupCommand.ExecutionTask : library.OpenMusicGridCommand.ExecutionTask;
                await Assert.IsAssignableFrom<Task>(operation).WaitAsync(token);
                var result = Assert.IsType<MusicGridResult>(library.MusicResult);
                var grid = GridControl;
                Window.UpdateLayout();
                var navigation = view.GetVisualDescendants().OfType<Button>().SingleOrDefault(button =>
                    button.Classes.Contains("workspace-navigation-selected") &&
                    AutomationProperties.GetAutomationId(button) == id);
                var heading = Assert.Single(view.GetVisualDescendants().OfType<TextBlock>(), text =>
                    AutomationProperties.GetAutomationId(text) == "Library.CatalogHeading");
                Assert.Equal(grouping == CatalogGrouping.Artist ? "Artists" : "Albums", heading.Text);
                var visible = grid.GetVisualDescendants().OfType<DataGridRow>()
                    .Where(row => row.IsEffectivelyVisible && row.DataContext is LibraryView.LibraryDetail { IsLoaded: true })
                    .OrderBy(row => row.Index)
                    .Select(row => (LibraryView.LibraryDetail)row.DataContext!)
                    .Where(row => row.Catalog.TrackIds.Length == 1 && row.Catalog.TrackIds[0] == row.Catalog.Id)
                    .ToArray();
                string[] columns = [.. grid.Columns.Select(column => ((string)column.Header!).TrimEnd(' ', '↑', '↓'))];
                var tracks = await ReadGroupView();
                return new(result.Category, result.Sort.Grouping, navigation is null ? string.Empty : id,
                    columns, result.ResultId, library.MusicRange?.ResultId ?? Guid.Empty, tracks.DisplayOrder,
                    [.. result.Groups.Select(group => (group.Title, group.Count))],
                    [.. visible.Select(row => Number(row.Catalog.Id))],
                    [.. visible.Where(row => library.PlayTrackCommand.CanExecute(row.Catalog.Id)).Select(row => Number(row.Catalog.Id))]);
            });
        }

        private async Task<GroupView> ReadGroupView()
        {
            var result = Assert.IsType<MusicGridResult>(library.MusicResult);
            var ids = new List<int>(result.Count);
            for (var start = 0; start < result.Count; start += 64)
            {
                await library.ShowMusicGridRangeCommand.ExecuteAsync(new(result.ResultId, start, 64));
                var range = Assert.IsType<MusicGridRange>(library.MusicRange);
                Assert.Equal(start, range.Start);
                ids.AddRange(range.Rows.Select(row => Number(row.Key.CatalogId)));
            }
            var grid = GridControl;
            Window.UpdateLayout();
            Assert.Equal(result.ResultId, grid.ResultId);
            Assert.Equal(ids, grid.ItemsSource!.Cast<LibraryView.LibraryDetail>().Select(row => Number(row.Catalog.Id)));
            var picker = view.GetVisualDescendants().OfType<Control>().Any(child =>
                child.IsEffectivelyVisible && AutomationProperties.GetAutomationId(child) == "Library.GroupBy");
            return new([.. result.Groups.Select(group => group.Title)], [.. ids], [.. result.Groups.Select(group => group.Count)], picker,
                result.Sort.Grouping, result.ResultId);
        }

        public QueueGroups ReadQueueGroups() => Dispatcher.UIThread.Invoke(() =>
        {
            var result = Assert.IsType<MusicGridResult>(QueueControl.OwnedSnapshot);
            return new QueueGroups([.. result.Groups.Select(group => group.Title)],
                [.. QueueControl.ItemsSource!.Cast<QueueView.QueueRow>().Select(row => Number(row.Entry.EntryId))],
                [.. result.Groups.Select(group => group.Count)], result.Sort.Grouping);
        });

        public void GroupQueue(CatalogGrouping grouping) => Dispatcher.UIThread.Invoke(() =>
        {
            queue.GroupQueueCommand.Execute(grouping);
            Window.UpdateLayout();
        });

        public int[] ReadPlaybackOrder() => Dispatcher.UIThread.Invoke(() => playback.State!.Queue.Entries.Select(item => Number(item.EntryId)).ToArray());
        public int[] ReadSavedOrder() => Wait(async () =>
        {
            var request = new OpenMusicGrid(savedSurface, CatalogCategory.Tracks, new(PlaylistId: Id(51)), new(CatalogSortKey.PlaylistOrder));
            var stored = Assert.IsType<Outcome<MusicGridResult>.Success>(await dispatcher.QueryAsync(request, new(Guid.NewGuid(), Id(1)), token));
            return stored.Value.Initial.Rows.Select(row => Number(row.Key.OccurrenceId!.Value)).ToArray();
        });
        public QueueCheck[] ReadQueueChecks() => Dispatcher.UIThread.Invoke(() => QueueControl.ItemsSource!.Cast<QueueView.QueueRow>()
            .OrderBy(row => Number(row.Entry.EntryId))
            .Select(row => new QueueCheck(Number(row.Entry.EntryId), Number(row.Entry.TrackId), QueueControl.SelectedItems.Contains(row))).ToArray());

        private GridView ObserveViewport(int start)
        {
            var range = Assert.IsType<MusicGridRange>(library.MusicRange);
            var result = Assert.IsType<MusicGridResult>(library.MusicResult);
            Assert.Equal(start, range.Start);
            return new("MusicGridControl", [], [.. range.Rows.Take(12).Select(row => Number(row.Key.CatalogId))], [], result.ResultId, result.Count);
        }

        private T Wait<T>(Func<Task<T>> action) => Dispatcher.UIThread.InvokeAsync(action).WaitAsync(TimeSpan.FromSeconds(20), token).GetAwaiter().GetResult();

        public void Dispose()
        {
            queue.Dispose();
            draft.Dispose();
            library.Dispose();
        }

        public IReadOnlyList<int> SelectedOccurrences => throw new NotSupportedException();
        public IReadOnlyList<CatalogSortKey> TitleSorts => throw new NotSupportedException();
        public IReadOnlyList<double> TitleResizes => throw new NotSupportedException();
        public IReadOnlyList<RowActivation> Activations => throw new NotSupportedException();
        public IReadOnlyList<RatingGesture> RatingGestures => throw new NotSupportedException();
        public IReadOnlyList<ReorderGesture> ReorderCommands => throw new NotSupportedException();
        public RatingTarget? FocusRating(int occurrence) => throw new NotSupportedException();
        public void ClickRatingStar(int occurrence, int stars) => throw new NotSupportedException();
        public void PressRatingKey(int stars) => throw new NotSupportedException();
        public double ResizeTitle(double width, double fontSize, double padding) => throw new NotSupportedException();
        public void Select(int[] occurrenceIds) => throw new NotSupportedException();
        public int Activate(int occurrenceId) => throw new NotSupportedException();
        public void BeginSelectionDrag() => throw new NotSupportedException();
        public int[] ReadDragSelection() => throw new NotSupportedException();
        public int[] ReadStoredOrder() => throw new NotSupportedException();
        public bool ReorderByDrag(int occurrence, int before) => throw new NotSupportedException();
        public void SetReorderGrouping(CatalogGrouping grouping) => throw new NotSupportedException();
    }
}
