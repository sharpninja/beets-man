using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaSync;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Verifies that Sync Overview routes commands to the peer and share actually selected.</summary>
/// <remarks>2026-11-26: Exercise SCR48.C02 and SCR48.C03 for FR-FILESYNC-001#ac-mirror and ac-playlist-drop.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class SyncOverviewScreenTests
{
    private static readonly Guid Studio = new("48000000-0000-0000-0000-000000000001");
    private static readonly Guid Pixel = new("48000000-0000-0000-0000-000000000002");
    private static readonly Guid Spare = new("48000000-0000-0000-0000-000000000003");
    private static readonly Guid StudioShare = new("48000000-0000-0000-0000-000000000011");
    private static readonly Guid PixelShare = new("48000000-0000-0000-0000-000000000012");
    private static readonly Guid ProfilePlan = new("48000000-0000-0000-0000-000000000020");
    private const string Profile = "musicolet";

    /// <summary>Uses RemoteControl to select a PC and phone, acknowledge Rescan and open only the selected Sync list.</summary>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("wrong share", "selected PC share")]
    [InlineData("optimistic scan", "until the host acknowledges")]
    [InlineData("wrong phone", "selected Android peer")]
    [InlineData("production", null)]
    [Trait("Category", "Integration")]
    public async Task RescansAndOpensOnlyTheSelectedPeer(string fixture, string? rejection)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch<bool>(async () =>
        {
            using var wait = new Cursor(StandardCursorType.Wait);
            var backend = new OverviewBackend(fixture);
            var initial = new ShellState(Guid.NewGuid(), 0, new(Workspace.Library), PresentationMode.Normal, PresentationMode.Normal, Guid.NewGuid(), []);
            var bus = new ShellHandlers(initial, null).Register(new RequestDispatcher.Builder())
                .RegisterQuery<GetMediaSyncState, MediaSyncState>(backend)
                .RegisterCommand<RescanMediaShare, MediaSyncState>(backend)
                .RegisterQuery<GetDeviceLayouts, DeviceLayoutsSnapshot>(backend)
                .RegisterQuery<GetDeviceExportPlan, DeviceExportPlan>(backend)
                .Build();
            var services = new PresentationServices(bus, new AvaloniaUiScheduler());
            var playback = new PlaybackPresentation(initial.PlaybackSessionId);
            using var shell = new ShellViewModel(services, initial.WindowId, initial);
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            using var list = new SyncListViewModel(services, Guid.NewGuid(), new(Guid.Empty, string.Empty, 0));
            using var export = new DeviceExportViewModel(services, Guid.NewGuid(), list);
            using var media = new MediaSyncViewModel(services, Guid.NewGuid(), shell, export);
            var screen = fixture == "production" ? BindProduction(library, draft, shell, list, export, media) : MockOverview(backend, wait);
            var window = new Window { Width = 1120, Height = 690, Content = screen.Root };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                async Task Click(string id)
                {
                    var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                    var button = Assert.Single(tree.Nodes, item => item.AutomationId == id && item.IsVisible && item.IsEnabled);
                    var response = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = button.Id }, headers, deadline, token);
                    Assert.True(response.Succeeded, response.Message);
                }

                T Find<T>(string id) where T : Control => Assert.Single(screen.Root.GetVisualDescendants().OfType<T>(),
                    control => AutomationProperties.GetAutomationId(control) == id);

                async Task Check()
                {
                    await Click("Workspace.Sync");
                    await screen.Settle();
                    await Click($"Sync.Overview.Peer.{Studio:N}");
                    Assert.False(Find<Button>("SCR48.C03").IsEffectivelyEnabled);
                    await Click("SCR48.C02");
                    await backend.ScanStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                    Assert.True(Assert.Single(backend.Scans) == new RescanMediaShare(StudioShare), "Rescan must submit the selected PC share.");
                    Assert.True(Find<TextBlock>("Sync.Overview.ShareStatus").Text == "Up to date", "Keep the observed condition until the host acknowledges the rescan.");
                    Assert.Equal(wait.ToString(), Find<Control>("Sync.Overview.Actions").Cursor?.ToString());
                    Assert.False(Find<Button>("SCR48.C02").IsEffectivelyEnabled);
                    backend.ScanFinished.TrySetResult();
                    await screen.Settle();
                    Assert.Equal("Transferring", Find<TextBlock>("Sync.Overview.ShareStatus").Text);
                    Assert.Null(Find<Control>("Sync.Overview.Actions").Cursor);
                    await Click($"Sync.Overview.Peer.{Pixel:N}");
                    Assert.False(Find<Button>("SCR48.C02").IsEffectivelyEnabled);
                    await Click("SCR48.C03");
                    await backend.PlanRequested.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                    Assert.Equal(Pixel, Assert.Single(backend.LayoutReads));
                    Assert.True(screen.Route() == new WorkspaceRoute(Workspace.Sync), "Keep the directory visible until the Android plan loads.");
                    Assert.Equal(wait.ToString(), Find<Control>("Sync.Overview.Actions").Cursor?.ToString());
                    backend.PlanReady.TrySetResult();
                    await screen.Settle();
                    Assert.True(screen.Route() == new WorkspaceRoute(Workspace.Sync, Pixel) && screen.Plan() == ProfilePlan &&
                        screen.VisibleDevice() == "Pixel 6", "Open the selected Android peer with its own loaded Sync list.");
                    Assert.Equal(new GetDeviceExportPlan(Pixel, null, Profile, 1), Assert.Single(backend.PlanReads));
                    Assert.Single(backend.Scans);
                }

                try
                {
                    if (rejection is null)
                        await Check();
                    else
                        Assert.Contains(rejection, (await Assert.ThrowsAnyAsync<XunitException>(Check)).Message, StringComparison.Ordinal);
                }
                finally
                {
                    backend.ScanFinished.TrySetResult();
                    backend.PlanReady.TrySetResult();
                    await screen.Settle();
                }
            }, token);
            return true;
        }, token);
    }

    /// <summary>Applies the same observations to the actual normal Library, directory, and Android list controls.</summary>
    /// <remarks>2026-11-26: Bind SCR48 to the existing CQRS handlers and application entry layout for FR-FILESYNC-001#ac-mirror and ac-playlist-drop.</remarks>
    private static Overview BindProduction(LibraryViewModel library, PlaylistDraftViewModel draft, ShellViewModel shell,
        SyncListViewModel list, DeviceExportViewModel export, MediaSyncViewModel media)
    {
        var sync = new SyncWorkspaceView(media, list, export);
        var root = new LibraryView(library, draft, sync, shell);
        async Task Settle()
        {
            await (shell.NavigateCommand.ExecutionTask ?? Task.CompletedTask);
            await Task.WhenAll(media.OpenMirrorsCommand.ExecutionTask ?? Task.CompletedTask,
                media.RescanCommand.ExecutionTask ?? Task.CompletedTask,
                media.OpenDirectoryDeviceCommand.ExecutionTask ?? Task.CompletedTask);
        }
        string? VisibleDevice() => (sync.GetVisualDescendants().OfType<ComboBox>().SingleOrDefault(control =>
            AutomationProperties.GetAutomationId(control) == "Sync.Device" && control.IsEffectivelyVisible)?.SelectedItem as MediaPeer)?.Name;
        return new(root, Settle, () => shell.State?.Route, () => list.Plan?.PlanId, VisibleDevice);
    }

    /// <summary>Provides independent navigation and controls for the approved and deliberately wrong routes.</summary>
    /// <remarks>2026-11-26: Verify the FR-FILESYNC-001#ac-mirror and ac-playlist-drop assertions before wiring production.</remarks>
    private static Overview MockOverview(OverviewBackend backend, Cursor wait)
    {
        var enter = Named(new Button { Content = "Sync" }, "Workspace.Sync");
        var studio = Named(new Button { Content = "Studio PC" }, $"Sync.Overview.Peer.{Studio:N}");
        var pixel = Named(new Button { Content = "Pixel 6" }, $"Sync.Overview.Peer.{Pixel:N}");
        var phase = Named(new TextBlock(), "Sync.Overview.ShareStatus");
        var scan = Named(new Button { Content = "↻", IsEnabled = false }, "SCR48.C02");
        var open = Named(new Button { Content = "Edit sync list", IsEnabled = false }, "SCR48.C03");
        var actions = Named(new StackPanel { Children = { scan, open } }, "Sync.Overview.Actions");
        var directory = new StackPanel { IsVisible = false, Children = { studio, pixel, phase, actions } };
        var root = new StackPanel { Children = { enter, directory } };
        WorkspaceRoute route = new(Workspace.Library);
        var pending = Task.CompletedTask;
        Guid? plan = null;
        string? visibleDevice = null;
        enter.Click += (_, _) => { directory.IsVisible = true; route = new(Workspace.Sync); };
        studio.Click += (_, _) => { scan.IsEnabled = true; open.IsEnabled = false; phase.Text = "Up to date"; };
        pixel.Click += (_, _) => { scan.IsEnabled = false; open.IsEnabled = true; phase.Text = "Ready"; };
        scan.Click += (_, _) => pending = Rescan();
        open.Click += (_, _) => pending = Open();
        return new(root, () => pending, () => route, () => plan, () => visibleDevice);

        async Task Rescan()
        {
            actions.Cursor = wait;
            actions.IsEnabled = false;
            if (backend.Fixture == "optimistic scan")
                phase.Text = "Transferring";
            await backend.ScanAsync(new(backend.Fixture == "wrong share" ? PixelShare : StudioShare), TestContext.Current.CancellationToken);
            phase.Text = "Transferring";
            actions.IsEnabled = true;
            actions.Cursor = null;
        }

        async Task Open()
        {
            actions.Cursor = wait;
            backend.LayoutReads.Add(Pixel);
            var loaded = await backend.ReadPlanAsync(new(Pixel, null, Profile, 1), TestContext.Current.CancellationToken);
            route = new(Workspace.Sync, backend.Fixture == "wrong phone" ? Spare : Pixel);
            visibleDevice = route.PeerId == Pixel ? "Pixel 6" : "Spare phone";
            plan = loaded.PlanId;
            directory.IsVisible = false;
            actions.Cursor = null;
        }
    }

    private static T Named<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }

    private sealed record Overview(Control Root, Func<Task> Settle, Func<WorkspaceRoute?> Route, Func<Guid?> Plan, Func<string?> VisibleDevice);

    /// <summary>Returns independent host snapshots and records all selected-share and selected-plan reads.</summary>
    /// <remarks>2026-11-26: Use held receipts for FR-FILESYNC-001#ac-mirror and ac-playlist-drop.</remarks>
    private sealed class OverviewBackend(string fixture) : IQueryHandler<GetMediaSyncState, MediaSyncState>,
        ICommandHandler<RescanMediaShare, MediaSyncState>, IQueryHandler<GetDeviceLayouts, DeviceLayoutsSnapshot>,
        IQueryHandler<GetDeviceExportPlan, DeviceExportPlan>
    {
        public string Fixture { get; } = fixture;
        public List<RescanMediaShare> Scans { get; } = [];
        public List<Guid> LayoutReads { get; } = [];
        public List<GetDeviceExportPlan> PlanReads { get; } = [];
        public TaskCompletionSource ScanStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ScanFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource PlanRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource PlanReady { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<Outcome<MediaSyncState>> HandleAsync(GetMediaSyncState request, RequestContext context, CancellationToken token) =>
            Success(Directory(ScanFinished.Task.IsCompleted));

        public async Task<Outcome<MediaSyncState>> HandleAsync(RescanMediaShare request, CommandContext context, CancellationToken token)
        {
            await ScanAsync(request, token).ConfigureAwait(false);
            return new Outcome<MediaSyncState>.Success(Directory(scanned: true));
        }

        public Task<Outcome<DeviceLayoutsSnapshot>> HandleAsync(GetDeviceLayouts request, RequestContext context, CancellationToken token)
        {
            LayoutReads.Add(request.DeviceId);
            return Success(new DeviceLayoutsSnapshot(request.DeviceId, [new(Profile, 1, "Musicolet", "{album}/{file}", "relative-utf8-m3u8")])
                { ActiveProfile = new(Profile, 1) });
        }

        public async Task<Outcome<DeviceExportPlan>> HandleAsync(GetDeviceExportPlan request, RequestContext context, CancellationToken token) =>
            new Outcome<DeviceExportPlan>.Success(await ReadPlanAsync(request, token).ConfigureAwait(false));

        private static MediaSyncState Directory(bool scanned) => new(scanned ? 4 : 3,
            [new(Studio, "Studio PC", MediaPeerKind.PcMirror, true, 1), new(Pixel, "Pixel 6", MediaPeerKind.Android, true, 1),
                new(Spare, "Spare phone", MediaPeerKind.Android, true, 1)],
            [new(StudioShare, Studio, false, 7) { Progress = scanned ? new(MediaSharePhase.Transferring, 78, 100, null) : new(MediaSharePhase.Complete, 100, 100, null) },
                new(PixelShare, Pixel, false, 0) { Progress = new(MediaSharePhase.Ready, null, null, null) }]);

        private static Task<Outcome<T>> Success<T>(T value) => Task.FromResult<Outcome<T>>(new Outcome<T>.Success(value));

        public async Task ScanAsync(RescanMediaShare request, CancellationToken token)
        {
            Scans.Add(request);
            ScanStarted.TrySetResult();
            await ScanFinished.Task.WaitAsync(token);
        }

        public async Task<DeviceExportPlan> ReadPlanAsync(GetDeviceExportPlan request, CancellationToken token)
        {
            PlanReads.Add(request);
            PlanRequested.TrySetResult();
            await PlanReady.Task.WaitAsync(token);
            return new(ProfilePlan, 1, Pixel, Profile, 1, []);
        }
    }
}
