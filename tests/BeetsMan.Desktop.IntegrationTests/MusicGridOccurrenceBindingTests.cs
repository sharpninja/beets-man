using System.Collections.Immutable;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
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

/// <summary>Checks the rendered three-row track fixture and activates the exact sorted occurrence in every grid host.</summary>
/// <remarks>2026-12-04: Bind the accepted TEST-MUSICGRID-001 track numbers and occurrence assertions to the mounted views.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
[Trait("Category", "Integration")]
public sealed class MusicGridOccurrenceBindingTests
{
    [Theory]
    [InlineData("Library")]
    [InlineData("Search")]
    [InlineData("SavedPlaylist")]
    [InlineData("PlaylistEditor")]
    [InlineData("Queue")]
    [InlineData("CompactQueue")]
    public async Task MusicGridSharedBehaviorsPreserveDisplayedTrackNumbersAndExactActivation(string area)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var fixture = new OccurrencePorts();
            var bus = ContinuousTestCatalog.Register(new RequestDispatcher.Builder(), fixture)
                .RegisterCommand<CreatePlaylistDraft, PlaylistDraft>(fixture)
                .RegisterCommand<EnqueueTracks, PlaybackState>(fixture)
                .RegisterCommand<PlayQueueEntry, PlaybackState>(fixture).Build();
            var services = new PresentationServices(bus, new AvaloniaUiScheduler());
            var playback = new PlaybackPresentation(fixture.State.SessionId);
            playback.Apply(fixture.State);
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            using var queue = new QueueViewModel(services, playback);
            var queueArea = area is "Queue" or "CompactQueue";
            var editor = area == "PlaylistEditor";
            var saved = area == "SavedPlaylist";
            var detail = !queueArea && !editor;
            Control root = queueArea ? new QueueView(queue, draft, fixture.ReadTrack, area == "CompactQueue", static () => { }, library) :
                new LibraryView(library, draft);
            var window = new Window { Content = root, Width = 1700, Height = 550 };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (remote, headers, deadline) =>
            {
                var category = area == "Search" ? CatalogCategory.Search : area == "Library" ? CatalogCategory.Library : CatalogCategory.Tracks;
                var sort = saved ? CatalogSortKey.PlaylistOrder : CatalogSortKey.Artist;
                await library.OpenMusicGridCommand.ExecuteAsync(
                    new(category, new(editor ? "Editor" : null, PlaylistId: saved ? fixture.PlaylistId : null), new(sort)));
                if (editor)
                    await draft.NewCommand.ExecuteAsync(null);
                await Settle();

                var id = queueArea ? "Queue.Order" : editor ? "Library.Playlist.Order" : "Library.Details";
                var snapshot = await remote.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                Assert.Single(snapshot.Nodes, node => node.AutomationId == id && node.IsVisible);
                var grid = Assert.Single(root.GetVisualDescendants().OfType<DataGrid>(),
                    control => AutomationProperties.GetAutomationId(control) == id && control.IsEffectivelyVisible);
                if (detail)
                {
                    var columns = grid.Columns.Select(column => column.Header!.ToString()!.TrimEnd(' ', '↑', '↓'));
                    Assert.Equal(new[] { "#", "Title", "Length", "Rating", "Contributing artist", "Album", "Genre" }, columns);
                    Assert.Equal(new[] { "7", "", "7" }, DisplayedNumbers());
                }
                Assert.Equal(new[] { 11, 12, 13 }, Rows().Select(Occurrence));

                var title = queueArea ? "Track" : "Title";
                var header = Assert.Single(grid.GetVisualDescendants().OfType<DataGridColumnHeader>(), control => Equals(control.Content, title));
                Tap(PointIn(header, Math.Min(60, header.Bounds.Width / 2)));
                if (detail)
                    await Assert.IsAssignableFrom<Task>(library.SortMusicGridCommand.ExecutionTask).WaitAsync(token);
                await Settle();
                Assert.Equal(new[] { 12, 11, 13 }, Rows().Select(Occurrence));
                if (detail)
                    Assert.Equal(new[] { "", "7", "7" }, DisplayedNumbers());

                grid.SelectedItems.Clear();
                grid.SelectedItems.Add(Rows()[0]);
                grid.SelectedItems.Add(Rows()[2]);
                Assert.Equal(new[] { 12, 13 }, Rows().Where(grid.SelectedItems.Contains).Select(Occurrence));
                var target = Assert.Single(VisibleRows(), line => Occurrence(line.DataContext!) == 13);
                var cell = Assert.Single(target.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "Zulu");
                var point = PointIn(cell, Math.Min(18, cell.Bounds.Width / 2));
                Tap(point);
                Tap(point);
                var activation = queueArea ? queue.PlayEntryCommand.ExecutionTask : library.PlayMusicOccurrenceCommand.ExecutionTask;
                await Assert.IsAssignableFrom<Task>(activation).WaitAsync(token);
                if (queueArea)
                    Assert.Equal(Id(13), Assert.Single(fixture.Played).EntryId);
                else
                {
                    var request = Assert.Single(fixture.Enqueued);
                    var track = saved || editor ? Id(8) : Id(13);
                    Assert.Equal(new MusicGridRowKey(track, saved || editor ? Id(13) : null), request.SourceOccurrence);
                    Assert.Equal(new[] { track }, request.OrderedTrackIds);
                    Assert.Equal(EnqueueMode.PlayNow, request.Mode);
                }
                Assert.Equal(new[] { Id(11), Id(12), Id(13) }, playback.State!.Queue.Entries.Select(entry => entry.EntryId));
                if (editor)
                    Assert.Equal(new[] { Id(11), Id(12), Id(13) }, draft.Draft!.Entries.Select(entry => entry.EntryId));

                object[] Rows() => grid.ItemsSource!.Cast<object>().ToArray();
                IEnumerable<DataGridRow> VisibleRows() => grid.GetVisualDescendants().OfType<DataGridRow>()
                    .Where(row => row.Index >= 0 && row.DataContext is not null && row.IsEffectivelyVisible).OrderBy(row => row.Index);
                string[] DisplayedNumbers() => [.. VisibleRows().Select(row =>
                    row.GetVisualDescendants().OfType<DataGridCell>().Where(cell => cell.IsEffectivelyVisible && cell.Bounds.Width > 0)
                        .MinBy(cell => cell.TranslatePoint(default, row)?.X)!
                        .GetVisualDescendants().OfType<TextBlock>().Single().Text ?? string.Empty)];
                Point PointIn(Control control, double x) => Assert.IsType<Point>(
                    control.TranslatePoint(new Point(x, control.Bounds.Height / 2), window));
                void Tap(Point point)
                {
                    window.MouseDown(point, MouseButton.Left);
                    window.MouseUp(point, MouseButton.Left);
                }
                async Task Settle()
                {
                    await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                    window.UpdateLayout();
                }
            }, token);
            return true;
        }, token);
    }

    private static int Occurrence(object item) => BitConverter.ToInt32((item switch
    {
        LibraryView.LibraryDetail row => row.Catalog.PlaylistEntryId ?? row.Catalog.Id,
        LibraryView.PlaylistLine row => row.Entry.EntryId,
        QueueView.QueueRow row => row.Entry.EntryId,
        _ => throw new InvalidOperationException("Expected an occurrence in the shared music grid.")
    }).ToByteArray());

    private static Guid Id(int number) => new(number, 62, 0, 0, 0, 0, 0, 0, 0, 0, 0);

    private sealed class OccurrencePorts : IQueryHandler<BrowseCatalog, CatalogPage>, ICommandHandler<CreatePlaylistDraft, PlaylistDraft>,
        ICommandHandler<EnqueueTracks, PlaybackState>, ICommandHandler<PlayQueueEntry, PlaybackState>
    {
        private static readonly ImmutableArray<QueueEntry> Entries = [new(Id(11), Id(8)), new(Id(12), Id(9)), new(Id(13), Id(8))];
        internal Guid PlaylistId { get; } = Guid.NewGuid();
        internal PlaybackState State { get; } = new(Guid.NewGuid(), 1, new QueueSnapshot(1, Entries, false),
            PlaybackCapabilities.Transport, TransportStatus.Paused);
        internal List<EnqueueTracks> Enqueued { get; } = [];
        internal List<PlayQueueEntry> Played { get; } = [];

        internal CatalogRow ReadTrack(Guid track) => new(track, track == Id(9) || track == Id(12) ? "Alpha" : "Zulu",
            [track], TrackNumber: track == Id(9) || track == Id(12) ? null : 7, Availability: TrackAvailability.Downloaded);

        public Task<Outcome<CatalogPage>> HandleAsync(BrowseCatalog request, RequestContext context, CancellationToken token)
        {
            var rows = request.Filter.PlaylistId == PlaylistId
                ? Entries.Select(entry => ReadTrack(entry.TrackId) with { PlaylistEntryId = entry.EntryId })
                : request.Filter.Text == "Editor" ? new[] { ReadTrack(Id(8)), ReadTrack(Id(9)) } :
                    Enumerable.Range(11, 3).Select(number => ReadTrack(Id(number)));
            if (request.Sort.Key == CatalogSortKey.Title)
                rows = rows.OrderBy(row => row.Title, StringComparer.Ordinal);
            return Value(new CatalogPage(request.Category, request.Filter, request.Sort, 1, [.. rows]));
        }

        public Task<Outcome<PlaylistDraft>> HandleAsync(CreatePlaylistDraft command, CommandContext context, CancellationToken token) =>
            Value(new PlaylistDraft(Guid.NewGuid(), 1, "Occurrence fixture",
                [.. Entries.Select(entry => new PlaylistEntry(entry.EntryId, entry.TrackId))], null));

        public Task<Outcome<PlaybackState>> HandleAsync(EnqueueTracks command, CommandContext context, CancellationToken token)
        {
            Enqueued.Add(command);
            return Value(State with { Revision = 2 });
        }

        public Task<Outcome<PlaybackState>> HandleAsync(PlayQueueEntry command, CommandContext context, CancellationToken token)
        {
            Played.Add(command);
            return Value(State with { Revision = 2 });
        }

        private static Task<Outcome<T>> Value<T>(T result) => Task.FromResult<Outcome<T>>(new Outcome<T>.Success(result));
    }
}
