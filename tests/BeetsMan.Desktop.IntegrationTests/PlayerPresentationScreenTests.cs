using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Styling;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Extensions;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Tests;
using BeetsMan.Desktop.Views;
using Grpc.Core;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Verifies the presentation chooser and continuity through the compact and visualization surfaces.</summary>
/// <remarks>2026-11-26: Exercise SCR16 through SCR18, STB04 and STB21 for FR-PLAYER-001#ac-modes.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed partial class PlayerPresentationScreenTests
{
    private static readonly Guid WindowId = new("d6130000-0000-0000-0000-000000000001");
    private static readonly Guid SessionId = new("d6130000-0000-0000-0000-000000000002");
    private static readonly Guid TrackId = new("d6130000-0000-0000-0000-000000000003");
    private static readonly ShellState Initial = new(WindowId, 1, new(Workspace.NowPlaying), PresentationMode.Normal,
        PresentationMode.Normal, SessionId, []);

    /// <summary>Checks independent queue visibility in both full-screen layouts against a live playback projection.</summary>
    /// <remarks>2026-12-29: Bind the reviewed screen replay for FR-PLAYQUEUE-001#ac-fullscreen-queue to mounted controls.</remarks>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task FullScreenQueuePanelsKeepIndependentVisibilityAndOneLiveTransport()
    {
        var token = TestContext.Current.CancellationToken;
        var ui = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await ui.Dispatch(async () =>
        {
            var port = new PresentationPort();
            var bus = new RequestDispatcher.Builder().RegisterCommand<ChangePresentation, ShellState>(port)
                .RegisterCommand<Transport, PlaybackState>(port).Build();
            var services = new PresentationServices(bus, new AvaloniaUiScheduler());
            var playback = new PlaybackPresentation(SessionId);
            using var shell = new ShellViewModel(services, WindowId, Initial);
            using var player = new PlaybackViewModel(services, playback);
            using var queue = new QueueViewModel(services, playback);
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            var view = new LibraryView(library, draft, shell: shell, player: player, queue: queue);
            var window = new Window { Width = 1080, Height = 690, Content = view };
            var entry = new QueueEntry(Guid.NewGuid(), TrackId);
            var state = port.Player with { Queue = port.Player.Queue with { Entries = [entry] } };
            await player.ReceiveAsync(state);
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                const string now = "Player.FullNowPlaying";
                const string visualizer = "Player.FullVisualization";

                T Find<T>(string id) where T : Control =>
                    Assert.Single(view.GetVisualDescendants().OfType<T>(), item => AutomationProperties.GetAutomationId(item) == id);

                async Task Click(string id)
                {
                    window.UpdateLayout();
                    var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                    var node = Assert.Single(snapshot.Nodes, item => item.AutomationId == id && item.IsVisible && item.IsEnabled);
                    var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
                    Assert.True(result.Succeeded, result.Message);
                }

                async Task Enter(PresentationMode mode, string transport)
                {
                    await shell.ChangePresentationCommand.ExecuteAsync(new ModeSelection(mode));
                    window.UpdateLayout();
                    Assert.Equal(WindowState.FullScreen, window.WindowState);
                    var pause = Find<Button>(transport);
                    Assert.True(pause.IsEffectivelyVisible && pause.IsEffectivelyEnabled);
                    Assert.Equal("Pause", AutomationProperties.GetName(pause));
                    Assert.Equal(SessionId, shell.State!.PlaybackSessionId);
                }

                CheckBox VisibleOccurrence()
                {
                    window.UpdateLayout();
                    return Assert.Single(view.GetVisualDescendants().OfType<CheckBox>(), item =>
                        item.IsEffectivelyVisible && AutomationProperties.GetAutomationId(item) == $"Queue.Occurrence.{entry.EntryId}.Checked");
                }

                await Enter(PresentationMode.FullNowPlaying, now + ".PlayPause");
                Assert.False(Find<QueueView>(now + ".Queue").IsEffectivelyVisible);
                await Click(now + ".QueueToggle");
                Assert.True(VisibleOccurrence().IsChecked);
                await Enter(PresentationMode.FullVisualization, "SCR18.C02");
                Assert.False(Find<QueueView>(visualizer + ".Queue").IsEffectivelyVisible);
                await Click(visualizer + ".QueueToggle");
                Assert.True(VisibleOccurrence().IsChecked);
                state = state with { Revision = state.Revision + 1,
                    Queue = state.Queue with { Entries = [entry with { IsChecked = false }], QueueRevision = 2 } };
                await player.ReceiveAsync(state);
                Assert.False(VisibleOccurrence().IsChecked);
                await Click(visualizer + ".QueueToggle");
                Assert.False(Find<QueueView>(visualizer + ".Queue").IsEffectivelyVisible);
                await Enter(PresentationMode.FullNowPlaying, now + ".PlayPause");
                Assert.False(VisibleOccurrence().IsChecked);
                await Click(now + ".QueueToggle");
                Assert.False(Find<QueueView>(now + ".Queue").IsEffectivelyVisible);
                Assert.Same(state, player.State);
                Assert.All(port.Writes, item => Assert.IsType<ChangePresentation>(item));
                await Click(now + ".PlayPause");
                var transportRequest = Assert.IsType<Transport>(port.Writes.Last());
                Assert.Equal(SessionId, transportRequest.SessionId);
            }, token);
            return true;
        }, token);
    }

    /// <summary>Verifies that fullscreen master volume sends live changes and respects capability.</summary>
    /// <remarks>2026-11-27: Exercise FR-PLAYER-001#ac-transport and FR-PLAYER-001#ac-modes with the shared session in SCR18.</remarks>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("hidden", "show master volume")]
    [InlineData("deferred", "apply before release")]
    [InlineData("unsupported", "disable unsupported volume")]
    [InlineData("production", null)]
    [Trait("Category", "Integration")]
    public async Task FullscreenVolumeAdjustsSharedOutput(string fixture, string? rejected)
    {
        var token = TestContext.Current.CancellationToken;
        var ui = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await ui.Dispatch(async () =>
        {
            var port = new PresentationPort();
            var bus = new RequestDispatcher.Builder().RegisterCommand<SetMix, PlaybackState>(port).Build();
            var services = new PresentationServices(bus, new AvaloniaUiScheduler());
            var playback = new PlaybackPresentation(SessionId);
            using var player = new PlaybackViewModel(services, playback);
            using var shell = new ShellViewModel(services, WindowId, Initial with { Mode = PresentationMode.FullVisualization });
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            await player.ReceiveAsync(port.Player);
            var production = fixture == "production";
            Control root;
            Slider? mock = null;
            if (production)
                root = new LibraryView(library, draft, shell: shell, player: player);
            else
            {
                var control = new Slider { Maximum = 100, Value = 72, IsVisible = fixture != "hidden",
                    IsEnabled = player.SetVolumeCommand.CanExecute(0.72) };
                control.ValueChanged += (_, _) =>
                {
                    if (fixture != "deferred")
                        player.SetVolumeCommand.Execute(control.Value / 100);
                };
                root = mock = control;
            }
            var window = new Window { Content = root, Width = 1080, Height = 690 };
            window.Show();
            try
            {
                async Task Verify()
                {
                    window.UpdateLayout();
                    var slider = mock ?? Assert.Single(window.GetVisualDescendants().OfType<PlaybackValueSlider>(),
                        item => AutomationProperties.GetAutomationId(item) == "Player.FullVisualization.Volume");
                    Assert.True(slider.IsEffectivelyVisible, "Fullscreen must show master volume.");
                    Assert.True(slider.IsEffectivelyEnabled);
                    Assert.Equal(72, slider.Value);
                    var gesture = slider as PlaybackValueSlider;
                    gesture?.Begin();
                    foreach (var value in new[] { 56d, 31d })
                    {
                        slider.Value = value;
                        if (player.SetVolumeCommand.ExecutionTask is { } task)
                            await task.WaitAsync(token);
                        Assert.True(port.Writes.LastOrDefault() is SetMix { Edit: MixEdit.MasterGain gain } &&
                            gain.Gain == value / 100, "Fullscreen changes must apply before release.");
                    }
                    Assert.Collection(port.Writes, first => Assert.Equal(new SetMix(SessionId, new MixEdit.MasterGain(0.56)), first),
                        second => Assert.Equal(new SetMix(SessionId, new MixEdit.MasterGain(0.31)), second));
                    if (gesture is not null)
                    {
                        await gesture.EndAsync();
                        RemoteControlIntegrationTests.CaptureEvidence(window, "stb04-fullscreen-master-volume.png");
                    }
                    Assert.Equal(TrackId, player.State!.ActiveTrackId);
                    Assert.Equal(TimeSpan.FromSeconds(102), player.State.Position);
                    await player.ReceiveAsync(port.Player with { Revision = port.Player.Revision + 1,
                        Capabilities = port.Player.Capabilities & ~PlaybackCapabilities.Volume });
                    if (mock is not null)
                        mock.IsEnabled = fixture == "unsupported" || player.SetVolumeCommand.CanExecute(0.31);
                    Assert.True(!slider.IsEffectivelyEnabled, "Fullscreen must disable unsupported volume.");
                    Assert.Equal(2, port.Writes.Count);
                }

                if (rejected is null)
                    await Verify();
                else
                    Assert.Contains(rejected, (await Assert.ThrowsAnyAsync<XunitException>(Verify)).Message, StringComparison.Ordinal);
            }
            finally { window.Close(); }
            return true;
        }, token);
    }

    /// <summary>Checks that icon-only actions stay readable in front of the dark visualization.</summary>
    /// <remarks>2026-11-26: Reject the low-contrast hover state for FR-PLAYER-001#ac-modes and SCR17/SCR18.</remarks>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [Trait("Category", "Integration")]
    public async Task VisualizationActionsRemainReadable(bool darkTheme, bool defective)
    {
        var ui = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await ui.Dispatch(() =>
        {
            var button = new Button { Foreground = Brushes.White, Background = Brushes.DarkGreen,
                Content = new PathIcon { Data = Geometry.Parse("M 1,0 H 11 V 10 H 1 Z") } };
            button.Resources["ButtonBackgroundPointerOver"] = Brushes.DarkGreen;
            button.Resources["ButtonForegroundPointerOver"] = defective ? Brushes.DarkGreen : Brushes.White;
            button.Resources["ButtonBackgroundPressed"] = Brushes.DarkGreen;
            button.Resources["ButtonForegroundPressed"] = Brushes.White;
            var window = new Window { Content = button, Width = 1080, Height = 690,
                RequestedThemeVariant = darkTheme ? ThemeVariant.Dark : ThemeVariant.Light };
            window.Show();
            try
            {
                window.UpdateLayout();
                if (defective)
                    Assert.Contains("pointerover", Assert.ThrowsAny<XunitException>(() => StartupExperienceTests.VerifyContrast(button)).Message);
                else
                    StartupExperienceTests.VerifyContrast(button);
            }
            finally { window.Close(); }
        }, TestContext.Current.CancellationToken);
    }

    /// <summary>Checks the actual bounded and full visualization buttons in either application theme.</summary>
    /// <remarks>2026-11-26: Bind the contrast assertion to the FR-PLAYER-001#ac-modes production view.</remarks>
    [Theory]
    [InlineData(false, PresentationMode.BoundedVisualization)]
    [InlineData(true, PresentationMode.BoundedVisualization)]
    [InlineData(false, PresentationMode.FullVisualization)]
    [InlineData(true, PresentationMode.FullVisualization)]
    [Trait("Category", "Integration")]
    public async Task ActualVisualizationActionsRemainReadable(bool darkTheme, PresentationMode mode)
    {
        var token = TestContext.Current.CancellationToken;
        var ui = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await ui.Dispatch<bool>(async () =>
        {
            var initial = Initial with { Mode = mode };
            var services = new PresentationServices(new RequestDispatcher.Builder().Build(), new AvaloniaUiScheduler());
            var playback = new PlaybackPresentation(SessionId);
            using var shell = new ShellViewModel(services, WindowId, initial);
            using var player = new PlaybackViewModel(services, playback);
            using var extensions = new ExtensionsViewModel(services, Guid.NewGuid(), playback);
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            await extensions.ReceiveAsync(new VisualizationState(SessionId, 1, new("levels", "example.scope", "2.0.0"), true,
                DetachedReason: "plugin-worker-timeout"));
            var root = new LibraryView(library, draft, shell: shell, player: player, extensions: extensions);
            var window = new Window { Content = root, Width = 1080, Height = 690,
                RequestedThemeVariant = darkTheme ? ThemeVariant.Dark : ThemeVariant.Light };
            window.Show();
            try
            {
                window.UpdateLayout();
                var ids = mode == PresentationMode.BoundedVisualization
                    ? new[] { "SCR17.C01", "SCR17.C02" } : ["SCR18.C01"];
                foreach (var id in ids.Append("Player.Visualization.Picker.Open").Append("Player.Visualization.Diagnostics"))
                {
                    var button = Assert.Single(window.GetVisualDescendants().OfType<Button>(), item =>
                        AutomationProperties.GetAutomationId(item) == id && item.IsEffectivelyVisible && item.IsEffectivelyEnabled);
                    Assert.IsType<PathIcon>(button.Content);
                    StartupExperienceTests.VerifyContrast(button);
                }
                if (mode == PresentationMode.BoundedVisualization)
                    RemoteControlIntegrationTests.CaptureEvidence(window, darkTheme ? "toolbar-dark.png" : "toolbar-light.png");
            }
            finally { window.Close(); }
            return true;
        }, token);
    }

    /// <summary>Preserves the same track, timeline and windowed mode through chooser, full screen and Escape.</summary>
    /// <remarks>2026-11-26: Reject losing the clock, closing the wrong overlay, and choosing Normal instead of restoring.</remarks>
    /// <remarks>2026-11-28: Observe attached player hit areas through actual mode changes at every density for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("clock reset", "keep the current playback clock")]
    [InlineData("overlay retained", "close the opened chooser")]
    [InlineData("wrong restore", "request restoration of the windowed mode")]
    [InlineData("production", null, AppearancePreferences.Minimal)]
    [InlineData("production", null, AppearancePreferences.Normal)]
    [InlineData("production", null, AppearancePreferences.Spacious)]
    [Trait("Category", "Integration")]
    public async Task ModesPreserveSharedPlaybackAndRestorePreviousView(string fixture, string? rejected, string? density = null)
    {
        var token = TestContext.Current.CancellationToken;
        var ui = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await ui.Dispatch(async () =>
        {
            var port = new PresentationPort();
            var bus = new RequestDispatcher.Builder().RegisterCommand<OpenOverlay, ShellState>(port)
                .RegisterCommand<CloseOverlay, ShellState>(port).RegisterCommand<ChangePresentation, ShellState>(port)
                .RegisterCommand<Transport, PlaybackState>(port).Build();
            var services = new PresentationServices(bus, new AvaloniaUiScheduler());
            var playback = new PlaybackPresentation(SessionId);
            using var shell = new ShellViewModel(services, WindowId, Initial);
            using var player = new PlaybackViewModel(services, playback);
            using var extensions = new ExtensionsViewModel(services, Guid.NewGuid(), playback);
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            var driver = fixture == "production" ? BindProduction(shell, player, extensions, library, draft) : BindMock(shell, player, extensions, fixture);
            await player.ReceiveAsync(port.Player);
            var window = new Window { Width = 1080, Height = 690, Content = driver.Root };
            try
            {
                DesktopSpacing.Apply(density);
                await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
                {
                    Task Run() => VerifyAsync(driver, shell, player, extensions, port, client, headers, deadline, token,
                        density is null ? null : mode => VerifyVisibleMode(window, driver, mode, density));
                    if (rejected is null)
                        await Run();
                    else
                        Assert.Contains(rejected, (await Assert.ThrowsAnyAsync<XunitException>(Run)).Message, StringComparison.Ordinal);
                }, token);
            }
            finally { DesktopSpacing.Apply(AppearancePreferences.Normal); }
            return true;
        }, token);
    }

    /// <summary>Measures the live transport and each visible mode action after the shell acknowledges a presentation.</summary>
    /// <remarks>2026-11-28: Bind the mock-gated observations for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    private static void VerifyVisibleMode(Window window, Driver driver, PresentationMode expected, string density)
    {
        window.UpdateLayout();
        var observed = driver.VisibleMode();
        var playId = observed switch
        {
            PresentationMode.Minimum => "SCR16.C01",
            PresentationMode.FullVisualization => "SCR18.C02",
            _ => "Player.PlayPause"
        };
        var controls = window.GetVisualDescendants().OfType<Control>().Where(control => control.IsEffectivelyVisible)
            .ToLookup(AutomationProperties.GetAutomationId);
        var play = Assert.IsType<Button>(Assert.Single(controls[playId]));
        var seek = Assert.IsAssignableFrom<Slider>(Assert.Single(controls["Player.Seek"]));
        var volume = Assert.Single(controls["Player.Minimum.Volume"].Concat(controls["Player.FullVisualization.Volume"]).DefaultIfEmpty());
        string[] modeActions = ["Player.Presentation.Open", "SCR16.C02", "SCR17.C01", "SCR17.C02", "SCR18.C01"];
        var visibleActions = modeActions.Where(id => controls.Contains(id)).ToArray();
        WhitespaceAssertions.VerifyVisiblePlayerMode(new(observed.ToString(), density,
            Assert.IsType<Border>(Assert.Single(window.GetVisualDescendants().OfType<PlaybackBar>()).Content).Padding.Top,
            WhitespaceGeometry.Observe(play, window), WhitespaceGeometry.Observe(seek, window),
            volume is null ? null : AutomationProperties.GetAutomationId(volume),
            volume is null ? null : WhitespaceGeometry.Observe(volume, window),
            visibleActions, window.WindowState == WindowState.FullScreen), expected.ToString(), density);
        Border? artwork = null;
        if (observed == PresentationMode.Minimum)
        {
            var title = Assert.Single(controls["Player.Minimum.Title"]);
            var header = Assert.IsType<Grid>(title.FindAncestorOfType<Grid>());
            artwork = Assert.Single(header.Children.OfType<Border>());
        }
        var plot = Assert.Single(controls["Player.Visualization.Values"].DefaultIfEmpty());
        WhitespaceAssertions.VerifyPlayerModeGeometry(new(window.Width, window.Height,
            [.. visibleActions.Select(id => WhitespaceGeometry.Observe(Assert.Single(controls[id]), window))],
            artwork is null ? null : WhitespaceGeometry.Observe(artwork, window),
            plot is null ? null : WhitespaceGeometry.Observe(plot, window)), expected.ToString());
        RemoteControlIntegrationTests.CaptureEvidence(window, $"player-whitespace-{observed}-{density}.png");
    }

    /// <summary>Observes the real shared bar, visible visualization and owning window geometry.</summary>
    /// <remarks>2026-11-26: Bind the same mode and restore assertions to the normal Library composition.</remarks>
    private static Driver BindProduction(ShellViewModel shell, PlaybackViewModel player, ExtensionsViewModel extensions,
        LibraryViewModel library, PlaylistDraftViewModel draft)
    {
        var view = new LibraryView(library, draft, shell: shell, player: player, extensions: extensions);
        T Find<T>(string id) where T : Control
        {
            view.UpdateLayout();
            return Assert.Single(view.GetVisualDescendants().OfType<T>(), item => AutomationProperties.GetAutomationId(item) == id);
        }
        Window Window() => Assert.IsType<Window>(TopLevel.GetTopLevel(view));
        PresentationMode Mode()
        {
            if (Find<Border>("Player.Minimum").IsEffectivelyVisible)
                return PresentationMode.Minimum;
            if (Find<Grid>("Player.Visualization").IsEffectivelyVisible)
                return Find<Button>("SCR18.C01").IsEffectivelyVisible ? PresentationMode.FullVisualization : PresentationMode.BoundedVisualization;
            return PresentationMode.Normal;
        }
        Button ActiveTransport() => Find<Button>(Mode() switch
        {
            PresentationMode.Minimum => "SCR16.C01",
            PresentationMode.FullVisualization => "SCR18.C02",
            _ => "Player.PlayPause"
        });
        return new(view, Mode, () => Find<Border>("Player.Presentation.Chooser").IsEffectivelyVisible,
            () => view.GetVisualDescendants().OfType<Button>().Count(control => control.IsEffectivelyVisible &&
                AutomationProperties.GetAutomationId(control)?.StartsWith("Player.Presentation.Choose.", StringComparison.Ordinal) == true),
            () => !Window().CanResize && Window().Width == 650, () => Window().WindowState == WindowState.FullScreen,
            () => Find<TextBlock>("Player.Elapsed").Text!, () => AutomationProperties.GetName(ActiveTransport())!,
            () => Find<VisualizationSurface>("Player.Visualization.Values").Levels.ToArray(),
            () => Find<TextBlock>("Player.Visualization.Status").Text!, async () =>
            {
                var ev = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape };
                ActiveTransport().RaiseEvent(ev);
                Assert.True(ev.Handled);
                await Assert.IsAssignableFrom<Task>(shell.ChangePresentationCommand.ExecutionTask).WaitAsync(TestContext.Current.CancellationToken);
            });
    }

    /// <summary>Checks the visible presentations and their exact shell and playback requests.</summary>
    private static async Task VerifyAsync(Driver driver, ShellViewModel shell, PlaybackViewModel player, ExtensionsViewModel extensions,
        PresentationPort port, RemoteControl.RemoteControlClient client, Metadata headers, DateTime deadline, CancellationToken token,
        Action<PresentationMode>? observeLayout)
    {
        async Task Click(string id)
        {
            var view = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
            var node = Assert.Single(view.Nodes.Where(node => node.IsEnabled && node.IsVisible).Select(node => (node.AutomationId, node.Id)), item => item.AutomationId == id);
            var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
            Assert.True(result.Succeeded, result.Message);
        }

        Task Wait(Task? task) => Assert.IsAssignableFrom<Task>(task).WaitAsync(token);
        async Task Drain(Func<bool> ready)
        {
            for (var attempt = 0; attempt < 40 && !ready(); attempt++)
                await Task.Delay(10, token);
        }

        async Task Open()
        {
            await Click("Player.Presentation.Open");
            await Wait(shell.OpenPresentationChooserCommand.ExecutionTask);
            Assert.Equal(new OpenOverlay(WindowId, WindowId, new OverlayIntent.ChoosePresentation()), port.Writes.Last());
            Assert.True(driver.ChooserVisible());
            Assert.Equal(4, driver.Choices());
        }

        async Task Choose(PresentationMode mode)
        {
            var overlay = Assert.Single(shell.State!.Overlays);
            await Click($"Player.Presentation.Choose.{mode}");
            await Wait(shell.ChangePresentationCommand.ExecutionTask);
            await Drain(() => shell.State.Overlays.IsEmpty);
            Assert.True(shell.State.Overlays.IsEmpty && !driver.ChooserVisible(), "Choosing a mode must close the opened chooser.");
            Assert.Equal(new ChangePresentation(WindowId, new(mode)), port.Writes[^2]);
            Assert.Equal(new CloseOverlay(WindowId, overlay.OverlayId, OverlayCloseReason.Close), port.Writes[^1]);
            Assert.Equal(mode, driver.VisibleMode());
            Assert.Equal(SessionId, shell.State.PlaybackSessionId);
        }

        observeLayout?.Invoke(PresentationMode.Normal);
        await Open();
        await Choose(PresentationMode.Minimum);
        observeLayout?.Invoke(PresentationMode.Minimum);
        Assert.True(driver.Compact(), "Minimum must use the compact windowed surface.");
        Assert.True(driver.Elapsed() == "1:42", "Changing modes must keep the current playback clock.");
        Assert.Equal("Pause", driver.PlayAction());
        await Click("SCR16.C02");
        await Wait(shell.ChangePresentationCommand.ExecutionTask);
        Assert.Equal(PresentationMode.Normal, driver.VisibleMode());

        await Open();
        await Choose(PresentationMode.BoundedVisualization);
        observeLayout?.Invoke(PresentationMode.BoundedVisualization);
        await extensions.ReceiveAsync(new VisualizationState(SessionId, 2, VisualizationChoice.Spectrum, true, new(10, [0.24f, 0.8f, 0.4f])));
        Assert.Equal(new[] { 0.24f, 0.8f, 0.4f }, driver.Levels());
        await Click("SCR17.C01");
        await Wait(shell.ChangePresentationCommand.ExecutionTask);
        Assert.Equal(new ChangePresentation(WindowId, new(PresentationMode.FullVisualization)), port.Writes.Last());
        Assert.Equal(PresentationMode.FullVisualization, driver.VisibleMode());
        Assert.True(driver.FullScreen());
        observeLayout?.Invoke(PresentationMode.FullVisualization);
        Assert.Equal(new[] { 0.24f, 0.8f, 0.4f }, driver.Levels());
        await player.ReceiveAsync(port.Advance(119));
        Assert.Equal("1:59", driver.Elapsed());
        await Click("SCR18.C02");
        await Wait(player.PlayPauseCommand.ExecutionTask);
        Assert.Equal(new Transport(SessionId, TransportAction.Pause), port.Writes.Last());
        Assert.Equal("Play", driver.PlayAction());
        await driver.Escape();
        Assert.True(port.Writes.Last() is ChangePresentation { ModeOrRestore.Mode: null }, "Escape must request restoration of the windowed mode.");
        Assert.Equal(PresentationMode.BoundedVisualization, driver.VisibleMode());
        Assert.False(driver.FullScreen());
        Assert.Equal("1:59", driver.Elapsed());
        await extensions.ReceiveAsync(new VisualizationState(SessionId, 3, VisualizationChoice.Spectrum, true, DetachedReason: "worker-timeout"));
        Assert.Empty(driver.Levels());
        Assert.Contains("worker-timeout", driver.VisualizationStatus(), StringComparison.Ordinal);
        Assert.Equal("Play", driver.PlayAction());
        Assert.Equal(TrackId, player.State!.ActiveTrackId);
    }

    /// <summary>Models the approved mode interactions independently of the production layout.</summary>
    private static Driver BindMock(ShellViewModel shell, PlaybackViewModel player, ExtensionsViewModel extensions, string fixture)
    {
        var root = new StackPanel();
        Button Action(string id, Func<Task> execute)
        {
            var button = new Button { Content = id };
            AutomationProperties.SetAutomationId(button, id);
            button.Click += async (_, _) => await execute();
            root.Children.Add(button);
            return button;
        }
        Task Change(PresentationMode mode) => shell.ChangePresentationCommand.ExecuteAsync(new(mode));
        Action("Player.Presentation.Open", () => shell.OpenPresentationChooserCommand.ExecuteAsync(null));
        foreach (var mode in Enum.GetValues<PresentationMode>())
        {
            Action($"Player.Presentation.Choose.{mode}", async () =>
            {
                var overlay = shell.State!.Overlays[^1].OverlayId;
                await Change(mode);
                if (fixture != "overlay retained")
                    await shell.CloseDialogCommand.ExecuteAsync(overlay);
            });
        }
        Action("SCR16.C02", () => Change(PresentationMode.Normal));
        Action("SCR17.C01", () => Change(PresentationMode.FullVisualization));
        Action("SCR18.C02", () => player.PlayPauseCommand.ExecuteAsync(null));
        return new(root, () => shell.State!.Mode, () => !shell.State!.Overlays.IsEmpty, () => 4, () => shell.State!.Mode == PresentationMode.Minimum,
            () => shell.State!.Mode == PresentationMode.FullVisualization,
            () => fixture == "clock reset" ? "0:00" : player.State!.Position.ToString("m\\:ss", System.Globalization.CultureInfo.InvariantCulture),
            () => player.State!.Status == TransportStatus.Playing ? "Pause" : "Play", () => extensions.Visualization?.Frame?.Values.ToArray() ?? [],
            () => extensions.Visualization?.DetachedReason ?? string.Empty,
            () => shell.ChangePresentationCommand.ExecuteAsync(fixture == "wrong restore" ? new(PresentationMode.Normal) : ModeSelection.RestoreWindowed));
    }

    private sealed record Driver(Control Root, Func<PresentationMode> VisibleMode, Func<bool> ChooserVisible, Func<int> Choices, Func<bool> Compact,
        Func<bool> FullScreen, Func<string> Elapsed, Func<string> PlayAction, Func<float[]> Levels, Func<string> VisualizationStatus, Func<Task> Escape);

    /// <summary>Records the typed shell requests and supplies a deterministic playback snapshot.</summary>
    private sealed class PresentationPort : ICommandHandler<OpenOverlay, ShellState>, ICommandHandler<CloseOverlay, ShellState>,
        ICommandHandler<ChangePresentation, ShellState>, ICommandHandler<Transport, PlaybackState>, ICommandHandler<SetMix, PlaybackState>
    {
        private readonly ShellHandlers shell = new(Initial, null);
        internal List<object> Writes { get; } = [];
        internal PlaybackState Player { get; private set; } = new(SessionId, 1, new(1, [], false),
            PlaybackCapabilities.Transport | PlaybackCapabilities.Seek | PlaybackCapabilities.Volume | PlaybackCapabilities.Visualization,
            TransportStatus.Playing, TrackId, TimeSpan.FromSeconds(102), TimeSpan.FromSeconds(266),
            Output: new(0.72, 0, false, false, [], false));

        public Task<Outcome<ShellState>> HandleAsync(OpenOverlay command, CommandContext context, CancellationToken token)
        {
            Writes.Add(command);
            return shell.HandleAsync(command, context, token);
        }

        public Task<Outcome<ShellState>> HandleAsync(CloseOverlay command, CommandContext context, CancellationToken token)
        {
            Writes.Add(command);
            return shell.HandleAsync(command, context, token);
        }

        public Task<Outcome<ShellState>> HandleAsync(ChangePresentation command, CommandContext context, CancellationToken token)
        {
            Writes.Add(command);
            return shell.HandleAsync(command, context, token);
        }

        public Task<Outcome<PlaybackState>> HandleAsync(Transport command, CommandContext context, CancellationToken token)
        {
            Writes.Add(command);
            Player = Player with { Revision = Player.Revision + 1, Status = TransportStatus.Paused };
            return Task.FromResult<Outcome<PlaybackState>>(new Outcome<PlaybackState>.Success(Player));
        }

        /// <summary>Records the master gain update and retains the active track and clock.</summary>
        /// <remarks>2026-11-27: Pin the SCR18 volume reply for FR-PLAYER-001#ac-transport.</remarks>
        public Task<Outcome<PlaybackState>> HandleAsync(SetMix command, CommandContext context, CancellationToken token)
        {
            Writes.Add(command);
            var gain = Assert.IsType<MixEdit.MasterGain>(command.Edit);
            Player = Player with { Revision = Player.Revision + 1, Output = Player.Output! with { Gain = gain.Gain } };
            return Task.FromResult<Outcome<PlaybackState>>(new Outcome<PlaybackState>.Success(Player));
        }

        internal PlaybackState Advance(double position) => Player = Player with { Revision = Player.Revision + 1, Position = TimeSpan.FromSeconds(position) };
    }
}
