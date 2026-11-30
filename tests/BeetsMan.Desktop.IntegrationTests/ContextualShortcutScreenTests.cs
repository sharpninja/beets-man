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
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises active local gestures through the window's focus, existing commands and playback owner.</summary>
/// <remarks>2026-11-26: Verify FR-SETTINGS-001#ac-shortcuts and TEST-SETTINGS-001 beyond the saved STB17 mapping.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class ContextualShortcutScreenTests
{
    /// <summary>Uses the saved replacement gesture, preserves text input, and gives the active dialog priority.</summary>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("production", null)]
    [InlineData("typing plays", "typing Space")]
    [InlineData("old mapping", "saved replacement")]
    [InlineData("skips dialog", "dialog precedence")]
    [Trait("Category", "Integration")]
    public async Task RoutesEffectiveBindingsByFocusAndWorkspace(string fixture, string? rejected)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch<bool>(async () =>
        {
            var windowId = Guid.NewGuid();
            var playerId = Guid.NewGuid();
            var shellState = new ShellState(windowId, 0, new(Workspace.Library), PresentationMode.Normal, PresentationMode.Normal, playerId, []);
            var port = new DispatchPort(playerId);
            var routes = new RequestDispatcher.Builder().RegisterQuery<ResolveContextualShortcut, ShortcutResolution>(port)
                .RegisterCommand<Transport, PlaybackState>(port).RegisterCommand<SetMix, PlaybackState>(port);
            new ShellHandlers(shellState, null).Register(routes);
            var services = new PresentationServices(routes.Build(), new AvaloniaUiScheduler());
            using var shell = new ShellViewModel(services, windowId, shellState);
            var playback = new PlaybackPresentation(playerId);
            using var player = new PlaybackViewModel(services, playback);
            using var shortcuts = new ShortcutsViewModel(services, windowId);
            using var library = new LibraryViewModel(services, windowId, playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            await player.ReceiveAsync(port.State);
            var search = new TextBox { PlaceholderText = "Search library" };
            AutomationProperties.SetAutomationId(search, "Library.SearchText");
            var production = fixture == "production";
            var root = production
                ? (Control)new LibraryView(library, draft, shell: shell, player: player, shortcuts: shortcuts) { Focusable = true }
                : new StackPanel { Children = { search }, Focusable = true };
            if (!production)
                BindMock(root, search, shell, player, services, fixture);
            var window = new Window { Content = root, Width = 850, Height = 620 };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                async Task Check()
                {
                    var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                    Assert.Contains(tree.Nodes, node => node.AutomationId == "Library.SearchText" && node.IsVisible);
                    if (production)
                        search = Assert.Single(root.GetVisualDescendants().OfType<TextBox>(),
                            input => AutomationProperties.GetAutomationId(input) == "Library.SearchText");
                    root.Focus();
                    Press(Key.Space, PhysicalKey.Space, RawInputModifiers.None, " ");
                    Assert.True(await UntilAsync(() => port.TransportCalls.Count == 1), "Space must use the current Play or pause binding.");
                    Assert.Equal(new Transport(playerId, TransportAction.Play), Assert.Single(port.TransportCalls));
                    Assert.Equal(new[] { ShortcutScopes.Library, ShortcutScopes.Player }, port.Resolutions[0].ActiveScopes);

                    search.Focus();
                    Press(Key.Space, PhysicalKey.Space, RawInputModifiers.None, " ");
                    await FlushAsync();
                    Assert.True(port.TransportCalls.Count == 1, "While typing Space, the playback command must not run.");

                    root.Focus();
                    Press(Key.F, PhysicalKey.F, RawInputModifiers.Control | RawInputModifiers.Shift, "F");
                    Assert.True(await UntilAsync(() => port.Mixes.Count == 1), "The saved replacement must invoke Toggle auto-fade.");
                    Assert.Equal(new SetMix(playerId, new MixEdit.AutoFadeEnabled(true)), Assert.Single(port.Mixes));
                    Assert.Contains(port.Resolutions, item => item.Gesture == "Ctrl+Shift+F");

                    Press(Key.F, PhysicalKey.F, RawInputModifiers.Control, "F");
                    Assert.True(await UntilAsync(() => search.IsFocused), "The current Library shortcut must focus search.");

                    await shell.OpenOverlayAsync(windowId, new OverlayIntent.RegisterInstance(Guid.NewGuid()), token);
                    root.Focus();
                    Press(Key.Escape, PhysicalKey.Escape, RawInputModifiers.None, string.Empty);
                    Assert.True(await UntilAsync(() => shell.State!.Overlays.IsEmpty), "The dialog precedence must close the owning overlay.");
                    Assert.Contains(port.Resolutions, item => item.Gesture == "Esc" && item.ActiveScopes[0] == ShortcutScopes.Dialog);
                    Assert.Equal(2, port.TransportCalls.Count + port.Mixes.Count);
                }

                void Press(Key key, PhysicalKey physical, RawInputModifiers modifiers, string symbol)
                {
                    window.KeyPress(key, modifiers, physical, symbol);
                    window.KeyRelease(key, modifiers, physical, symbol);
                }

                async Task<bool> UntilAsync(Func<bool> condition)
                {
                    var limit = DateTime.UtcNow.AddSeconds(2);
                    do
                    {
                        await FlushAsync();
                        if (condition())
                            return true;
                        await Task.Delay(12, token);
                    } while (DateTime.UtcNow < limit);
                    return condition();
                }

                if (rejected is null)
                    await Check();
                else
                    Assert.Contains(rejected, (await Assert.ThrowsAnyAsync<XunitException>(Check)).Message, StringComparison.Ordinal);
            }, token);
            return true;
        }, token);
    }

    private static async Task FlushAsync() => await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);

    /// <summary>Drives independent contextual fixtures and deliberately wrong dispatch paths.</summary>
    private static void BindMock(Control root, TextBox search, ShellViewModel shell, PlaybackViewModel player, PresentationServices services, string fixture)
    {
        root.AddHandler(InputElement.KeyDownEvent, async (_, args) =>
        {
            if (args.Key == Key.Space && search.IsFocused && fixture != "typing plays")
                return;
            var gesture = args.Key switch
            {
                Key.Space => "Space",
                Key.Escape => "Esc",
                Key.F when args.KeyModifiers.HasFlag(KeyModifiers.Shift) => fixture == "old mapping" ? "Ctrl+F" : "Ctrl+Shift+F",
                Key.F => "Ctrl+F",
                _ => string.Empty
            };
            var current = shell.State!;
            var outcome = await services.Dispatcher.QueryAsync(new ResolveContextualShortcut(
                !current.Overlays.IsEmpty && fixture != "skips dialog"
                    ? [ShortcutScopes.Dialog, ShortcutScopes.Library, ShortcutScopes.Player] : [ShortcutScopes.Library, ShortcutScopes.Player],
                gesture), new(Guid.NewGuid(), null), CancellationToken.None);
            if (outcome is not Outcome<ShortcutResolution>.Success { Value.Binding.ActionId: var action })
                return;
            switch (action)
            {
                case ShortcutCatalog.PlayPause: await player.PlayPauseCommand.ExecuteAsync(null); break;
                case ShortcutCatalog.ToggleAutoFade: await player.ToggleAutoFadeCommand.ExecuteAsync(true); break;
                case ShortcutCatalog.SearchLibrary: search.Focus(); break;
                case ShortcutCatalog.CloseDialog: await shell.CancelDialogCommand.ExecuteAsync(current.Overlays[^1].OverlayId); break;
            }
        }, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    /// <summary>Supplies accepted settings and records the typed requests reaching the live player model.</summary>
    private sealed class DispatchPort(Guid playerId) : IQueryHandler<ResolveContextualShortcut, ShortcutResolution>,
        ICommandHandler<Transport, PlaybackState>, ICommandHandler<SetMix, PlaybackState>
    {
        internal PlaybackState State { get; private set; } = new(playerId, 0, new(0, [], false),
            PlaybackCapabilities.Transport | PlaybackCapabilities.Mixer, TransportStatus.Stopped,
            Output: new(1, 0, false, false, PlaybackMixSettings.Default.EqualizerBands, false));
        internal List<ResolveContextualShortcut> Resolutions { get; } = [];
        internal List<Transport> TransportCalls { get; } = [];
        internal List<SetMix> Mixes { get; } = [];

        public Task<Outcome<ShortcutResolution>> HandleAsync(ResolveContextualShortcut query, RequestContext context, CancellationToken token)
        {
            Resolutions.Add(query);
            var binding = query.Gesture switch
            {
                "Space" => new ShortcutBinding(ShortcutCatalog.PlayPause, ShortcutScopes.Player, "Space"),
                "Ctrl+Shift+F" => new(ShortcutCatalog.ToggleAutoFade, ShortcutScopes.Player, query.Gesture),
                "Esc" when query.ActiveScopes.Contains(ShortcutScopes.Dialog) => new(ShortcutCatalog.CloseDialog, ShortcutScopes.Dialog, "Esc"),
                "Esc" or "Ctrl+F" => new(ShortcutCatalog.SearchLibrary, ShortcutScopes.Library, query.Gesture),
                _ => null
            };
            return Task.FromResult<Outcome<ShortcutResolution>>(new Outcome<ShortcutResolution>.Success(new(8, binding)));
        }

        public Task<Outcome<PlaybackState>> HandleAsync(Transport command, CommandContext context, CancellationToken token)
        {
            TransportCalls.Add(command);
            State = State with { Revision = State.Revision + 1, Status = TransportStatus.Playing };
            return Task.FromResult<Outcome<PlaybackState>>(new Outcome<PlaybackState>.Success(State));
        }

        public Task<Outcome<PlaybackState>> HandleAsync(SetMix command, CommandContext context, CancellationToken token)
        {
            Mixes.Add(command);
            State = State with { Revision = State.Revision + 1, Output = State.Output! with { AutoFadeEnabled = true } };
            return Task.FromResult<Outcome<PlaybackState>>(new Outcome<PlaybackState>.Success(State));
        }
    }
}
