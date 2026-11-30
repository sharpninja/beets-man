using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.MediaSync;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Grpc.Core;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Verifies how a confirmed Android arrival changes the actual player's visible destination.</summary>
/// <remarks>2026-11-26: Exercise the four STB21 modes and the pinned draft for FR-FILESYNC-001#ac-arrival.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class PlayerArrivalScreenTests
{
    private static readonly Guid WindowId = new("d6140000-0000-0000-0000-000000000001");
    private static readonly Guid SessionId = new("d6140000-0000-0000-0000-000000000002");
    private static readonly Guid PeerId = new("d6140000-0000-0000-0000-000000000003");
    private static readonly Guid TrackId = new("d6140000-0000-0000-0000-000000000004");
    private static readonly Guid DraftId = new("d6140000-0000-0000-0000-000000000005");
    private const string Name = "Night drive edits";
    private const string TrackName = "Harbor Lights";

    /// <summary>Opens Sync without interrupting playback or closing an in-progress playlist editor.</summary>
    /// <remarks>2026-11-26: Reject selecting the wrong peer, hiding the draft, or resetting the elapsed playback.</remarks>
    /// <remarks>2026-11-27: Distinguish the Library Sync pane from the full directory, check draft focus, and capture each transition for FR-FILESYNC-001#ac-arrival and TEST-FILESYNC-001.</remarks>
    [Theory]
    [InlineData(PresentationMode.Normal, true, "correct", null)]
    [InlineData(PresentationMode.Normal, true, "wrong peer", "select the arriving phone")]
    [InlineData(PresentationMode.Normal, true, "hide draft", "keep the unsaved editor open")]
    [InlineData(PresentationMode.Normal, true, "lose draft focus", "focus the retained editor")]
    [InlineData(PresentationMode.Normal, false, "show directory", "open the Library Sync list")]
    [InlineData(PresentationMode.FullVisualization, false, "reset clock", "continue the same elapsed playback")]
    [InlineData(PresentationMode.Normal, false, "production", null)]
    [InlineData(PresentationMode.Minimum, false, "production", null)]
    [InlineData(PresentationMode.BoundedVisualization, false, "production", null)]
    [InlineData(PresentationMode.FullVisualization, false, "production", null)]
    [InlineData(PresentationMode.Normal, true, "production", null)]
    [Trait("Category", "Integration")]
    public async Task ArrivalOpensSyncAndPinsAnOpenDraft(PresentationMode mode, bool editDraft, string fixture, string? rejected)
    {
        var token = TestContext.Current.CancellationToken;
        var ui = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await ui.Dispatch(async () =>
        {
            var port = new ArrivalPort();
            await using var live = fixture == "production" && Environment.GetEnvironmentVariable(NativeAndroidScreenHost.ConfigVariable) is { Length: > 0 } config
                ? await NativeAndroidScreenHost.StartAsync(config, WindowId, PeerId, token) : null;
            var capture = fixture == "production" && live is null;
            var initialMode = capture ? PresentationMode.Normal : mode;
            var initial = new ShellState(WindowId, 1, new(Workspace.Library), initialMode,
                initialMode == PresentationMode.FullVisualization ? PresentationMode.BoundedVisualization : initialMode, SessionId, []);
            var host = (IAndroidArrivalHost?)live?.Adapter ?? port;
            using var monitor = new AndroidArrivalMonitor(host, WindowId);
            var routes = new ShellHandlers(initial, monitor).Register(new RequestDispatcher.Builder());
            if (live is null)
                routes.RegisterQuery<GetMediaSyncState, MediaSyncState>(port).RegisterQuery<GetDeviceLayouts, DeviceLayoutsSnapshot>(port)
                    .RegisterQuery<GetDeviceExportPlan, DeviceExportPlan>(port);
            else
            {
                new MediaMirrorHandlers(live.Adapter).Register(routes);
                var exportQueries = new DeviceExportQueryHandlers(live.Adapter);
                routes.RegisterQuery<GetDeviceLayouts, DeviceLayoutsSnapshot>(exportQueries)
                    .RegisterQuery<GetDeviceExportPlan, DeviceExportPlan>(exportQueries);
            }
            var bus = routes.RegisterQuery<BrowseCatalog, CatalogPage>(port)
                .RegisterCommand<CreatePlaylistDraft, PlaylistDraft>(port).RegisterCommand<SavePlaylist, PlaylistSavedReceipt>(port).Build();
            var services = new PresentationServices(bus, new AvaloniaUiScheduler(), WindowId);
            var playback = new PlaybackPresentation(SessionId);
            using var shell = new ShellViewModel(services, WindowId, initial);
            using var playlist = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var player = new PlaybackViewModel(services, playback);
            using var list = new SyncListViewModel(services, Guid.NewGuid(), new(Guid.Empty, string.Empty, 0));
            using var export = new DeviceExportViewModel(services, Guid.NewGuid(), list);
            using var media = new MediaSyncViewModel(services, Guid.NewGuid(), shell, export);
            var driver = fixture == "production" ? BindProduction(library, playlist, shell, player, media, list, export) :
                BindMock(shell, player, playlist, media, fixture);
            await player.ReceiveAsync(port.Playback(1, 102));
            var window = new Window { Width = 1120, Height = 720, Content = driver.Root };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                if (driver.Root is LibraryView view)
                    await view.OpenAsync();
                Task Check() => VerifyAsync(driver, port, monitor, shell, playlist, player, media, editDraft, live, capture, mode, window,
                    client, headers, deadline, token);
                if (rejected is null)
                    await Check();
                else
                    Assert.Contains(rejected, (await Assert.ThrowsAnyAsync<XunitException>(Check)).Message, StringComparison.Ordinal);
            }, token);
            return true;
        }, token);
    }

    /// <summary>Observes the installed Library composition's Sync controls and the actual pinned editor.</summary>
    /// <remarks>2026-11-26: Bind STB21's arrivals across the four production presentations.</remarks>
    private static Driver BindProduction(LibraryViewModel library, PlaylistDraftViewModel playlist, ShellViewModel shell,
        PlaybackViewModel player, MediaSyncViewModel media, SyncListViewModel list, DeviceExportViewModel export)
    {
        var sync = new SyncWorkspaceView(media, list, export);
        var view = new LibraryView(library, playlist, sync, shell, player);
        T Find<T>(string id) where T : Control
        {
            view.UpdateLayout();
            return Assert.Single(view.GetVisualDescendants().OfType<T>(), item => AutomationProperties.GetAutomationId(item) == id);
        }
        TextBox Editor() => Find<TextBox>("Library.Playlist.Name");
        ComboBox PlayerSelection() => Find<ComboBox>("Sync.Player");
        return new(view, () => AutomationProperties.GetName(Find<PlayerPresentationsView>("Player.Presentation.Surface")) == "Normal" &&
                TopLevel.GetTopLevel(view) is Window { WindowState: not WindowState.FullScreen },
            () => sync.IsEffectivelyVisible, () => Find<SyncDirectoryView>("Sync.Directory").IsEffectivelyVisible,
            () => sync.IsEffectivelyVisible ? Find<ComboBox>("Sync.Device").SelectedItem as MediaPeer : null,
            () => PlayerSelection().SelectedItem as DeviceProfile,
            () => Find<Border>("Library.Playlist.ArrivalDraft").IsEffectivelyVisible && Editor().IsEffectivelyVisible,
            () => Editor().IsFocused, () => Editor().Text ?? string.Empty, name => Editor().Text = name,
            () => Find<TextBlock>("Player.Elapsed").Text ?? string.Empty);
    }

    private static async Task VerifyAsync(Driver driver, ArrivalPort port, AndroidArrivalMonitor monitor, ShellViewModel shell,
        PlaylistDraftViewModel playlist, PlaybackViewModel player, MediaSyncViewModel media, bool editDraft, NativeAndroidScreenHost? live,
        bool capture, PresentationMode mode, Window window,
        RemoteControl.RemoteControlClient client, Metadata headers, DateTime deadline, CancellationToken token)
    {
        async Task Click(string id)
        {
            var actionDeadline = live is null ? deadline : DateTime.UtcNow.AddSeconds(15);
            var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, actionDeadline, token);
            var node = Assert.Single(snapshot.Nodes.Where(node => node.IsEnabled && node.IsVisible).Select(node => (node.AutomationId, node.Id)), item => item.AutomationId == id);
            var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, actionDeadline, token);
            Assert.True(result.Succeeded, result.Message);
        }

        var before = await monitor.PollOnceAsync(shell, media, token);
        var baseline = Assert.IsType<Outcome<AndroidArrivalFrame>.Success>(before).Value;
        Assert.True(baseline.Baseline);
        Assert.False(driver.SyncVisible());
        Assert.Null(driver.SelectedPeer());
        var frame = editDraft ? "draft" : mode.ToString();
        if (capture && !editDraft)
        {
            await Click("Workspace.NowPlaying");
            await Assert.IsAssignableFrom<Task>(shell.NavigateCommand.ExecutionTask).WaitAsync(token);
            await Click("Player.Presentation.Open");
            await Assert.IsAssignableFrom<Task>(shell.OpenPresentationChooserCommand.ExecutionTask).WaitAsync(token);
            var choices = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
            Assert.Equal(4, choices.Nodes.Count(node => node.IsVisible &&
                node.AutomationId.StartsWith("Player.Presentation.Choose.", StringComparison.Ordinal)));
            if (mode == PresentationMode.Normal)
                RemoteControlIntegrationTests.CaptureEvidence(window, "stb21-presentation-chooser.png");
            await Click($"Player.Presentation.Choose.{mode}");
            await Assert.IsAssignableFrom<Task>(shell.ChangePresentationCommand.ExecutionTask).WaitAsync(token);
            for (var attempt = 0; attempt < 40 && shell.State?.Overlays.IsEmpty != true; attempt++)
                await Task.Delay(10, token);
            Assert.NotNull(shell.State);
            Assert.True(shell.State.Overlays.IsEmpty);
            Assert.Equal(mode, shell.State.Mode);
        }
        if (editDraft)
        {
            await Click("SCR10.C01");
            await Assert.IsAssignableFrom<Task>(playlist.NewCommand.ExecutionTask).WaitAsync(token);
            driver.Rename(Name);
        }
        if (capture)
            RemoteControlIntegrationTests.CaptureEvidence(window, $"stb21-{frame}-before.png");
        if (live is not null)
        {
            Assert.Equal(PeerId, Assert.Single(baseline.Connections).PeerId);
            Assert.True(Assert.Single(baseline.Connections).Connected);
            RemoteControlIntegrationTests.CaptureEvidence(window, $"live-arrival-{frame}-before.png");
            await live.SetPausedAsync(true, token);
            var disconnected = await PollAsync(connected: false);
            Assert.False(disconnected.Baseline);
            Assert.False(driver.SyncVisible());
            Assert.Null(driver.SelectedPeer());
            await live.SetPausedAsync(false, token);
        }

        var accepted = live is null ? await ReadFixtureArrivalAsync() : await PollAsync(connected: true);
        Assert.False(accepted.Baseline);
        if (live is not null)
            Assert.NotNull(Assert.Single(accepted.Connections).ArrivedAtRevision);
        Assert.Equal(new WorkspaceRoute(Workspace.Sync, PeerId), shell.State?.Route);
        Assert.True(driver.Normal());
        Assert.True(driver.SyncVisible() && !driver.DirectoryVisible(), "Arrival must open the Library Sync list.");
        Assert.True(driver.SelectedPeer()?.PeerId == PeerId, "Sync must select the arriving phone.");
        Assert.True(driver.Elapsed() == "1:42", "Sync must continue the same elapsed playback.");
        Assert.Equal(SessionId, player.State?.SessionId);
        Assert.Equal(TransportStatus.Playing, player.State?.Status);
        if (live is not null || capture)
        {
            Assert.Equal(live is not null ? NativeAndroidScreenHost.ReceiverName : "Pixel 6", driver.SelectedPeer()?.Name);
            Assert.Equal("Musicolet", driver.SelectedProfile()?.Name);
            if (!editDraft)
                RemoteControlIntegrationTests.CaptureEvidence(window, $"{(capture ? "stb21" : "live-arrival")}-{frame}-routed.png");
        }

        if (editDraft)
        {
            Assert.True(driver.DraftVisible(), "Sync must keep the unsaved editor open.");
            Assert.True(driver.DraftFocused(), "Sync must focus the retained editor.");
            Assert.Equal(Name, driver.DraftName());
            if (live is not null || capture)
                RemoteControlIntegrationTests.CaptureEvidence(window, $"{(capture ? "stb21" : "live-arrival")}-{frame}-retained.png");
            await Click("SCR11.C01");
            await Assert.IsAssignableFrom<Task>(playlist.SaveCommand.ExecutionTask).WaitAsync(token);
            Assert.Equal(new SavePlaylist(DraftId, Name, 7, null), Assert.Single(port.Saves));
            Assert.False(driver.DraftVisible());
            Assert.True(driver.SyncVisible() && !driver.DirectoryVisible());
            Assert.Equal(PeerId, driver.SelectedPeer()?.PeerId);
            Assert.Equal("1:42", driver.Elapsed());
            if (capture)
                RemoteControlIntegrationTests.CaptureEvidence(window, "stb21-draft-saved.png");
        }

        await player.ReceiveAsync(port.Playback(2, 107));
        Assert.Equal("1:47", driver.Elapsed());
        Assert.Equal(PeerId, driver.SelectedPeer()?.PeerId);
        Assert.True(driver.SyncVisible());
        if (live is not null || capture)
            RemoteControlIntegrationTests.CaptureEvidence(window, $"{(capture ? "stb21" : "live-arrival")}-{frame}-continued.png");

        async Task<AndroidArrivalFrame> ReadFixtureArrivalAsync()
        {
            var observed = await monitor.PollOnceAsync(shell, media, token);
            Assert.True(observed is Outcome<AndroidArrivalFrame>.Success, $"The fixture arrival must succeed: {observed}.");
            return ((Outcome<AndroidArrivalFrame>.Success)observed).Value;
        }

        async Task<AndroidArrivalFrame> PollAsync(bool connected)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(35));
            while (!timeout.IsCancellationRequested)
            {
                var observed = await monitor.PollOnceAsync(shell, media, timeout.Token);
                if (observed is Outcome<AndroidArrivalFrame>.Success { Value.Connections: [var peer] } result &&
                    peer.PeerId == PeerId && peer.Connected == connected)
                    return result.Value;
                await Task.Delay(100, timeout.Token);
            }
            throw new TimeoutException("The registered Android connection did not reach the expected state.");
        }
    }

    private static Driver BindMock(ShellViewModel shell, PlaybackViewModel player, PlaylistDraftViewModel playlist,
        MediaSyncViewModel media, string fixture)
    {
        Button Action(string id, Func<Task> action)
        {
            var button = new Button { Content = id };
            AutomationProperties.SetAutomationId(button, id);
            button.Click += async (_, _) => await action();
            return button;
        }
        var root = new StackPanel { Children = {
            Action("SCR10.C01", () => playlist.NewCommand.ExecuteAsync(null)), Action("SCR11.C01", () => playlist.SaveCommand.ExecuteAsync(null)) } };
        return new(root, () => shell.State?.Mode == PresentationMode.Normal, () => shell.State?.Route.Workspace == Workspace.Sync,
            () => fixture == "show directory" && shell.State?.Route.Workspace == Workspace.Sync,
            () => media.SelectedPeerId is { } id ? new MediaPeer(fixture == "wrong peer" ? Guid.Empty : id, "Pixel 6", MediaPeerKind.Android, true, 2) : null,
            () => null,
            () => fixture != "hide draft" && playlist.Draft is not null && playlist.Saved is null,
            () => fixture != "lose draft focus",
            () => playlist.Name, value => playlist.Name = value,
            () => fixture == "reset clock" ? "0:00" : player.State!.Position.ToString("m\\:ss", System.Globalization.CultureInfo.InvariantCulture));
    }

    private sealed record Driver(Control Root, Func<bool> Normal, Func<bool> SyncVisible, Func<bool> DirectoryVisible,
        Func<MediaPeer?> SelectedPeer, Func<DeviceProfile?> SelectedProfile, Func<bool> DraftVisible, Func<bool> DraftFocused,
        Func<string> DraftName, Action<string> Rename, Func<string> Elapsed);

    /// <summary>Produces a silent baseline, one live phone, and the saved receipt for the same draft.</summary>
    private sealed class ArrivalPort : IAndroidArrivalHost, IQueryHandler<GetMediaSyncState, MediaSyncState>,
        IQueryHandler<GetDeviceLayouts, DeviceLayoutsSnapshot>, IQueryHandler<GetDeviceExportPlan, DeviceExportPlan>, IQueryHandler<BrowseCatalog, CatalogPage>,
        ICommandHandler<CreatePlaylistDraft, PlaylistDraft>, ICommandHandler<SavePlaylist, PlaylistSavedReceipt>
    {
        private readonly Guid epoch = Guid.NewGuid();
        internal List<SavePlaylist> Saves { get; } = [];

        public Task<Outcome<AndroidArrivalFrame>> ReadArrivalsAsync(Guid? requestedEpoch, long? after, RequestContext context, CancellationToken token) =>
            Success(after is null ? new AndroidArrivalFrame(epoch, 1, true, [new(PeerId, false, null)]) :
                new AndroidArrivalFrame(epoch, 2, false, [new(PeerId, true, 2)]));

        public Task<Outcome<MediaSyncState>> HandleAsync(GetMediaSyncState query, RequestContext context, CancellationToken token) =>
            Success(new MediaSyncState(2, [new(PeerId, "Pixel 6", MediaPeerKind.Android, true, 2)], []));

        public Task<Outcome<DeviceLayoutsSnapshot>> HandleAsync(GetDeviceLayouts query, RequestContext context, CancellationToken token) =>
            Success(new DeviceLayoutsSnapshot(query.DeviceId, [new("musicolet", 1, "Musicolet", "{album}/{file}", "relative-utf8-m3u8")])
                { ActiveProfile = new("musicolet", 1) });

        /// <summary>Returns the new peer's empty staging list under the selected profile.</summary>
        /// <remarks>2026-11-27: Verify the scoped plan request shown in the arrival pane for FR-FILESYNC-001#ac-arrival and TEST-FILESYNC-001.</remarks>
        public Task<Outcome<DeviceExportPlan>> HandleAsync(GetDeviceExportPlan query, RequestContext context, CancellationToken token)
        {
            Assert.Equal(new GetDeviceExportPlan(PeerId, ProfileId: "musicolet", ProfileRevision: 1), query);
            return Success(new DeviceExportPlan(null, null, PeerId, "musicolet", 1, []));
        }

        public Task<Outcome<CatalogPage>> HandleAsync(BrowseCatalog query, RequestContext context, CancellationToken token) =>
            Success(new CatalogPage(query.Category, query.Filter, query.Sort, 1, query.Category == CatalogCategory.Playlists ? [] :
                [new(TrackId, TrackName, [TrackId], Artist: "Northern Lines", Duration: TimeSpan.FromSeconds(266), Availability: TrackAvailability.Downloaded)]));

        public Task<Outcome<PlaylistDraft>> HandleAsync(CreatePlaylistDraft command, CommandContext context, CancellationToken token) =>
            Success(new PlaylistDraft(DraftId, 7, "Night Drive", [new(Guid.NewGuid(), TrackId)], null));

        public Task<Outcome<PlaylistSavedReceipt>> HandleAsync(SavePlaylist command, CommandContext context, CancellationToken token)
        {
            Saves.Add(command);
            return Success(new PlaylistSavedReceipt(DraftId, Guid.NewGuid(), 1, 8));
        }

        internal PlaybackState Playback(long revision, double position) => new(SessionId, revision, new(1, [], false),
            PlaybackCapabilities.Transport | PlaybackCapabilities.Seek, TransportStatus.Playing, TrackId, TimeSpan.FromSeconds(position), TimeSpan.FromSeconds(266));

        private static Task<Outcome<T>> Success<T>(T value) => Task.FromResult<Outcome<T>>(new Outcome<T>.Success(value));
    }
}
