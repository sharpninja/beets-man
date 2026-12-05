using System.Collections.Immutable;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises the approved shortcut editor and conflict workflow with input-free UI automation.</summary>
/// <remarks>2026-11-26: Verify FR-SETTINGS-001#ac-shortcuts, TEST-SETTINGS-001 and TEST-SETTINGS-002 through STB17.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class ShortcutSettingsScreenTests
{
    private const string Play = "Shortcuts.Player.PlayPause";
    private const string Fade = "Shortcuts.Player.ToggleAutoFade";
    private const string Capture = "Shortcuts.Capture";
    private const string Summary = "Shortcuts.Conflict.Summary";
    private const string SystemKeys = "Shortcuts.SystemPlaybackKeys";
    private const string SystemStatus = "Shortcuts.SystemStatus";

    /// <summary>Preserves the winning binding on cancel and replacement, and reports actual platform denial.</summary>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("wrong winner", "existing Play or pause")]
    [InlineData("dropped original", "original Space binding")]
    [InlineData("false registration", "toggle must stay off")]
    [InlineData("production", null)]
    [Trait("Category", "Integration")]
    public async Task ConflictResolutionKeepsLocalBindingsAndActualSystemState(string fixture, string? rejected)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch<bool>(async () =>
        {
            var port = new ShortcutPort();
            var window = new Window { Width = 1120, Height = 690 };
            var initialShell = new ShellState(Guid.NewGuid(), 0, new(Workspace.Settings), PresentationMode.Normal, PresentationMode.Normal, Guid.NewGuid(), []);
            var routes = new RequestDispatcher.Builder()
                .RegisterQuery<GetShortcutBindings, ShortcutSnapshot>(port)
                .RegisterCommand<AssignShortcut, ShortcutSnapshot>(port)
                .RegisterCommand<ResetShortcuts, ShortcutSnapshot>(port)
                .RegisterCommand<SetGlobalPlaybackShortcuts, ShortcutSnapshot>(port);
            new ShellHandlers(initialShell, null).Register(routes);
            var services = new PresentationServices(routes.Build(), new AvaloniaUiScheduler());
            using var shell = new ShellViewModel(services, initialShell.WindowId, initialShell);
            using var settings = new SettingsViewModel(services, Guid.NewGuid());
            using var shortcuts = new ShortcutsViewModel(services, Guid.NewGuid());
            var playback = new PlaybackPresentation(initialShell.PlaybackSessionId);
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            window.Content = fixture == "production"
                ? new LibraryView(library, draft, shell: shell, settings: settings, shortcuts: shortcuts)
                : BuildMock(port, fixture);
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                async Task Click(string id)
                {
                    var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                    var node = Assert.Single(snapshot.Nodes, node => node.AutomationId == id && node.IsVisible && node.IsEnabled);
                    var response = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
                    Assert.True(response.Succeeded, response.Message);
                    await SettleAsync(static () => true);
                }

                async Task SettleAsync(Func<bool> committed)
                {
                    var limit = DateTime.UtcNow.AddSeconds(4);
                    do
                    {
                        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                        window.UpdateLayout();
                        if (committed())
                            return;
                        await Task.Delay(12, token);
                    } while (DateTime.UtcNow < limit);
                    Assert.True(committed(), "The shortcut control did not project the completed request.");
                }

                async Task Check()
                {
                    await Click("Settings.Shortcuts");
                    await SettleAsync(() => Find(Play) is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true });
                    if (fixture == "production")
                    {
                        Assert.Equal(Workspace.Shortcuts, shell.State?.Route.Workspace);
                        var card = Control<Border>("Shortcuts.SystemPlaybackKeysCard");
                        Assert.Contains(Control<ToggleSwitch>(SystemKeys), card.GetVisualDescendants());
                        Assert.Contains(Control<TextBlock>(SystemStatus), card.GetVisualDescendants());
                    }
                    Assert.Equal("Space", Gesture(Play));
                    Assert.False(Control<ToggleSwitch>(SystemKeys).IsChecked == true);
                    await OpenCapture();
                    await SendSpace(1);
                    Assert.True(Control<TextBlock>(Summary).Text!.Contains("Space", StringComparison.Ordinal) &&
                        Control<TextBlock>(Summary).Text!.Contains("Play or pause", StringComparison.Ordinal), "The conflict must identify the existing Play or pause binding.");
                    Assert.Equal(new AssignShortcut(ShortcutCatalog.ToggleAutoFade, ShortcutScopes.Player, "Space", 7), port.Assignments[0]);
                    Assert.Contains(new GetShortcutBindings(ShortcutScopes.Player, "Space"), port.Queries);
                    if (fixture == "production")
                    {
                        var overlay = Assert.Single(shell.State!.Overlays);
                        Assert.Equal(shortcuts.Scope.OwnerId, overlay.OwnerId);
                        Assert.IsType<OverlayIntent.ShortcutConflict>(overlay.Intent);
                    }
                    await Click("SCR33.C02");
                    await SettleAsync(() => Find(Summary) is not { IsEffectivelyVisible: true });
                    Assert.Single(port.Assignments);
                    if (fixture == "production")
                        Assert.Empty(shell.State!.Overlays);
                    Assert.Equal("Space", Gesture(Play));

                    await OpenCapture();
                    await SendSpace(2);
                    CaptureFrame("shortcuts-conflict.png");
                    await Click("SCR33.C01");
                    await SettleAsync(() => Find(Capture) is { IsEffectivelyVisible: true, IsFocused: true });
                    CaptureFrame("shortcuts-replacement-capture.png");
                    Press(Key.F, PhysicalKey.F, RawInputModifiers.Control | RawInputModifiers.Shift, "F");
                    if (fixture == "production")
                    {
                        await SettleAsync(() => shortcuts.CaptureDraft?.Binding.Gesture == "Ctrl+Shift+F");
                        Assert.Equal(2, port.Assignments.Count);
                        await Click("Shortcuts.Capture.Save");
                    }
                    await SettleAsync(() => port.Assignments.Count == 3 && Find(Capture) is not { IsEffectivelyVisible: true });
                    Assert.Equal(new AssignShortcut(ShortcutCatalog.ToggleAutoFade, ShortcutScopes.Player, "Ctrl+Shift+F", 7), port.Assignments[2]);
                    Assert.True(Gesture(Play) == "Space", "The original Space binding remains assigned.");
                    Assert.Equal("Ctrl+Shift+F", Gesture(Fade));
                    CaptureFrame("shortcuts-replacement-saved.png");

                    await Click(SystemKeys);
                    await SettleAsync(() => port.Registrations.Count == 1 && Find(SystemStatus) is { IsEffectivelyVisible: true });
                    var request = Assert.Single(port.Registrations);
                    Assert.True(request.Enabled);
                    Assert.Equal(11, request.ExpectedRevision);
                    Assert.Equal(ShortcutScopes.All, request.Scope);
                    Assert.Equal(ShortcutCatalog.DefaultSystemBindings.ToArray(), request.RequestedBindings.ToArray());
                    Assert.True(Control<ToggleSwitch>(SystemKeys).IsChecked != true, "The toggle must stay off when registration is denied.");
                    Assert.Contains("denied", Control<TextBlock>(SystemStatus).Text, StringComparison.OrdinalIgnoreCase);
                    Assert.Equal("Space", Gesture(Play));
                    Assert.Equal("Ctrl+Shift+F", Gesture(Fade));
                    CaptureFrame("shortcuts-system-denied.png");

                    await Click("SCR32.C02");
                    await SettleAsync(() => port.Resets.Count == 1 && Gesture(Fade) == "Unassigned");
                    Assert.Equal(new ResetShortcuts(ShortcutScopes.All, 8), Assert.Single(port.Resets));
                    Assert.Equal("Space", Gesture(Play));
                }

                async Task OpenCapture()
                {
                    await Click(Fade);
                    await Click("SCR32.C01");
                    await SettleAsync(() => Find(Capture) is { IsEffectivelyVisible: true, IsFocused: true });
                }

                async Task SendSpace(int count)
                {
                    Press(Key.Space, PhysicalKey.Space, RawInputModifiers.None, " ");
                    if (fixture == "production")
                    {
                        await SettleAsync(() => shortcuts.CaptureDraft?.Binding.Gesture == "Space");
                        Assert.Equal(count - 1, port.Assignments.Count);
                        await Click("Shortcuts.Capture.Save");
                    }
                    await SettleAsync(() => port.Assignments.Count == count && Find(Summary) is { IsEffectivelyVisible: true });
                }

                void Press(Key key, PhysicalKey physical, RawInputModifiers modifiers, string symbol)
                {
                    window.KeyPress(key, modifiers, physical, symbol);
                    window.KeyRelease(key, modifiers, physical, symbol);
                }

                void CaptureFrame(string name)
                {
                    if (fixture == "production")
                        RemoteControlIntegrationTests.CaptureEvidence(window, name);
                }

                string Gesture(string id) => Assert.Single(Control<Button>(id).GetVisualDescendants().OfType<TextBlock>(),
                    text => AutomationProperties.GetAutomationId(text) == id + ".Gesture").Text!;
                Control? Find(string id) => window.GetVisualDescendants().OfType<Control>()
                    .SingleOrDefault(control => AutomationProperties.GetAutomationId(control) == id);
                T Control<T>(string id) where T : Control => Assert.IsAssignableFrom<T>(Find(id));

                if (rejected is null)
                    await Check();
                else
                    Assert.Contains(rejected, (await Assert.ThrowsAnyAsync<XunitException>(Check)).Message, StringComparison.Ordinal);
            }, token);
            return true;
        }, token);
    }

    /// <summary>Implements an independent UI fixture with isolated defects for the same workflow assertions.</summary>
    private static Control BuildMock(ShortcutPort port, string fixture)
    {
        var open = Named(new Button { Content = "Shortcuts" }, "Settings.Shortcuts");
        var playerGesture = Named(new TextBlock { Text = "Space" }, Play + ".Gesture");
        var fadeGesture = Named(new TextBlock { Text = "Unassigned" }, Fade + ".Gesture");
        var play = Named(new Button { Content = playerGesture }, Play);
        var fade = Named(new Button { Content = fadeGesture }, Fade);
        var reassign = Named(new Button { Content = "Reassign", IsEnabled = false }, "SCR32.C01");
        var reset = Named(new Button { Content = "Reset" }, "SCR32.C02");
        var capture = Named(new TextBox { PlaceholderText = "Listening for a shortcut", IsVisible = false, IsReadOnly = true }, Capture);
        var winner = Named(new TextBlock(), Summary);
        var conflict = new StackPanel { IsVisible = false, Children = { winner } };
        var cancel = Named(new Button { Content = "Cancel" }, "SCR33.C02");
        var retry = Named(new Button { Content = "Choose another" }, "SCR33.C01");
        conflict.Children.Add(cancel);
        conflict.Children.Add(retry);
        var system = Named(new ToggleSwitch(), SystemKeys);
        var denial = Named(new TextBlock { IsVisible = false }, SystemStatus);
        var editor = new StackPanel { IsVisible = false, Children = { play, fade, reassign, reset, capture, conflict, system, denial } };
        open.Click += (_, _) => { port.Read(new(ShortcutScopes.All)); editor.IsVisible = true; };
        fade.Click += (_, _) => reassign.IsEnabled = true;
        reassign.Click += (_, _) => Listen();
        cancel.Click += (_, _) => conflict.IsVisible = false;
        retry.Click += (_, _) => Listen();
        reset.Click += (_, _) =>
        {
            port.Reset(new(ShortcutScopes.All, port.Revision));
            fadeGesture.Text = "Unassigned";
        };
        system.Click += (_, _) =>
        {
            port.Register(new(true, ShortcutCatalog.DefaultSystemBindings, 11));
            system.IsChecked = fixture == "false registration";
            denial.Text = "The operating system denied registration.";
            denial.IsVisible = true;
        };
        capture.AddHandler(InputElement.KeyDownEvent, (_, key) =>
        {
            var gesture = key.Key == Key.Space ? "Space" : "Ctrl+Shift+F";
            var result = port.Assign(new(ShortcutCatalog.ToggleAutoFade, ShortcutScopes.Player, gesture, port.Revision));
            capture.IsVisible = false;
            if (result is Outcome<ShortcutSnapshot>.Invalid)
            {
                port.Read(new(ShortcutScopes.Player, gesture));
                winner.Text = fixture == "wrong winner" ? "Space is assigned to Search library." : "Space is assigned to Play or pause.";
                conflict.IsVisible = true;
            }
            else
            {
                fadeGesture.Text = gesture;
                if (fixture == "dropped original")
                    playerGesture.Text = "Unassigned";
            }
            key.Handled = true;
        }, RoutingStrategies.Tunnel);
        return new StackPanel { Children = { open, editor } };

        void Listen()
        {
            port.Read(new(ShortcutScopes.All));
            conflict.IsVisible = false;
            capture.IsVisible = true;
            capture.Focus();
        }
    }

    private static T Named<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }

    /// <summary>Records scoped reads and writes using revision-bound shortcut fixtures.</summary>
    private sealed class ShortcutPort : IQueryHandler<GetShortcutBindings, ShortcutSnapshot>, ICommandHandler<AssignShortcut, ShortcutSnapshot>,
        ICommandHandler<ResetShortcuts, ShortcutSnapshot>, ICommandHandler<SetGlobalPlaybackShortcuts, ShortcutSnapshot>
    {
        private static readonly ShortcutBinding DefaultPlay = new(ShortcutCatalog.PlayPause, ShortcutScopes.Player, "Space");
        private static readonly ShortcutBinding DefaultSearch = new(ShortcutCatalog.SearchLibrary, ShortcutScopes.Library, "Ctrl+F");
        private static readonly ShortcutBinding DefaultClose = new(ShortcutCatalog.CloseDialog, ShortcutScopes.Dialog, "Esc");
        private ImmutableArray<ShortcutBinding> bindings = [DefaultPlay, DefaultSearch, DefaultClose];
        internal long Revision { get; private set; } = 7;
        internal List<GetShortcutBindings> Queries { get; } = [];
        internal List<AssignShortcut> Assignments { get; } = [];
        internal List<ResetShortcuts> Resets { get; } = [];
        internal List<SetGlobalPlaybackShortcuts> Registrations { get; } = [];

        public Task<Outcome<ShortcutSnapshot>> HandleAsync(GetShortcutBindings query, RequestContext context, CancellationToken token) =>
            Task.FromResult(Read(query));

        public Task<Outcome<ShortcutSnapshot>> HandleAsync(AssignShortcut command, CommandContext context, CancellationToken token) =>
            Task.FromResult(Assign(command));

        public Task<Outcome<ShortcutSnapshot>> HandleAsync(ResetShortcuts command, CommandContext context, CancellationToken token) =>
            Task.FromResult(Reset(command));

        public Task<Outcome<ShortcutSnapshot>> HandleAsync(SetGlobalPlaybackShortcuts command, CommandContext context, CancellationToken token) =>
            Task.FromResult(Register(command));

        internal Outcome<ShortcutSnapshot> Read(GetShortcutBindings request)
        {
            Queries.Add(request);
            return Snapshot(request.Scope, request.Gesture == "Space" ? DefaultPlay : null);
        }

        internal Outcome<ShortcutSnapshot> Assign(AssignShortcut command)
        {
            Assignments.Add(command);
            if (command.Gesture == "Space")
                return new Outcome<ShortcutSnapshot>.Invalid([new("shortcut-gesture-in-use", ShortcutCatalog.PlayPause)]);
            Revision++;
            bindings = [.. bindings, new(command.ActionId, command.Scope, command.Gesture)];
            return Snapshot(command.Scope);
        }

        internal Outcome<ShortcutSnapshot> Reset(ResetShortcuts command)
        {
            Resets.Add(command);
            Revision++;
            bindings = [DefaultPlay, DefaultSearch, DefaultClose];
            return Snapshot(command.Scope);
        }

        internal Outcome<ShortcutSnapshot> Register(SetGlobalPlaybackShortcuts command)
        {
            Registrations.Add(command);
            return new Outcome<ShortcutSnapshot>.DependencyFailure("system-playback-shortcut-denied", false);
        }

        private Outcome<ShortcutSnapshot> Snapshot(string scope, ShortcutBinding? winner = null) => new Outcome<ShortcutSnapshot>.Success(
            new(scope, Revision, [.. bindings.Where(binding => scope == ShortcutScopes.All || binding.Scope == scope)], false, winner, 11, []));
    }
}
