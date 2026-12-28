using System.Collections.Immutable;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Media.Imaging;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Grpc.Core;
using Xunit;
using static BeetsMan.Desktop.Tests.ShortcutCaptureContractMockTests;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises the pinned capture assertions through the real Settings rows and contextual key handler.</summary>
/// <remarks>2026-12-04: Bind TEST-DESKTOPNAV-001 using RemoteControl actions, simulated keys, and real shortcut handlers.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
[Trait("Category", "Integration")]
public sealed class ShortcutCaptureBindingTests
{
    [Theory]
    [InlineData("Save")]
    [InlineData("Cancel")]
    [InlineData("Conflict")]
    [InlineData("Denied")]
    public Task ShortcutCaptureOwnsInput(string resolution) => Bind(source => VerifyCapture(source, resolution));

    [Theory]
    [InlineData(1280, true)]
    [InlineData(700, false)]
    public Task ShortcutAssignFollowsSelectedRow(int width, bool save) => Bind(source => VerifySecondRow(source, width, save));

    [Theory]
    [InlineData(false, false, "Minimal")]
    [InlineData(false, false, "Normal")]
    [InlineData(false, false, "Spacious")]
    [InlineData(false, true, "Minimal")]
    [InlineData(false, true, "Normal")]
    [InlineData(false, true, "Spacious")]
    [InlineData(true, false, "Minimal")]
    [InlineData(true, false, "Normal")]
    [InlineData(true, false, "Spacious")]
    [InlineData(true, true, "Minimal")]
    [InlineData(true, true, "Normal")]
    [InlineData(true, true, "Spacious")]
    public Task AdaptiveSettingsRetainsChangedCardValues(bool dark, bool connected, string density) =>
        Bind(source => VerifyAdaptive(source, dark, connected, density), connected);

