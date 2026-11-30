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

/// <summary>Exercises the same PC mirror as progress, acknowledgment, and controls change.</summary>
/// <remarks>2026-11-26: Verify STB10-10 through STB10-12 for FR-FILESYNC-001#ac-mirror and FR-DISPATCH-001#ac-responsive.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed partial class PcMirrorScreenTests
{
    private static readonly Guid StudioShare = new("49000000-0000-0000-0000-000000000001");
    private static readonly Guid LivingRoomShare = new("49000000-0000-0000-0000-000000000002");
    private static readonly Guid StudioPeer = new("49000000-0000-0000-0000-000000000011");
    private static readonly Guid LivingRoomPeer = new("49000000-0000-0000-0000-000000000012");
    private static readonly Guid Phone = new("49000000-0000-0000-0000-000000000013");

    /// <summary>Checks the typed control, visible acknowledgment, wait pointer, and observed file counts through RemoteControl.</summary>
    /// <remarks>2026-11-27: Bind the production case to the isolated native test fixture when configured for TEST-FILESYNC-001.</remarks>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("wrong share", "exact share and revision")]
    [InlineData("lost pause progress", "preserve observed progress")]
    [InlineData("premature progress", "preserve observed progress")]
    [InlineData("no wait pointer", "system wait pointer")]
    [InlineData("production", null)]
    [Trait("Category", "Integration")]
    public async Task PausesAndResumesTheSameMirror(string fixture, string? rejection)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch<bool>(async () =>
        {
            if (fixture == "production" && Environment.GetEnvironmentVariable(NativePcMirrorFixture.ConfigVariable) is { Length: > 0 } nativeRoot)
            {
                await VerifyNativeMirrorAsync(nativeRoot, token);
                return true;
            }
            using var wait = new Cursor(StandardCursorType.Wait);
            var port = new MirrorFixture(fixture);
            var windowId = Guid.NewGuid();
            var playback = new PlaybackPresentation(Guid.NewGuid());
            var initial = new ShellState(windowId, 0, new(Workspace.Library), PresentationMode.Normal, PresentationMode.Normal, Guid.NewGuid(), []);
            var dispatcher = new ShellHandlers(initial, null).Register(new RequestDispatcher.Builder())
                .RegisterQuery<GetMediaSyncState, MediaSyncState>(port).RegisterCommand<SetMirrorPaused, MediaSyncState>(port).Build();
            var services = new PresentationServices(dispatcher, new AvaloniaUiScheduler());
            using var shell = new ShellViewModel(services, windowId, initial);
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            using var syncList = new SyncListViewModel(services, Guid.NewGuid(), new(Guid.Empty, string.Empty, 0));
            using var export = new DeviceExportViewModel(services, Guid.NewGuid(), syncList);
            using var media = new MediaSyncViewModel(services, Guid.NewGuid(), shell, export) { SelectedPeerId = Phone };
            var screen = fixture == "production" ? BuildProduction(library, draft, shell, media, syncList, export) : BuildMock(port, wait);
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

                void CheckCard(Guid share, string phase, string count)
                {
                    Assert.Equal(phase, Find<TextBlock>($"Sync.Mirror.{share:N}.Phase").Text);
                    Assert.True(Find<TextBlock>($"Sync.Mirror.{share:N}.Files").Text == count,
                        $"The same mirror must preserve observed progress until a new count is confirmed. Expected '{count}'.");
                }

                async Task Check()
                {
                    await Click("Workspace.Sync");
                    await screen.Settle();
                    await Click("Sync.PcMirrors");
                    await screen.Settle();
                    CheckCard(StudioShare, "Transferring", "78 of 100 files");
                    CheckCard(LivingRoomShare, "Paused", "43 of 100 files · Paused");

                    await Click($"SCR49.C01.{StudioShare:N}");
                    Assert.True(Assert.Single(port.Requests) == new SetMirrorPaused(StudioShare, true, 7),
                        "Pause must send the exact share and revision.");
                    CheckCard(StudioShare, "Transferring", "78 of 100 files");
                    Assert.True(Find<Control>("Sync.Mirrors").Cursor?.ToString() == wait.ToString(),
                        "Mirror actions must show the system wait pointer while the actions are blocked.");
                    Assert.False(Find<Button>($"SCR49.C01.{StudioShare:N}").IsEffectivelyEnabled);
                    port.ReleasePause.TrySetResult();
                    await screen.Settle();
                    Assert.Null(Find<Control>("Sync.Mirrors").Cursor);
                    CheckCard(StudioShare, "Paused", "78 of 100 files · Paused");

                    await Click($"SCR49.C02.{StudioShare:N}");
                    await screen.Settle();
                    Assert.True(port.Requests.Last() == new SetMirrorPaused(StudioShare, false, 8),
                        "Resume must send the exact share and revision returned by Pause.");
                    CheckCard(StudioShare, "Transferring", "78 of 100 files");
                    port.Received = 84;
                    await screen.Refresh();
                    CheckCard(StudioShare, "Transferring", "84 of 100 files");
                    CheckCard(LivingRoomShare, "Paused", "43 of 100 files · Paused");
                }

                if (rejection is null)
                    await Check();
                else
                    Assert.Contains(rejection, (await Assert.ThrowsAnyAsync<XunitException>(Check)).Message, StringComparison.Ordinal);
                port.ReleasePause.TrySetResult();
                await screen.Settle();
                Assert.Equal(Phone, media.SelectedPeerId);
            }, token);
            return true;
        }, token);
    }

    /// <summary>Runs the same mirror assertions against the installed Library composition and Toolkit commands.</summary>
    /// <remarks>2026-11-26: Bind the verified STB10-10 through STB10-12 actions to FR-FILESYNC-001#ac-mirror.</remarks>
    private static Screen BuildProduction(LibraryViewModel library, PlaylistDraftViewModel draft, ShellViewModel shell,
        MediaSyncViewModel media, SyncListViewModel syncList, DeviceExportViewModel export)
    {
        var root = new LibraryView(library, draft, new SyncWorkspaceView(media, syncList, export), shell);
        async Task Settle()
        {
            await (shell.NavigateCommand.ExecutionTask ?? Task.CompletedTask);
            await Task.WhenAll(media.OpenMirrorsCommand.ExecutionTask ?? Task.CompletedTask,
                media.PauseMirrorCommand.ExecutionTask ?? Task.CompletedTask,
                media.ResumeMirrorCommand.ExecutionTask ?? Task.CompletedTask);
        }
        return new(root, Settle, () => media.RefreshDirectoryAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>Provides an independent scripted view for the positive and deliberate rejection cases.</summary>
    /// <remarks>2026-11-26: Prove the FR-FILESYNC-001#ac-mirror assertions before wiring production controls.</remarks>
    private static Screen BuildMock(MirrorFixture port, Cursor wait)
    {
        var directory = Named(new Button { Content = "PC Mirrors", IsVisible = false }, "Sync.PcMirrors");
        var cards = Named(new StackPanel { IsVisible = false }, "Sync.Mirrors");
        var navigation = Named(new Button { Content = "Sync" }, "Workspace.Sync");
        var root = new StackPanel { Children = { navigation, directory, cards } };
        var pending = Task.CompletedTask;
        navigation.Click += (_, _) => directory.IsVisible = true;
        directory.Click += (_, _) => { cards.IsVisible = true; Project(); };

        void Project()
        {
            cards.Children.Clear();
            Add(StudioShare, port.Paused, port.Received, port.Revision);
            Add(LivingRoomShare, true, 43, 11);
        }

        void Add(Guid share, bool paused, long received, long revision)
        {
            var suffix = share.ToString("N");
            var phase = paused ? "Paused" : "Transferring";
            var button = Named(new Button { Content = paused ? "▶" : "Ⅱ" }, $"SCR49.{(paused ? "C02" : "C01")}.{suffix}");
            button.Click += (_, _) => pending = Apply();
            cards.Children.Add(Named(new TextBlock { Text = phase }, $"Sync.Mirror.{suffix}.Phase"));
            cards.Children.Add(Named(new TextBlock { Text = $"{received} of 100 files" + (paused ? " · Paused" : string.Empty) },
                $"Sync.Mirror.{suffix}.Files"));
            cards.Children.Add(button);

            async Task Apply()
            {
                cards.IsEnabled = false;
                if (port.Fixture != "no wait pointer")
                    cards.Cursor = wait;
                await port.ApplyAsync(new(port.Fixture == "wrong share" ? LivingRoomShare : share, !paused, revision),
                    TestContext.Current.CancellationToken);
                cards.IsEnabled = true;
                cards.Cursor = null;
                Project();
            }
        }

        return new(root, () => pending, () => { Project(); return Task.CompletedTask; });
    }

    private static T Named<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }

    private sealed record Screen(Control Root, Func<Task> Settle, Func<Task> Refresh);

    /// <summary>Returns independent host snapshots and records every exact command seen at the port.</summary>
    /// <remarks>2026-11-26: Supply reproducible progress and mutation results for FR-FILESYNC-001#ac-mirror.</remarks>
    private sealed class MirrorFixture(string fixture) : IQueryHandler<GetMediaSyncState, MediaSyncState>,
        ICommandHandler<SetMirrorPaused, MediaSyncState>
    {
        public string Fixture { get; } = fixture;
        public List<SetMirrorPaused> Requests { get; } = [];
        public TaskCompletionSource ReleasePause { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long Received { get; set; } = 78;
        public long Revision { get; private set; } = 7;
        public bool Paused { get; private set; }

        public Task<Outcome<MediaSyncState>> HandleAsync(GetMediaSyncState request, RequestContext context, CancellationToken token) =>
            Task.FromResult<Outcome<MediaSyncState>>(new Outcome<MediaSyncState>.Success(Snapshot()));

        public async Task<Outcome<MediaSyncState>> HandleAsync(SetMirrorPaused request, CommandContext context, CancellationToken token)
        {
            await ApplyAsync(request, token).ConfigureAwait(false);
            return new Outcome<MediaSyncState>.Success(Snapshot());
        }

        private MediaSyncState Snapshot() => new(20 + Revision - 7,
            [new(StudioPeer, "Studio PC", MediaPeerKind.PcMirror, true, 1), new(LivingRoomPeer, "Living Room PC", MediaPeerKind.PcMirror, true, 1),
                new(Phone, "Pixel 6", MediaPeerKind.Android, true, 1)],
            [new(StudioShare, StudioPeer, Paused, Revision)
            {
                Progress = new(Paused ? MediaSharePhase.Paused : MediaSharePhase.Transferring, Received, 100, null)
            }, new(LivingRoomShare, LivingRoomPeer, true, 11) { Progress = new(MediaSharePhase.Paused, 43, 100, null) }]);

        public async Task ApplyAsync(SetMirrorPaused request, CancellationToken token)
        {
            Requests.Add(request);
            if (request.Paused)
                await ReleasePause.Task.WaitAsync(token);
            Paused = request.Paused;
            Revision++;
            Received = (Fixture, Paused) switch
            {
                ("lost pause progress", true) => 0,
                ("premature progress", false) => 84,
                _ => Received
            };
        }
    }
}
