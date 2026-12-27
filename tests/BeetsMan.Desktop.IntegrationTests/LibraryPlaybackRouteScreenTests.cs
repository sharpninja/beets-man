using System.Collections.Immutable;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Checks the approved catalog navigation and selection-to-playback transition through the Library.</summary>
/// <remarks>2026-11-27: Cover STB03-2, STB03-3 and STB03-6 for FR-LIBRARY-001#ac-browse, FR-PLAYER-001#ac-transport and TEST-LIBRARY-002.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class LibraryPlaybackRouteScreenTests
{
    private static readonly Guid Artist = new("03030000-0000-0000-0000-000000000001");
    private static readonly Guid Album = new("03030000-0000-0000-0000-000000000002");
    private static readonly Guid Harbor = new("03030000-0000-0000-0000-000000000003");
    private static readonly Guid Night = new("03030000-0000-0000-0000-000000000004");
    private static readonly Guid Previous = new("03030000-0000-0000-0000-000000000005");
    private static readonly Guid HarborEntry = new("03030000-0000-0000-0000-000000000006");
    private static readonly Guid NightEntry = new("03030000-0000-0000-0000-000000000007");
    private static readonly CatalogSort Sort = new(CatalogSortKey.TrackNumber);
    private static readonly ImmutableArray<CatalogRow> Tracks =
    [
        new(Harbor, "Harbor Lights", [Harbor], Artist: "Lena Vale", Album: "Northern Lines", Availability: TrackAvailability.Downloaded),
        new(Night, "Night Crossing", [Night], Artist: "Lena Vale", Album: "Northern Lines", Availability: TrackAvailability.Downloaded)
    ];

    /// <summary>Drives the artist, album and playback buttons and preserves newer Library navigation.</summary>
    /// <remarks>2026-12-26: FR-LIBRARY-001#ac-browse gives each mounted navigation click a fresh deadline after a catalog or queue operation, preserving the frozen TEST-LIBRARY-002 assertions for the acknowledged route and selection.</remarks>
    [Theory]
    [InlineData("accepted", "correct", null)]
    [InlineData("failed", "correct", null)]
    [InlineData("newer browse", "correct", null)]
    [InlineData("queue album", "correct", null)]
    [InlineData("accepted", "early navigation", "Now Playing must wait for the playback result")]
    [InlineData("failed", "ignore failure", "A failed start must stay in the Library")]
    [InlineData("newer browse", "override browse", "A late start must preserve the newer Search view")]
    [InlineData("accepted", "clipped artist", "The Album artist column must remain readable")]
    [InlineData("accepted", "production", null)]
    [InlineData("failed", "production", null)]
    [InlineData("newer browse", "production", null)]
    [InlineData("newer sort", "production", null)]
    [InlineData("queue album", "production", null)]
    [Trait("Category", "Integration")]
    public async Task OpensNowPlayingOnlyForTheCurrentAcceptedSelection(string outcome, string fixture, string? rejected)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch<bool>(async () =>
        {
            var initial = new ShellState(Guid.NewGuid(), 0, new(Workspace.Library), PresentationMode.Normal,
                PresentationMode.Normal, Guid.NewGuid(), []);
            var port = new RoutePort(initial, outcome == "failed");
            var dispatcher = ContinuousTestCatalog.Register(new RequestDispatcher.Builder(), port)
                .RegisterCommand<EnqueueTracks, PlaybackState>(port)
                .RegisterCommand<NavigateWorkspace, ShellState>(port).Build();
            var services = new PresentationServices(dispatcher, new AvaloniaUiScheduler());
            var playback = new PlaybackPresentation(initial.PlaybackSessionId);
            playback.Apply(port.Before);
            using var shell = new ShellViewModel(services, initial.WindowId, initial);
            using var player = new PlaybackViewModel(services, playback);
            using var queue = new QueueViewModel(services, playback);
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            var root = fixture == "production" ? new LibraryView(library, draft, shell: shell, player: player, queue: queue)
                : BuildMock(library, shell, playback, fixture);
            var window = new Window { Content = root, Width = 1140, Height = 710 };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, _) =>
            {
                T Find<T>(string id) where T : Control => Assert.Single(root.GetVisualDescendants().OfType<T>(),
                    control => AutomationProperties.GetAutomationId(control) == id);
                // 2026-12-24: TEST-LIBRARY-002 keep accepted playback navigation observable after queue and catalog operations.
                async Task Click(string id)
                {
                    var deadline = DateTime.UtcNow.AddSeconds(15);
                    window.UpdateLayout();
                    var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                    var node = Assert.Single(snapshot.Nodes, item => item.AutomationId == id && item.IsVisible && item.IsEnabled);
                    var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
                    Assert.True(result.Succeeded, result.Message);
                }
                async Task Settle(Func<bool> ready)
                {
                    for (var attempt = 0; attempt < 160 && !ready(); attempt++)
                    {
                        await Task.Delay(15, token);
                        window.UpdateLayout();
                    }
                    Assert.True(ready(), "The catalog view did not reach the requested state.");
                }
                DataGrid Details() => Find<DataGrid>("Library.Details");
                LibraryView.LibraryDetail Row(Guid id) => Assert.Single(Details().ItemsSource!.Cast<LibraryView.LibraryDetail>(),
                    row => row.Catalog.Id == id);
                bool QueueVisible() => Find<Control>("Library.Queue.Pane").IsEffectivelyVisible;

                async Task Check()
                {
                    await Click("Library.AlbumList");
                    await Settle(() => library.Page?.Category == CatalogCategory.Albums && Details().ItemsSource is not null);
                    Assert.Equal(new BrowseCatalog(CatalogCategory.Albums, new(), Sort), port.Browses[^1]);
                    Assert.Equal("Northern Lines", Row(Album).Title);

                    await Click("Library.ArtistList");
                    await Settle(() => library.Page?.Category == CatalogCategory.Artists && Details().ItemsSource is not null);
                    Assert.Equal(new BrowseCatalog(CatalogCategory.Artists, new(), Sort), port.Browses[^1]);
                    Details().SelectedItem = Row(Artist);
                    await Click("SCR06.C01");
                    await Settle(() => library.Page?.Filter.ArtistId == Artist && Details().ItemsSource is not null);
                    Assert.Equal(new BrowseCatalog(CatalogCategory.Albums, new(ArtistId: Artist), Sort), port.Browses[^1]);
                    Assert.Equal("Northern Lines", Row(Album).Title);
                    window.UpdateLayout();
                    Assert.True(Details().Columns.Any(column => column.Header is string text &&
                        text.StartsWith("Album artist", StringComparison.Ordinal) && column.ActualWidth >= 120),
                        "The Album artist column must remain readable at its default width.");
                    Assert.True(QueueVisible());

                    Details().SelectedItem = Row(Album);
                    Assert.Equal(Album, Assert.IsType<LibraryView.LibraryDetail>(Details().SelectedItem).Catalog.Id);
                    Assert.True(QueueVisible());
                    if (fixture == "production" && outcome == "accepted")
                        RemoteControlIntegrationTests.CaptureEvidence(window, "library-artist-albums.png");
                    if (outcome == "queue album")
                    {
                        await Click("SCR07.C02");
                        await port.Started.Task.WaitAsync(token);
                        var queued = Assert.Single(port.PlayRequests);
                        Assert.Equal(EnqueueMode.Append, queued.Mode);
                        Assert.Equal(new[] { Harbor, Night }, queued.OrderedTrackIds.ToArray());
                        port.Release.TrySetResult();
                        await Assert.IsAssignableFrom<Task>(library.QueueAlbumCommand.ExecutionTask).WaitAsync(token);
                        Assert.True(QueueVisible());
                        Assert.Empty(port.Navigation);
                        Assert.Equal(Album, Assert.IsType<LibraryView.LibraryDetail>(Details().SelectedItem).Catalog.Id);
                        Assert.Equal(new[] { Previous, HarborEntry, NightEntry }, player.State!.Queue.Entries.Select(entry => entry.EntryId));
                        Assert.Equal(Previous, player.State.ActiveQueueEntryId);
                        return;
                    }
                    await Click("SCR07.C01");
                    await Settle(() => library.Page?.Filter.AlbumId == Album && Details().ItemsSource is not null);
                    Assert.Equal(new BrowseCatalog(CatalogCategory.Tracks, new(AlbumId: Album), Sort), port.Browses[^1]);
                    Assert.True(QueueVisible());
                    Details().SelectedItems.Add(Row(Night));
                    Details().SelectedItems.Add(Row(Harbor));
                    await Click("Library.PlaySelection");
                    await port.Started.Task.WaitAsync(token);
                    await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                    var request = Assert.Single(port.PlayRequests);
                    Assert.Equal(initial.PlaybackSessionId, request.SessionId);
                    Assert.Equal(EnqueueMode.PlayNow, request.Mode);
                    Assert.Equal(new[] { Harbor, Night }, request.OrderedTrackIds.ToArray());
                    Assert.True(port.Navigation.Count == 0 && QueueVisible() &&
                        !Find<Control>("NowPlaying.Workspace").IsEffectivelyVisible,
                        "Now Playing must wait for the playback result.");
                    Assert.False(Find<Button>("Library.PlaySelection").IsEffectivelyEnabled);
                    if (outcome == "newer browse")
                    {
                        await Click("Library.Search");
                        await Settle(() => library.Page?.Category == CatalogCategory.Search);
                    }
                    else if (outcome == "newer sort")
                    {
                        await library.SortMusicGridCommand.ExecuteAsync(new(CatalogSortKey.Title)).WaitAsync(token);
                        await Settle(() => library.Page?.Sort.Key == CatalogSortKey.Title);
                    }
                    port.Release.TrySetResult();
                    await Assert.IsAssignableFrom<Task>(library.PlaySelectionCommand.ExecutionTask).WaitAsync(token);
                    await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                    if (outcome == "failed")
                    {
                        Assert.True(port.Navigation.Count == 0 && shell.State?.Route.Workspace == Workspace.Library && QueueVisible(),
                            "A failed start must stay in the Library.");
                        Assert.Equal("playback-start-failed", Find<TextBlock>("Library.Status").Text);
                        Assert.Equal(port.Before, player.State);
                        return;
                    }
                    Assert.Equal(Harbor, player.State?.ActiveTrackId);
                    Assert.Equal(HarborEntry, player.State?.ActiveQueueEntryId);
                    if (outcome == "newer browse")
                    {
                        Assert.True(port.Navigation.Count == 0 && library.Page?.Category == CatalogCategory.Search && QueueVisible(),
                            "A late start must preserve the newer Search view.");
                        return;
                    }
                    if (outcome == "newer sort")
                    {
                        Assert.Empty(port.Navigation);
                        Assert.Equal(CatalogSortKey.Title, library.Page?.Sort.Key);
                        Assert.Equal(Album, library.Page?.Filter.AlbumId);
                        Assert.True(QueueVisible());
                        return;
                    }
                    await Settle(() => Find<Control>("NowPlaying.Workspace").IsEffectivelyVisible);
                    Assert.Equal(new NavigateWorkspace(initial.WindowId, new(Workspace.NowPlaying)), Assert.Single(port.Navigation));
                    Assert.Equal("Harbor Lights", Find<TextBlock>("Player.NowPlaying.Title").Text);
                    Assert.Equal("Night Crossing", Find<TextBlock>("Player.NowPlaying.UpNext").Text);
                    Assert.True(Find<Slider>("Player.Seek").IsEffectivelyVisible);
                    Assert.Equal(TransportStatus.Playing, player.State?.Status);
                    Assert.Equal(new[] { Previous, HarborEntry, NightEntry }, player.State!.Queue.Entries.Select(entry => entry.EntryId));
                    if (fixture == "production")
                        RemoteControlIntegrationTests.CaptureEvidence(window, "library-play-selection-now-playing.png");
                }

                try
                {
                    if (rejected is null)
                        await Check();
                    else
                        Assert.Contains(rejected, (await Assert.ThrowsAnyAsync<XunitException>(Check)).Message, StringComparison.Ordinal);
                }
                finally { port.Release.TrySetResult(); }
            }, token);
            return true;
        }, token);
    }

    /// <summary>Supplies an independent presentation of the catalog and playback states with deliberate route faults.</summary>
    /// <remarks>2026-11-27: Prove the pending, error and supersession assertions for TEST-LIBRARY-002.</remarks>
    private static Control BuildMock(LibraryViewModel library, ShellViewModel shell, PlaybackPresentation playback, string fixture)
    {
        var details = Named(new DataGrid { SelectionMode = DataGridSelectionMode.Extended, AutoGenerateColumns = false }, "Library.Details");
        var queue = Named(new Border(), "Library.Queue.Pane");
        var status = Named(new TextBlock(), "Library.Status");
        var title = Named(new TextBlock(), "Player.NowPlaying.Title");
        var next = Named(new TextBlock(), "Player.NowPlaying.UpNext");
        var now = Named(new StackPanel { IsVisible = false, Children = { title, next, Named(new Slider(), "Player.Seek") } }, "NowPlaying.Workspace");
        var openArtist = Action("SCR06.C01", () => library.OpenArtistCommand.ExecuteAsync(Selection()));
        var openAlbum = Action("SCR07.C01", () => library.OpenAlbumCommand.ExecuteAsync(Selection()));
        var queueAlbum = Action("SCR07.C02", () => library.QueueAlbumCommand.ExecuteAsync(
            ((LibraryView.LibraryDetail)details.SelectedItem!).Catalog.TrackIds));
        var play = Named(new Button { Content = "Play" }, "Library.PlaySelection");
        var catalog = new StackPanel
        {
            Children = { Category(CatalogCategory.Artists, "Library.ArtistList"), Category(CatalogCategory.Albums, "Library.AlbumList"),
                Category(CatalogCategory.Search, "Library.Search"), details, queue, status, openArtist, openAlbum, queueAlbum, play }
        };
        library.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(LibraryViewModel.Page))
            {
                details.Columns.Clear();
                details.Columns.Add(new DataGridTextColumn { Header = "Title", Width = new(240) });
                if (library.Page?.Category == CatalogCategory.Albums)
                    details.Columns.Add(new DataGridTextColumn { Header = "Album artist", Width = new(fixture == "clipped artist" ? 40 : 170) });
                details.ItemsSource = library.Page?.Rows.Select(row => new LibraryView.LibraryDetail(row)).ToArray();
            }
        };
        shell.PropertyChanged += (_, _) =>
        {
            now.IsVisible = shell.State?.Route.Workspace == Workspace.NowPlaying;
            catalog.IsVisible = !now.IsVisible;
        };
        play.Click += async (_, _) =>
        {
            play.IsEnabled = false;
            var page = library.Page;
            var playing = library.PlaySelectionCommand.ExecuteAsync([.. details.ItemsSource!.Cast<LibraryView.LibraryDetail>()
                .Where(row => details.SelectedItems.Contains(row)).SelectMany(row => row.Catalog.TrackIds)]);
            if (fixture == "early navigation")
                await OpenNowAsync();
            await playing;
            play.IsEnabled = true;
            status.Text = library.Failure?.Code;
            if (fixture == "ignore failure" || playback.State?.ActiveTrackId == Harbor &&
                (library.Page == page || fixture == "override browse"))
                await OpenNowAsync();
        };
        return new StackPanel { Children = { catalog, now } };

        Guid Selection() => ((LibraryView.LibraryDetail)details.SelectedItem!).Catalog.Id;
        Button Category(CatalogCategory category, string id) => Action(id,
            () => library.BrowseCommand.ExecuteAsync(new(category, new(), Sort)));
        Task OpenNowAsync()
        {
            title.Text = "Harbor Lights";
            next.Text = "Night Crossing";
            return shell.NavigateCommand.ExecuteAsync(new(Workspace.NowPlaying));
        }
    }

    private static Button Action(string id, Func<Task> action)
    {
        var button = Named(new Button { Content = id }, id);
        button.Click += async (_, _) => await action();
        return button;
    }

    private static T Named<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }

    /// <summary>Records exact catalog and playback intents while controlling the first playback acknowledgment.</summary>
    /// <remarks>2026-11-27: Provide independent catalog rows, accepted state and failure for FR-LIBRARY-001#ac-browse.</remarks>
    private sealed class RoutePort(ShellState initial, bool fail) : IQueryHandler<BrowseCatalog, CatalogPage>,
        ICommandHandler<EnqueueTracks, PlaybackState>, ICommandHandler<NavigateWorkspace, ShellState>
    {
        private readonly ShellHandlers shell = new(initial, null);
        internal PlaybackState Before { get; } = new(initial.PlaybackSessionId, 1, new(1, [new(Previous, Night)], false),
            PlaybackCapabilities.Transport | PlaybackCapabilities.Seek, TransportStatus.Playing, Night,
            Duration: TimeSpan.FromMinutes(3), ActiveQueueEntryId: Previous);
        internal List<BrowseCatalog> Browses { get; } = [];
        internal List<EnqueueTracks> PlayRequests { get; } = [];
        internal List<NavigateWorkspace> Navigation { get; } = [];
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<Outcome<CatalogPage>> HandleAsync(BrowseCatalog query, RequestContext context, CancellationToken token)
        {
            Browses.Add(query);
            ImmutableArray<CatalogRow> rows = query.Category switch
            {
                CatalogCategory.Artists => [new(Artist, "Lena Vale", [Harbor, Night])],
                CatalogCategory.Albums => [new(Album, "Northern Lines", [Harbor, Night], Artist: "Lena Vale")],
                CatalogCategory.Playlists => [],
                _ => Tracks
            };
            return Task.FromResult<Outcome<CatalogPage>>(new Outcome<CatalogPage>.Success(new(query.Category, query.Filter, query.Sort, 1, rows)));
        }

        public async Task<Outcome<PlaybackState>> HandleAsync(EnqueueTracks command, CommandContext context, CancellationToken token)
        {
            PlayRequests.Add(command);
            Started.TrySetResult();
            await Release.Task.WaitAsync(token);
            if (fail)
                return new Outcome<PlaybackState>.DependencyFailure("playback-start-failed", false);
            if (command.Mode == EnqueueMode.Append)
                return new Outcome<PlaybackState>.Success(Before with
                {
                    Revision = 2, Queue = new(2, [.. Before.Queue.Entries, new(HarborEntry, Harbor), new(NightEntry, Night)], false)
                });
            return new Outcome<PlaybackState>.Success(Before with
            {
                Revision = 2, Queue = new(2, [.. Before.Queue.Entries, new(HarborEntry, Harbor), new(NightEntry, Night)], false),
                ActiveTrackId = Harbor, ActiveQueueEntryId = HarborEntry
            });
        }

        public Task<Outcome<ShellState>> HandleAsync(NavigateWorkspace command, CommandContext context, CancellationToken token)
        {
            Navigation.Add(command);
            return shell.HandleAsync(command, context, token);
        }
    }
}