    private static async Task Bind(Action<ICaptureObservation> verify, bool connected = false)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var transport = new PlaybackProbe();
            await using var handlers = new ShortcutHandlers(new ShortcutStore());
            var windowId = Guid.NewGuid();
            var initial = new ShellState(windowId, 0, new(Workspace.Library), PresentationMode.Normal, PresentationMode.Normal,
                transport.State.SessionId, []);
            var builder = new ShellHandlers(initial, null).Register(new RequestDispatcher.Builder());
            builder.RegisterQuery<GetShortcutBindings, ShortcutSnapshot>(handlers)
                .RegisterQuery<ResolveContextualShortcut, ShortcutResolution>(handlers)
                .RegisterCommand<AssignShortcut, ShortcutSnapshot>(new AssignmentProbe(handlers, transport))
                .RegisterCommand<Transport, PlaybackState>(transport);
            var services = new PresentationServices(builder.Build(), new AvaloniaUiScheduler());
            var playback = new PlaybackPresentation(transport.State.SessionId);
            playback.Apply(transport.State);
            using var shell = new ShellViewModel(services, windowId, initial);
            using var host = connected ? new HostLibraryViewModel(services, Guid.NewGuid(), Guid.NewGuid()) : null;
            using var settings = new SettingsViewModel(services, Guid.NewGuid(), host);
            using var shortcuts = new ShortcutsViewModel(services, Guid.NewGuid());
            using var player = new PlaybackViewModel(services, playback);
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            var profile = Path.Combine(Path.GetTempPath(), $"beets-grid-shortcuts-{Guid.NewGuid():N}");
            var defaults = JsonBootstrapFile.ResolveDefaults(profile, profile);
            var root = new LibraryView(library, draft, shell: shell, player: player, settings: settings, shortcuts: shortcuts,
                storage: defaults, hasHost: connected) { Focusable = true };
            var window = new Window { Content = root, Width = 1280, Height = 800 };
            try
            {
                await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, _) =>
                {
                    var probe = new CaptureBinding(window, root, shell, shortcuts, settings, transport, client, headers, token);
                    await Task.Run(() => verify(probe), token);
                }, token, maxSnapshotBytes: 16 * 1024 * 1024);
            }
            finally { DesktopSpacing.Apply(AppearancePreferences.Normal); }
            return true;
        }, token);
    }

    private sealed class CaptureBinding(Window window, LibraryView root, ShellViewModel shell, ShortcutsViewModel shortcuts,
        SettingsViewModel settings, PlaybackProbe playback,
        RemoteControl.RemoteControlClient client, Metadata headers, CancellationToken token) : ICaptureObservation
    {
        private const string LibraryAction = "Open Library";
        private const string FocusAction = "Focus search";
        private readonly List<string> dispatched = [];

        public IReadOnlyList<string> Dispatched => dispatched;
        public IReadOnlyList<Assignment> SaveAttempts => playback.Attempts;

        public void ShowSettings(int width, bool dark, bool connected, string density) => Ui(async () =>
        {
            Assert.Equal(connected, settings.ImportDefaultsEditor is { IsActive: true });
            window.Width = width;
            window.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            DesktopSpacing.Apply(density.ToLowerInvariant());
            await Route(Workspace.Shortcuts);
        });

        public Card ReadCard() => Ui(() =>
        {
            var button = Control<Button>("SCR32.C01");
            var owner = Assert.IsType<Grid>(button.Parent).Children.OfType<Button>().Single(control => control != button);
            var label = AutomationProperties.GetName(owner)?.Split(" in ", StringSplitOptions.None)[0];
            var position = Assert.IsType<Point>(button.TranslatePoint(default, window));
            var card = Control<Border>("Shortcuts.BindingsCard");
            var width = (int)Math.Round(button.Bounds.Width);
            var viewport = new Avalonia.Rect(window.ClientSize);
            foreach (var ancestor in button.GetVisualAncestors().Where(ancestor => ancestor.ClipToBounds))
                if (ancestor.TranslatePoint(default, window) is { } origin)
                    viewport = viewport.Intersect(new(origin, ancestor.Bounds.Size));
            var visible = (int)Math.Round(viewport.Intersect(new(position, button.Bounds.Size)).Width);
            return new Card(label!, label, Gesture(label!), Control<ToggleButton>("Settings.Categories").IsEffectivelyVisible,
                window.ActualThemeVariant == ThemeVariant.Dark, settings.ImportDefaultsEditor is { IsActive: true }, (int)card.Padding.Left, width, visible);
        });

        public void SelectRow(string action) => Ui(async () =>
        {
            await Route(Workspace.Shortcuts);
            await Click(RowId(action));
        });

        public void AssignSelected() => Ui(() => Click("SCR32.C01"));

        public void Press(string gesture) => Ui(async () =>
        {
            var active = shortcuts.IsKeyboardCaptured;
            var prior = playback.Transports;
            if (!active)
            {
                if (gesture == "Ctrl+F")
                    await Route(Workspace.Library);
                else if (gesture is "Ctrl+L" or "Ctrl+Shift+L")
                    await Route(Workspace.NowPlaying);
                root.Focus();
            }
            var segments = gesture.Split('+');
            var key = Enum.Parse<Key>(segments[^1]);
            var physical = Enum.Parse<PhysicalKey>(segments[^1]);
            var modifiers = (segments.Contains("Ctrl") ? RawInputModifiers.Control : RawInputModifiers.None) |
                (segments.Contains("Shift") ? RawInputModifiers.Shift : RawInputModifiers.None);
            window.KeyPress(key, modifiers, physical, null);
            window.KeyRelease(key, modifiers, physical, null);
            await Settle();
            if (!active)
            {
                for (var attempt = 0; attempt < 16 && !Observed(); attempt++)
                {
                    await Task.Delay(16, token);
                    await Settle();
                }
            }
            if (playback.Transports != prior)
                dispatched.Add("Play or pause");
            if (gesture == "Ctrl+F" && Control<TextBox>("Library.SearchText").IsFocused)
                dispatched.Add(FocusAction);
            if (gesture is "Ctrl+L" or "Ctrl+Shift+L" && shell.State?.Route.Workspace == Workspace.Library)
                dispatched.Add(LibraryAction);

            bool Observed() => gesture switch
            {
                "Space" => playback.Transports != prior,
                "Ctrl+F" => Control<TextBox>("Library.SearchText").IsFocused,
                "Ctrl+L" or "Ctrl+Shift+L" => shell.State?.Route.Workspace == Workspace.Library,
                _ => false
            };
        });

        public void Save(string? rejection) => Ui(async () =>
        {
            playback.DenyAssignment = rejection == "denied";
            await Click("Shortcuts.Capture.Save");
            await Assert.IsAssignableFrom<Task>(shortcuts.SaveCapturedCommand.ExecutionTask).WaitAsync(token);
            await Settle();
        });

        public void Cancel() => Ui(() => Click(shortcuts.WinningBinding is null ? "Shortcuts.Capture.Cancel" : "SCR33.C02"));

        public string Binding(string action) => Ui(() => Gesture(action));

        /// <summary>Reads the shortcut controls on the UI dispatcher and writes their rendered frame on the test worker.</summary>
        /// <remarks>2026-12-27: Keep PNG encoding and file writes outside the TEST-SETTINGS-002#ac-fluent-settings-desktop dispatcher deadline.</remarks>
        public CaptureState? Capture()
        {
            var directory = Environment.GetEnvironmentVariable(RemoteControlTestApp.FramesDirectoryVariable);
            var observation = Ui<(CaptureState? State, WriteableBitmap? Frame, string? FileName)>(() =>
            {
                if (shortcuts.CaptureTarget is not { } target)
                    return default;
                var action = target.ActionId == ShortcutCatalog.OpenLibrary ? LibraryAction : FocusAction;
                var input = Control<TextBox>("Shortcuts.Capture");
                var feedback = shortcuts.WinningBinding is not null && Control<Border>("Shortcuts.Conflict").IsEffectivelyVisible
                    ? "assigned" : shortcuts.Failure?.Code;
                var state = feedback ?? (shortcuts.CaptureDraft is null ? "focused" : "candidate");
                var name = $"slice-002-shortcut-{target.ActionId}-{state}.png";
                var frame = directory is { Length: > 0 } ? RemoteControlIntegrationTests.CaptureEvidenceFrame(window) : null;
                try
                {
                    return (new CaptureState(action, input.IsFocused, Gesture(action), shortcuts.CaptureDraft?.Binding.Gesture, feedback), frame, name);
                }
                catch
                {
                    frame?.Dispose();
                    throw;
                }
            });
            using var evidence = observation.Frame;
            if (evidence is not null)
            {
                token.ThrowIfCancellationRequested();
                Assert.False(Dispatcher.UIThread.CheckAccess(), "PNG encoding and evidence writes must run on the test worker.");
                Assert.NotNull(directory);
                Assert.NotNull(observation.FileName);
                RemoteControlIntegrationTests.SaveEvidenceFrame(evidence, directory, observation.FileName);
            }
            return observation.State;
        }

        private string Gesture(string action) => Assert.IsType<string>(Control<TextBlock>(RowId(action) + ".Gesture").Text);
        private static string RowId(string action) => action == LibraryAction ? "Shortcuts.Player.OpenLibrary" : "Shortcuts.Library.Search";

        private async Task Route(Workspace workspace)
        {
            if (shell.State?.Route.Workspace != workspace)
                await shell.NavigateCommand.ExecuteAsync(new WorkspaceRoute(workspace));
            if (workspace == Workspace.Shortcuts)
                await Assert.IsAssignableFrom<Task>(shortcuts.LoadBindingsCommand.ExecutionTask).WaitAsync(token);
            await Settle();
        }

        /// <summary>Verifies a control is ready and invokes its action with bounded RemoteControl calls.</summary>
        /// <param name="id">The automation ID of the expected visible and enabled control.</param>
        /// <remarks>2026-12-27: Start each RPC deadline at the call rather than sharing the window launch deadline while exercising TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
        private async Task Click(string id)
        {
            Control<Control>(id).BringIntoView();
            await Settle();
            var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, DateTime.UtcNow.AddSeconds(15), token);
            var button = Assert.Single(snapshot.Nodes, node => node.AutomationId == id && node.IsVisible && node.IsEnabled);
            var applied = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = button.Id }, headers, DateTime.UtcNow.AddSeconds(15), token);
            Assert.True(applied.Succeeded, applied.Message);
            if (id == "SCR32.C01")
                await Assert.IsAssignableFrom<Task>(shortcuts.BeginCaptureCommand.ExecutionTask).WaitAsync(token);
            await Settle();
        }

        private async Task Settle()
        {
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
        }

        private T Control<T>(string id) where T : Control =>
            Assert.Single(window.GetVisualDescendants().OfType<T>(), control => AutomationProperties.GetAutomationId(control) == id);

        private void Ui(Func<Task> action) => Dispatcher.UIThread.InvokeAsync(action).WaitAsync(TimeSpan.FromSeconds(10), token).GetAwaiter().GetResult();
        private T Ui<T>(Func<T> action) => Dispatcher.UIThread.InvokeAsync(async () =>
        {
            await Settle();
            return action();
        }).WaitAsync(TimeSpan.FromSeconds(10), token).GetAwaiter().GetResult();
    }

    private sealed class ShortcutStore : IShortcutStore
    {
        private StoredShortcuts current = new(0, []);
        public Task<Outcome<StoredShortcuts>> ReadShortcutsAsync(CancellationToken token) => Success(current);
        public Task<Outcome<StoredShortcuts>> WriteShortcutsAsync(long expectedRevision, ImmutableArray<ShortcutBinding> bindings, CancellationToken token)
        {
            Assert.Equal(current.Revision, expectedRevision);
            current = new(current.Revision + 1, bindings);
            return Success(current);
        }
    }

    private sealed class AssignmentProbe(ShortcutHandlers handlers, PlaybackProbe probe) : ICommandHandler<AssignShortcut, ShortcutSnapshot>
    {
        public Task<Outcome<ShortcutSnapshot>> HandleAsync(AssignShortcut command, CommandContext context, CancellationToken token)
        {
            probe.Attempts.Add(new(command.ActionId == ShortcutCatalog.OpenLibrary ? "Open Library" : "Focus search", command.Gesture));
            return probe.DenyAssignment
                ? Task.FromResult<Outcome<ShortcutSnapshot>>(new Outcome<ShortcutSnapshot>.DependencyFailure("denied", false))
                : handlers.HandleAsync(command, context, token);
        }
    }

    private sealed class PlaybackProbe : ICommandHandler<Transport, PlaybackState>
    {
        internal PlaybackState State { get; private set; } = new(Guid.NewGuid(), 0, new(0, [], false, null),
            PlaybackCapabilities.Transport, TransportStatus.Paused);
        internal List<Assignment> Attempts { get; } = [];
        internal bool DenyAssignment { get; set; }
        internal int Transports { get; private set; }
        public Task<Outcome<PlaybackState>> HandleAsync(Transport command, CommandContext context, CancellationToken token)
        {
            Transports++;
            State = State with { Revision = State.Revision + 1, Status = command.Action == TransportAction.Play ? TransportStatus.Playing : TransportStatus.Paused };
            return Success(State);
        }
    }

    private static Task<Outcome<T>> Success<T>(T value) => Task.FromResult<Outcome<T>>(new Outcome<T>.Success(value));
}
