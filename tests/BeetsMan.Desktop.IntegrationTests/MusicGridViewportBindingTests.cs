using System.Collections.Immutable;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises the shared control's viewport, manual width and exact rating routes on each real host.</summary>
/// <remarks>2026-12-04: Keep the accepted 137-row viewport fixture and verify both rating input paths for TEST-MUSICGRID-001.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
[Trait("Category", "Integration")]
public sealed class MusicGridViewportBindingTests
{
    [Theory]
    [InlineData("Library")]
    [InlineData("Search")]
    [InlineData("SavedPlaylist")]
    [InlineData("PlaylistEditor")]
    [InlineData("Queue")]
    [InlineData("CompactQueue")]
    public async Task MusicGridSharedBehaviorsRetainsViewportState(string area)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var fixture = new ViewportPorts();
            var bus = ContinuousTestCatalog.Register(new RequestDispatcher.Builder(), fixture)
                .RegisterCommand<SetTrackRating, TrackRatingState>(fixture).RegisterCommand<CreatePlaylistDraft, PlaylistDraft>(fixture).Build();
            var services = new PresentationServices(bus, new AvaloniaUiScheduler());
            var playback = new PlaybackPresentation(Guid.NewGuid());
            playback.Apply(new(playback.SessionId, 1, new QueueSnapshot(1, fixture.Entries, false),
                PlaybackCapabilities.Transport, TransportStatus.Paused));
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            using var queue = new QueueViewModel(services, playback);
            var localQueue = area is "Queue" or "CompactQueue";
            var editor = area == "PlaylistEditor";
            Control root = localQueue ? new QueueView(queue, draft, fixture.ReadTrack, area == "CompactQueue", static () => { }, library) :
                new LibraryView(library, draft);
            var window = new Window { Content = root, Width = 1580, Height = 650 };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (remote, headers, deadline) =>
            {
                var category = area == "Search" ? CatalogCategory.Search : area == "Library" ? CatalogCategory.Library : CatalogCategory.Tracks;
                var filter = new CatalogFilter("Match", PlaylistId: area == "SavedPlaylist" ? fixture.Playlist : null);
                await library.OpenMusicGridCommand.ExecuteAsync(new(category, filter, new(CatalogSortKey.TrackNumber)));
                if (localQueue || editor)
                {
                    // Populate the originating Library's rating metadata for the accepted local list.
                    var opened = Assert.IsType<MusicGridResult>(library.MusicResult);
                    foreach (var offset in new[] { 64, 128, 0 })
                        await library.ShowMusicGridRangeCommand.ExecuteAsync(new(opened.ResultId, offset, 64));
                    if (editor)
                        await draft.NewCommand.ExecuteAsync(null);
                }

                var id = localQueue ? "Queue.Order" : editor ? "Library.Playlist.Order" : "Library.Details";
                var tree = await remote.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                Assert.Single(tree.Nodes, node => node.AutomationId == id && node.IsVisible);
                var grid = Assert.Single(root.GetVisualDescendants().OfType<DataGrid>(), control => AutomationProperties.GetAutomationId(control) == id);
                await Settle();
                var openedResult = CurrentResult().ResultId;
                var titleColumn = Assert.Single(grid.Columns, column => Equals(column.Header, localQueue ? "Track" : "Title"));
                var titleHeader = Header(titleColumn);
                Tap(titleHeader, titleHeader.Bounds.Width / 2);
                if (!localQueue && !editor)
                    await Assert.IsAssignableFrom<Task>(library.SortMusicGridCommand.ExecutionTask).WaitAsync(token);
                await Settle();
                var result = CurrentResult();
                Assert.NotEqual(openedResult, result.ResultId);
                Assert.Equal(137, result.Count);
                Assert.Equal(Enumerable.Range(1126, 12).Reverse(), result.Initial.Rows.Take(12).Select(row => Number(row.Key.CatalogId)));
                if (localQueue || editor)
                    Assert.IsType<Outcome<MusicGridRange>.Conflict>(ReadLocal(new(result.SurfaceId, openedResult, 0, 12)));

                titleHeader = Header(titleColumn);
                var edge = Assert.IsType<Point>(titleHeader.TranslatePoint(new Point(titleHeader.Bounds.Width - 1, titleHeader.Bounds.Height / 2), window));
                var wider = new Point(edge.X + 45, edge.Y);
                var initialWidth = titleColumn.ActualWidth;
                window.MouseDown(edge, MouseButton.Left);
                window.MouseMove(wider, RawInputModifiers.LeftMouseButton);
                window.MouseUp(wider, MouseButton.Left);
                await Settle();
                var width = titleColumn.ActualWidth;
                Assert.True(width > initialWidth + 20);
                var rows = grid.ItemsSource!.Cast<object>().ToArray();
                grid.SelectedItems.Clear();
                grid.SelectedItems.Add(rows[0]);
                grid.SelectedItems.Add(rows[2]);
                int[] selected = [1137, 1135];

                foreach (var start in new[] { 108, 0 })
                {
                    var current = CurrentResult();
                    Assert.Equal(result.ResultId, current.ResultId);
                    Assert.Equal(137, current.Count);
                    if (!localQueue && !editor)
                        await library.ShowMusicGridRangeCommand.ExecuteAsync(new(current.ResultId, start, 12));
                    rows = grid.ItemsSource!.Cast<object>().ToArray();
                    var expected = Enumerable.Range(1126 - start, 12).Reverse().ToArray();
                    Assert.Equal(expected, rows.Skip(start).Take(12).Select(item => Number(RowKeyFor(item).CatalogId)));
                    Assert.Equal(selected, rows.Where(grid.SelectedItems.Contains).Select(item => Number(RowKeyFor(item).CatalogId)));
                    Assert.InRange(titleColumn.ActualWidth, width - 0.5, width + 0.5);
                    if (localQueue || editor)
                    {
                        var range = Assert.IsType<Outcome<MusicGridRange>.Success>(
                            ReadLocal(new(result.SurfaceId, result.ResultId, start, 12))).Value;
                        Assert.Equal(expected, range.Rows.Select(item => Number(item.Key.OccurrenceId!.Value)));
                        var selectedKeys = grid.SelectedItems.Cast<object>().Select(RowKeyFor).ToImmutableArray();
                        var selection = Assert.IsType<Outcome<MusicGridSelection>.Success>(
                            ResolveLocal(new(result.SurfaceId, result.ResultId, selectedKeys, []))).Value;
                        Assert.Equal(selected, selection.Rows.Select(item => Number(item.Key.OccurrenceId!.Value)));
                    }

                    var ratingColumn = Assert.Single(grid.Columns, column => Equals(column.Header, "Rating"));
                    var target = rows[start];
                    grid.ScrollIntoView(rows[start == 0 ? 0 : start + 4], ratingColumn);
                    await Settle();
                    var key = RowKeyFor(target);
                    var star = RealizedStar(key);
                    var center = Assert.IsType<Point>(star.TranslatePoint(new Point(star.Bounds.Width / 2, star.Bounds.Height / 2), window));
                    window.MouseMove(center);
                    Assert.True(star.IsPointerOver, $"{area} rating star at row {start} at {center} must be pointer-accessible.");
                    Tap(star, star.Bounds.Width / 2);
                    await Assert.IsAssignableFrom<Task>(library.SetRatingCommand.ExecutionTask).WaitAsync(token);
                    await Settle();
                    Assert.True(RealizedStar(key).Focus());
                    window.KeyPress(Key.D5, RawInputModifiers.None, PhysicalKey.Digit5, "5");
                    window.KeyRelease(Key.D5, RawInputModifiers.None, PhysicalKey.Digit5, "5");
                    await Assert.IsAssignableFrom<Task>(library.SetRatingCommand.ExecutionTask).WaitAsync(token);
                    var written = fixture.Writes.TakeLast(2).ToArray();
                    Assert.Equal(new int?[] { 4, 5 }, written.Select(item => item.Rating));
                    Assert.All(written, write =>
                    {
                        Assert.Equal(key.CatalogId, write.TrackId);
                        Assert.Equal(key.OccurrenceId ?? key.CatalogId, write.SourceOccurrenceId);
                    });
                    RemoteControlIntegrationTests.CaptureEvidence(window, $"slice-002-{area}-viewport-rating-{start}.png");
                }

                MusicGridResult CurrentResult() => grid switch
                {
                    MusicGridControl<QueueView.QueueRow> local => local.OwnedSnapshot!,
                    MusicGridControl<LibraryView.PlaylistLine> local => local.OwnedSnapshot!,
                    MusicGridControl<LibraryView.LibraryDetail> => library.MusicResult!,
                    _ => throw new InvalidOperationException("The workspace did not mount the shared music grid.")
                };
                Outcome<MusicGridRange> ReadLocal(ReadMusicGridRange query) => grid switch
                {
                    MusicGridControl<QueueView.QueueRow> local => local.ReadOwnedRange(query),
                    MusicGridControl<LibraryView.PlaylistLine> local => local.ReadOwnedRange(query),
                    _ => throw new InvalidOperationException("Only a Queue or draft can read its retained result locally.")
                };
                Outcome<MusicGridSelection> ResolveLocal(ResolveMusicGridSelection query) => grid switch
                {
                    MusicGridControl<QueueView.QueueRow> local => local.ResolveOwnedSelection(query),
                    MusicGridControl<LibraryView.PlaylistLine> local => local.ResolveOwnedSelection(query),
                    _ => throw new InvalidOperationException("Only a Queue or draft can resolve its occurrence selection locally.")
                };
                Button RealizedStar(MusicGridRowKey key)
                {
                    var line = Assert.Single(grid.GetVisualDescendants().OfType<DataGridRow>(),
                        row => row.DataContext is { } item && RowKeyFor(item) == key && row.IsEffectivelyVisible);
                    return Assert.Single(line.GetVisualDescendants().OfType<Button>(), button =>
                        button.IsEffectivelyVisible && button.IsEffectivelyEnabled &&
                        button.CommandParameter is SetTrackRating { Rating: 4 });
                }
                DataGridColumnHeader Header(DataGridColumn column) => Assert.Single(grid.GetVisualDescendants().OfType<DataGridColumnHeader>(),
                    control => Equals(control.Content, column.Header));
                void Tap(Control target, double x)
                {
                    var point = Assert.IsType<Point>(target.TranslatePoint(new Point(x, target.Bounds.Height / 2), window));
                    window.MouseDown(point, MouseButton.Left);
                    window.MouseUp(point, MouseButton.Left);
                }
                async Task Settle()
                {
                    await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                    window.UpdateLayout();
                }
            }, token, maxSnapshotBytes: 16 * 1024 * 1024);
            return true;
        }, token);
    }

    private static MusicGridRowKey RowKeyFor(object row) => row switch
    {
        LibraryView.LibraryDetail catalog => new(catalog.Catalog.Id, catalog.Catalog.PlaylistEntryId),
        LibraryView.PlaylistLine draft => new(draft.Entry.TrackId, draft.Entry.EntryId),
        QueueView.QueueRow queue => new(queue.Entry.TrackId, queue.Entry.EntryId),
        _ => throw new InvalidOperationException()
    };

    private static Guid Id(int number) => new(number, 61, 0, 0, 0, 0, 0, 0, 0, 0, 0);
    private static int Number(Guid id) => BitConverter.ToInt32(id.ToByteArray());

    private sealed class ViewportPorts : IQueryHandler<BrowseCatalog, CatalogPage>, ICommandHandler<SetTrackRating, TrackRatingState>,
        ICommandHandler<CreatePlaylistDraft, PlaylistDraft>
    {
        private readonly Dictionary<Guid, CatalogRow> tracks = Enumerable.Range(1, 137).ToDictionary(index => Id(1000 + index),
            index => new CatalogRow(Id(1000 + index), $"Match {138 - index:D3}", [Id(1000 + index)], TrackNumber: index,
                Availability: TrackAvailability.Downloaded) { TrackRevision = 1 });
        internal Guid Playlist { get; } = Guid.NewGuid();
        internal ImmutableArray<QueueEntry> Entries => [.. tracks.Keys.Select(track => new QueueEntry(track, track))];
        internal List<SetTrackRating> Writes { get; } = [];
        internal CatalogRow? ReadTrack(Guid track) => tracks.GetValueOrDefault(track);

        public Task<Outcome<CatalogPage>> HandleAsync(BrowseCatalog request, RequestContext context, CancellationToken token)
        {
            var ordered = request.Sort.Key == CatalogSortKey.Title ? tracks.Values.OrderBy(row => row.Title, StringComparer.Ordinal) :
                tracks.Values.OrderBy(row => row.TrackNumber);
            var rows = ordered.Select(row => request.Filter.PlaylistId is not null ? row with { PlaylistEntryId = row.Id } : row);
            return Value(new CatalogPage(request.Category, request.Filter, request.Sort, 1, rows.ToImmutableArray()));
        }

        public Task<Outcome<PlaylistDraft>> HandleAsync(CreatePlaylistDraft command, CommandContext context, CancellationToken token) =>
            Value(new PlaylistDraft(Guid.NewGuid(), 1, "Viewport fixture", [.. tracks.Keys.Select(track => new PlaylistEntry(track, track))], null));

        public Task<Outcome<TrackRatingState>> HandleAsync(SetTrackRating command, CommandContext context, CancellationToken token)
        {
            var track = tracks[command.TrackId];
            Assert.Equal(track.TrackRevision, command.ExpectedTrackRevision);
            var updated = track with { Rating = command.Rating, TrackRevision = track.TrackRevision + 1 };
            tracks[command.TrackId] = updated;
            Writes.Add(command);
            return Value(new TrackRatingState(track.Id, updated.Rating, updated.TrackRevision));
        }

        private static Task<Outcome<T>> Value<T>(T result) => Task.FromResult<Outcome<T>>(new Outcome<T>.Success(result));
    }
}
