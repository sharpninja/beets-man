using System.Collections.Immutable;
using System.Threading.Channels;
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
using Microsoft.Extensions.Logging;
using Xunit;
using static BeetsMan.Desktop.Tests.RetainedMusicDatasetAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Drives sibling artist and album drilldowns through the mounted Library and its scoped recovery.</summary>
/// <remarks>2026-12-15: FR-LIBRARY-001#ac-browse and FR-DESKTOPNAV-001#ac-latest-navigation bind the same TEST-MUSICGRID-001 assertions to visible rows.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
[Trait("Category", "Integration")]
public sealed class RetainedMusicDatasetScreenTests
{
    [Theory]
    [InlineData("artist")]
    [InlineData("album")]
    public async Task SiblingDrilldownRetainsOnlyItsOwnVisibleRows(string scenario)
    {
        var token = TestContext.Current.CancellationToken;
        var paths = Cases(scenario);
        var artist = string.Equals(scenario, "artist", StringComparison.Ordinal);
        var catalog = new SiblingCatalog(paths, artist);
        var log = new NavigationLog();
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var dispatcher = new RequestDispatcher.Builder().RegisterQuery<OpenMusicGrid, MusicGridResult>(catalog)
                .RegisterCommand<EnqueueTracks, PlaybackState>(catalog).Build();
            var service = new PresentationServices(dispatcher, new AvaloniaUiScheduler(), logger: log);
            var playback = new PlaybackPresentation(Guid.NewGuid());
            using var model = new LibraryViewModel(service, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(service, Guid.NewGuid(), playback);
            var view = new LibraryView(model, draft);
            var window = new Window { Width = 1180, Height = 720, Content = view };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, _) =>
            {
                async Task ClickAsync(string id)
                {
                    window.UpdateLayout();
                    var deadline = DateTime.UtcNow.AddSeconds(8);
                    var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                    var node = Assert.Single(tree.Nodes, item => item.AutomationId == id && item.IsVisible && item.IsEnabled);
                    var clicked = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
                    Assert.True(clicked.Succeeded, clicked.Message);
                }

                T Find<T>(string id) where T : Control => Assert.Single(view.GetVisualDescendants().OfType<T>(),
                    item => AutomationProperties.GetAutomationId(item) == id);

                var primary = artist ? CatalogGrouping.Artist : CatalogGrouping.Album;
                await ClickAsync(artist ? "Library.Artists" : "Library.Albums");
                await Assert.IsAssignableFrom<Task>(model.NavigateLibraryGroupCommand.ExecutionTask).WaitAsync(token);
                Assert.Equal(primary, model.MusicResult?.Sort.Grouping);
                Assert.Equal("Grouped track", Assert.Single(model.Page!.Rows).Title);

                var grid = Find<DataGrid>("Library.Details");
                Assert.IsType<DataGridCollectionView>(grid.ItemsSource);
                var play = Find<Button>("Library.PlaySelection");
                var queue = Find<Button>("Library.AddToQueue");
                var status = Find<TextBlock>("Library.Status");
                var retryButton = Find<Button>("Library.RetryCatalog");
                var listId = artist ? "Library.ArtistList" : "Library.AlbumList";
                var drillId = artist ? "SCR06.C01" : "SCR07.C01";
                var drillCommand = artist ? model.OpenMusicArtistCommand : model.OpenMusicAlbumCommand;

                async Task<(HeldRead Query, Task Operation)> DrillAsync(Dataset destination)
                {
                    await ClickAsync(listId);
                    await Assert.IsAssignableFrom<Task>(model.OpenMusicGridCommand.ExecutionTask).WaitAsync(token);
                    VerifyEntitySchema(model.HasActionableMusicResult,
                        grid.Columns.FirstOrDefault()?.Header as string, artist ? "Artist" : "Album");
                    var id = destination.Filter.ArtistId ?? destination.Filter.AlbumId;
                    grid.SelectedItem = Assert.Single(grid.ItemsSource!.Cast<LibraryView.LibraryDetail>(), row => row.Catalog.Id == id);
                    await ClickAsync(drillId);
                    var current = await catalog.WaitForReadAsync(token);
                    Assert.Equal(destination.Category, current.Query.Category);
                    Assert.Equal(destination.Filter, current.Query.Filter);
                    return (current, Assert.IsAssignableFrom<Task>(drillCommand.ExecutionTask));
                }

                async Task<HeldRead> RetryAsync(HeldRead failed)
                {
                    Assert.True(retryButton.IsEffectivelyVisible && retryButton.IsEffectivelyEnabled);
                    Assert.Equal(FailureCode, status.Text);
                    await ClickAsync("Library.RetryCatalog");
                    var repeated = await catalog.WaitForReadAsync(token);
                    Assert.Equal(failed.Query, repeated.Query);
                    Assert.NotEqual(failed.Context.CorrelationId, repeated.Context.CorrelationId);
                    return repeated;
                }

                Projection Observe()
                {
                    window.UpdateLayout();
                    var rows = grid.GetVisualDescendants().OfType<DataGridRow>()
                        .Where(row => row.IsEffectivelyVisible && row.DataContext is LibraryView.LibraryDetail { IsLoaded: true })
                        .Select(row => ((LibraryView.LibraryDetail)row.DataContext!).Catalog.Title)
                        .ToArray();
                    return new(model.MusicResult?.ResultId, rows.SingleOrDefault(), model.HasActionableMusicResult,
                        model.CurrentNativeSelection(entire: true) is not null, model.Failure?.Code);
                }

                async Task SettleAsync(int accepted)
                {
                    var id = Result(accepted).Result;
                    for (var attempt = 0; attempt < 160 && (model.MusicResult?.ResultId != id || !model.HasActionableMusicResult); attempt++)
                        await Task.Delay(15, token);
                    Assert.Equal(id, model.MusicResult?.ResultId);
                    Assert.True(model.HasActionableMusicResult);
                }

                var first = await DrillAsync(paths.First);
                first.Query.Accept(0);
                await first.Operation.WaitAsync(token);
                var firstView = Observe();

                var next = await DrillAsync(paths.Second);
                var pending = Observe();
                Assert.False(play.IsEffectivelyEnabled);
                Assert.False(queue.IsEffectivelyEnabled);
                next.Query.Fail();
                await next.Operation.WaitAsync(token);
                var failed = Observe();
                Assert.False(play.IsEffectivelyEnabled);
                Assert.False(queue.IsEffectivelyEnabled);

                var repeated = await RetryAsync(next.Query);
                repeated.Accept(1);
                await SettleAsync(1);
                var secondView = Observe();
                grid.SelectedItem = Assert.Single(grid.ItemsSource!.Cast<LibraryView.LibraryDetail>());
                Assert.True(play.IsEffectivelyEnabled);
                Assert.True(queue.IsEffectivelyEnabled);
                await ClickAsync(artist ? "SCR07.C02" : "Library.PlaySelection");
                var dispatched = await catalog.Playback.Reader.ReadAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(8), token);
                Assert.Equal(artist ? EnqueueMode.Append : EnqueueMode.PlayNow, dispatched.Mode);
                Assert.Equal(PlayableTracks(paths.Second.Category, 1).AsEnumerable(), dispatched.OrderedTrackIds);

                var old = await DrillAsync(paths.First);
                var revisiting = Observe();
                var latest = await DrillAsync(paths.Second);
                Assert.True(old.Query.Token.IsCancellationRequested);
                var sorting = model.SortMusicGridCommand.ExecuteAsync(new CatalogSort(CatalogSortKey.Artist, Descending: true));
                var sorted = await catalog.WaitForReadAsync(token);
                Assert.Equal(paths.Second.Filter, sorted.Query.Filter);
                Assert.Equal(new CatalogSort(CatalogSortKey.Artist, Descending: true), sorted.Query.Sort);
                var returning = Observe();
                old.Query.Accept(0);
                latest.Query.Accept(1);
                await old.Operation.WaitAsync(token);
                await latest.Operation.WaitAsync(token);
                var afterLate = Observe();
                sorted.Fail();
                await sorting.WaitAsync(token);
                var failedReturning = Observe();
                Assert.False(play.IsEffectivelyEnabled);
                Assert.False(queue.IsEffectivelyEnabled);
                var recovery = await RetryAsync(sorted);
                recovery.Accept(2);
                await SettleAsync(2);
                Verify(paths, new(firstView, pending, failed, secondView, revisiting, returning,
                    afterLate, failedReturning, true, Observe(), [.. log.Destinations]));
                RemoteControlIntegrationTests.CaptureEvidence(window, $"retained-sibling-{scenario}.png");
            }, token);
            return true;
        }, token);
    }

    private sealed class SiblingCatalog((Dataset First, Dataset Second) paths, bool artist) :
        IQueryHandler<OpenMusicGrid, MusicGridResult>, ICommandHandler<EnqueueTracks, PlaybackState>
    {
        private readonly Channel<HeldRead> reads = Channel.CreateUnbounded<HeldRead>();
        internal Channel<EnqueueTracks> Playback { get; } = Channel.CreateUnbounded<EnqueueTracks>();

        internal Task<HeldRead> WaitForReadAsync(CancellationToken token) =>
            reads.Reader.ReadAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(8), token);

        public Task<Outcome<MusicGridResult>> HandleAsync(OpenMusicGrid query, RequestContext context, CancellationToken token)
        {
            if (query.Filter.ArtistId.HasValue || query.Filter.AlbumId.HasValue)
            {
                var pending = new HeldRead(query, context, token);
                Assert.True(reads.Writer.TryWrite(pending));
                return pending.Reply.Task;
            }
            if (query.Category == (artist ? CatalogCategory.Artists : CatalogCategory.Albums))
            {
                var first = (paths.First.Filter.ArtistId ?? paths.First.Filter.AlbumId)!.Value;
                var second = (paths.Second.Filter.ArtistId ?? paths.Second.Filter.AlbumId)!.Value;
                return Task.FromResult(Accepted(query, Guid.NewGuid(), [new(first, "First entity", [first]), new(second, "Second entity", [second])]));
            }
            if (query.Sort.Grouping != CatalogGrouping.None)
            {
                var track = Guid.NewGuid();
                return Task.FromResult(Accepted(query, Guid.NewGuid(), [new(track, "Grouped track", [track])]));
            }
            return Task.FromResult(Accepted(query, Guid.NewGuid(), []));
        }

        public Task<Outcome<PlaybackState>> HandleAsync(EnqueueTracks command, CommandContext context, CancellationToken token)
        {
            Assert.True(Playback.Writer.TryWrite(command));
            var entries = command.OrderedTrackIds.Select(track => new QueueEntry(Guid.NewGuid(), track)).ToImmutableArray();
            return Task.FromResult<Outcome<PlaybackState>>(new Outcome<PlaybackState>.Success(new(command.SessionId, 1,
                new(1, entries, false), PlaybackCapabilities.Transport, TransportStatus.Paused)));
        }
    }

    private sealed record HeldRead(OpenMusicGrid Query, RequestContext Context, CancellationToken Token)
    {
        internal TaskCompletionSource<Outcome<MusicGridResult>> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Accept(int order)
        {
            var (id, title) = Result(order);
            Reply.SetResult(Accepted(Query, id, [new(id, title, PlayableTracks(Query.Category, order), Availability: TrackAvailability.Downloaded)]));
        }
        internal void Fail() => Reply.SetResult(new Outcome<MusicGridResult>.DependencyFailure(FailureCode, Retryable: true));
    }

    private static ImmutableArray<Guid> PlayableTracks(CatalogCategory category, int order) =>
        category == CatalogCategory.Albums
            ? [new(8040 + order, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0), new(8050 + order, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0)]
            : [Result(order).Result];

    private static Outcome<MusicGridResult> Accepted(OpenMusicGrid request, Guid id, ImmutableArray<CatalogRow> records)
    {
        var rows = records.Select((row, index) => new MusicGridRow(new(row.Id), row) { Offset = index }).ToImmutableArray();
        ImmutableArray<MusicGridGroup> groups = request.Sort.Grouping == CatalogGrouping.None || rows.IsEmpty
            ? [] : [new(0, "Group", 0, rows.Length)];
        return new Outcome<MusicGridResult>.Success(new(id, request.SurfaceId, request.Category, request.Filter, request.Sort,
            1, rows.Length, groups, new(id, 0, rows), IsOffline: false));
    }

    private sealed class NavigationLog : ILogger
    {
        internal List<string> Destinations { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (state is IEnumerable<KeyValuePair<string, object?>> fields && fields.ToDictionary() is var values &&
                values.GetValueOrDefault("FailureCode") is string code && string.Equals(code, FailureCode, StringComparison.Ordinal) &&
                values.GetValueOrDefault("Destination") is string destination)
                Destinations.Add(destination);
        }
    }
}
