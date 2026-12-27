using System.Collections.Immutable;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises the Library Settings entry and the revision-bound host setup in STB08.</summary>
/// <remarks>2026-11-26: Verify SCR29 and SCR35 for FR-BEETS-001#ac-open and the local paths from FR-CONFIG-001#ac-defaults.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class LibrarySetupScreenTests
{
    private static readonly Guid LibraryId = Guid.Parse("a8350000-0000-0000-0000-000000000001");
    private static readonly Guid Origin = Guid.Parse("a8350000-0000-0000-0000-000000000002");
    private static readonly BootstrapSettings Storage = new("/desktop/appsettings.json", "/desktop/cache.db", "/desktop/Music",
        ImmutableDictionary<string, string>.Empty);
    private static readonly HostLibrarySettings Profile = new("/host/catalog.db", "/host/music", "$artist/$title",
        ImmutableDictionary<string, string>.Empty.Add("behavior", "review-suggested-matches"), ["chroma"], "/host/beets.yaml");

    /// <summary>Discriminates local paths, allowed operator actions, and exact host writes.</summary>
    /// <remarks>2026-12-26: FR-BEETS-001#ac-open gives each mounted setup and import-default click a fresh deadline so navigation can be observed after the preceding configuration write has been acknowledged.</remarks>
    [Theory]
    [InlineData("existing", "correct", null)]
    [InlineData("initialize", "correct", null)]
    [InlineData("observer", "correct", null)]
    [InlineData("standalone", "correct", null)]
    [InlineData("existing", "wrong paths", "local storage must display")]
    [InlineData("existing", "mutates on open", "Opening the existing library must be read-only")]
    [InlineData("observer", "grants edit", "Observers must not be allowed")]
    [InlineData("initialize", "wrong revision", "Initialize must submit the reviewed")]
    [InlineData("retry initialize", "correct", null)]
    [InlineData("retry initialize", "new operation", "retry must reuse the initialization operation ID")]
    [InlineData("existing", "production", null)]
    [InlineData("initialize", "production", null)]
    [InlineData("retry initialize", "production", null)]
    [InlineData("observer", "production", null)]
    [InlineData("standalone", "production", null)]
    [Trait("Category", "Integration")]
    public async Task LibrarySettingsUsesAcknowledgedStorageAndHostProfile(string scenario, string binding, string? rejected)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch<bool>(async () =>
        {
            var hasHost = scenario != "standalone";
            var initializing = scenario is "initialize" or "retry initialize";
            var retrying = scenario == "retry initialize";
            var port = new SetupPort(!initializing, scenario != "observer", retrying);
            var windowId = Guid.NewGuid();
            var state = new ShellState(windowId, 0, new(Workspace.Settings), PresentationMode.Normal, PresentationMode.Normal, Guid.NewGuid(), []);
            var routes = new HostLibrarySetupHandlers(LibraryId, Origin, hasHost ? port : null).Register(new());
            new ShellHandlers(state, null).Register(routes);
            var services = new PresentationServices(routes.Build(), new AvaloniaUiScheduler(), Origin);
            using var shell = new ShellViewModel(services, windowId, state);
            using var host = new HostLibraryViewModel(services, Guid.NewGuid(), LibraryId);
            using var settings = new SettingsViewModel(services, Guid.NewGuid(), host);
            var playback = new PlaybackPresentation(state.PlaybackSessionId);
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            using var player = new PlaybackViewModel(services, playback);
            var view = binding == "production"
                ? new LibraryView(library, draft, shell: shell, player: player, settings: settings, storage: Storage, hasHost: hasHost)
                : BindMock(binding, settings, host, shell, services, hasHost);
            var window = new Window { Content = view, Width = 1080, Height = 680 };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, _) =>
            {
                // 2026-12-24: FR-BEETS-001#ac-open keep library setup and import-default navigation observable after acknowledged persistence.
                async Task Click(string id)
                {
                    var deadline = DateTime.UtcNow.AddSeconds(15);
                    window.UpdateLayout();
                    var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                    var node = Assert.Single(tree.Nodes, item => item.AutomationId == id && item.IsVisible && item.IsEnabled);
                    var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
                    Assert.True(result.Succeeded, result.Message);
                    await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                }
                T Control<T>(string id) where T : Control
                {
                    window.UpdateLayout();
                    return Assert.Single(view.GetVisualDescendants().OfType<T>(), item => AutomationProperties.GetAutomationId(item) == id);
                }
                bool Available(string id) => view.GetVisualDescendants().OfType<Button>()
                    .Any(item => AutomationProperties.GetAutomationId(item) == id && item.IsEffectivelyEnabled && item.IsEffectivelyVisible);

                async Task SettleAsync(Func<bool> ready)
                {
                    for (var retry = 0; retry < 100 && !ready(); retry++)
                    {
                        await Task.Delay(15, token);
                        window.UpdateLayout();
                    }
                    Assert.True(ready(), "The requested screen state did not settle.");
                }

                async Task Check()
                {
                    await Click("Settings.Library");
                    Assert.True(Control<TextBox>("Settings.Library.MusicRoot").Text == Storage.MusicRoot &&
                        Control<TextBox>("Settings.Library.Catalog").Text == Storage.DatabasePath,
                        "The local storage must display the active desktop paths.");
                    if (binding == "production")
                    {
                        var storageCard = Control<Border>("Settings.Library.MusicRootCard");
                        var musicRoot = Control<TextBox>("Settings.Library.MusicRoot");
                        Assert.Contains(musicRoot, storageCard.GetVisualDescendants());
                        Assert.Equal(1, Grid.GetColumn(musicRoot));
                        Assert.True(musicRoot.IsReadOnly);
                        window.Width = 700;
                        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                        window.UpdateLayout();
                        Assert.Equal(1, Grid.GetRow(musicRoot));
                        Assert.Equal(0, Grid.GetColumn(musicRoot));
                        if (scenario == "standalone")
                            RemoteControlIntegrationTests.CaptureEvidence(window, "library-settings-standalone-narrow.png");
                        window.Width = 1080;
                        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                        window.UpdateLayout();
                    }
                    if (!hasHost)
                    {
                        Assert.False(Available("SCR29.C01"));
                        Assert.False(Available("SCR29.C02"));
                        Assert.Equal(0, port.Reads);
                        return;
                    }
                    await SettleAsync(() => !string.IsNullOrEmpty(Control<TextBlock>("Settings.Library.ImportBehavior").Text));
                    Assert.Equal("Review suggested matches", Control<TextBlock>("Settings.Library.ImportBehavior").Text);
                    if (scenario == "observer")
                        Assert.True(!Available("SCR29.C02"), "Observers must not be allowed to edit the import defaults.");
                    if (binding == "production" && scenario == "existing")
                        RemoteControlIntegrationTests.CaptureEvidence(window, "library-settings.png");
                    await Click("SCR29.C01");
                    await SettleAsync(() => Available(initializing ? "SCR35.C02" : "SCR35.C01"));
                    Assert.Equal(Profile.ConfigurationPath, Control<TextBox>("HostLibrary.Setup.ConfigurationPath").Text);
                    Assert.Equal(Profile.SourceMusicRoot, Control<TextBox>("HostLibrary.Setup.MusicRoot").Text);
                    if (binding == "production")
                    {
                        Assert.Equal(host.Scope.OwnerId, Assert.Single(shell.State!.Overlays).OwnerId);
                        Assert.True(Control<Slider>("Player.Seek").IsEffectivelyVisible);
                        if (scenario is "existing" or "initialize")
                            RemoteControlIntegrationTests.CaptureEvidence(window, "host-library-setup-" + scenario + ".png");
                    }
                    Assert.Empty(port.Writes);
                    if (initializing)
                    {
                        Assert.False(Available("SCR35.C01"));
                        await Click("SCR35.C02");
                        if (retrying)
                        {
                            await SettleAsync(() => host.Failure?.CanRetry == true && Available("SCR35.C02"));
                            Assert.NotEqual(Workspace.Library, shell.State?.Route.Workspace);
                            Assert.Equal(new HostWrite(Profile, 17, true), Assert.Single(port.Writes));
                            await Click("SCR35.C02");
                        }
                        await SettleAsync(() => shell.State?.Route.Workspace == Workspace.Library);
                        Assert.True(port.Writes.SequenceEqual(Enumerable.Repeat(new HostWrite(Profile, 17, true), retrying ? 2 : 1)),
                            "Initialize must submit the reviewed profile and revision.");
                        if (retrying)
                            Assert.True(port.InitializeOperations.Count == 2 && port.InitializeOperations.Distinct().Count() == 1,
                                "An uncertain retry must reuse the initialization operation ID.");
                        Assert.True(host.Library?.IsInitialized);
                    }
                    else
                    {
                        Assert.False(Available("SCR35.C02"));
                        await Click("SCR35.C01");
                        await SettleAsync(() => shell.State?.Route.Workspace == Workspace.Library);
                        Assert.True(port.Writes.Count == 0, "Opening the existing library must be read-only.");
                    }
                    Assert.Equal(Workspace.Library, shell.State!.Route.Workspace);
                    Assert.Empty(shell.State.Overlays);
                    if (scenario == "existing")
                    {
                        await shell.NavigateCommand.ExecuteAsync(new(Workspace.Settings));
                        await Click("Settings.Library");
                        await SettleAsync(() => Available("SCR29.C02"));
                        await Click("SCR29.C02");
                        var choice = Control<ComboBox>("Settings.Library.BehaviorChoice");
                        await SettleAsync(() => choice.IsEffectivelyVisible);
                        Assert.Equal(1, choice.SelectedIndex);
                        if (binding == "production")
                        {
                            RemoteControlIntegrationTests.CaptureEvidence(window, "library-import-defaults-editor.png");
                            choice.SelectedIndex = 0;
                            await Click("Settings.Library.CancelImportDefaults");
                            Assert.False(choice.IsEffectivelyVisible);
                            Assert.Empty(port.Writes);
                            Assert.Equal("Review suggested matches", Control<TextBlock>("Settings.Library.ImportBehavior").Text);
                            await Click("SCR29.C02");
                            await SettleAsync(() => choice.IsEffectivelyVisible);
                            Assert.Equal(1, choice.SelectedIndex);
                        }
                        choice.SelectedIndex = 0;
                        Assert.Equal("Review suggested matches", Control<TextBlock>("Settings.Library.ImportBehavior").Text);
                        if (binding == "production")
                            RemoteControlIntegrationTests.CaptureEvidence(window, "library-import-defaults-draft.png");
                        await Click("Settings.Library.SaveImportDefaults");
                        await SettleAsync(() => Control<TextBlock>("Settings.Library.ImportBehavior").Text == "Keep existing tags");
                        var saved = Assert.Single(port.Writes);
                        Assert.False(saved.Initialize);
                        Assert.Equal(17, saved.Revision);
                        Assert.Equal("keep-tags", saved.Settings.ImportDefaults["behavior"]);
                        Assert.Equal(Profile with { ImportDefaults = saved.Settings.ImportDefaults }, saved.Settings);
                        Assert.Equal("Keep existing tags", Control<TextBlock>("Settings.Library.ImportBehavior").Text);
                        if (binding == "production")
                            RemoteControlIntegrationTests.CaptureEvidence(window, "library-import-defaults-saved.png");
                    }
                }

                if (rejected is null)
                    await Check();
                else
                    Assert.Contains(rejected, (await Assert.ThrowsAnyAsync<XunitException>(Check)).Message, StringComparison.Ordinal);
            }, token);
            return true;
        }, token);
    }

    /// <summary>Provides an independently scripted workflow with optional single-boundary faults.</summary>
    private static Control BindMock(string binding, SettingsViewModel settings, HostLibraryViewModel host, ShellViewModel shell,
        PresentationServices services, bool hasHost)
    {
        var root = new StackPanel { Spacing = 4 };
        var local = new StackPanel { IsVisible = false };
        var setup = new StackPanel { IsVisible = false };
        var edit = new StackPanel { IsVisible = false };
        var category = Button("Settings.Library");
        root.Children.Add(category);
        root.Children.Add(local);
        root.Children.Add(setup);
        root.Children.Add(edit);
        local.Children.Add(Identify(new TextBox { Text = binding == "wrong paths" ? Profile.SourceMusicRoot : Storage.MusicRoot }, "Settings.Library.MusicRoot"));
        local.Children.Add(Identify(new TextBox { Text = Storage.DatabasePath }, "Settings.Library.Catalog"));
        var behavior = Identify(new TextBlock(), "Settings.Library.ImportBehavior");
        local.Children.Add(behavior);
        var view = Button("SCR29.C01");
        var editDefaults = Action("SCR29.C02", async () =>
        {
            await settings.EditImportDefaultsCommand.ExecuteAsync(null);
            edit.IsVisible = true;
        });
        local.Children.Add(view);
        local.Children.Add(editDefaults);
        setup.Children.Add(Identify(new TextBox { Text = Profile.ConfigurationPath }, "HostLibrary.Setup.ConfigurationPath"));
        setup.Children.Add(Identify(new TextBox { Text = Profile.SourceMusicRoot }, "HostLibrary.Setup.MusicRoot"));
        var existing = Action("SCR35.C01", async () =>
        {
            if (binding == "mutates on open")
                await host.ApplyConfigurationCommand.ExecuteAsync(Profile);
            else
                await host.OpenLibraryCommand.ExecuteAsync(null);
            await ReturnToLibrary();
        });
        var initialize = Action("SCR35.C02", async () =>
        {
            if (binding == "wrong revision" && host.Library is { } stale)
                host.Library = stale with { Revision = 12 };
            if (host.Failure?.Retry is { } retry)
            {
                if (binding == "new operation" && host.Library is { } current)
                {
                    var result = await services.Dispatcher.SendAsync(new InitializeHostLibrary(LibraryId, Profile, current.Revision),
                        new(services.NewRequest(), Guid.NewGuid()), CancellationToken.None);
                    if (result is Outcome<HostLibraryState>.Success saved)
                        host.Library = saved.Value;
                }
                else
                    await retry(CancellationToken.None);
            }
            else
                await host.InitializeLibraryCommand.ExecuteAsync(Profile);
            if (host.Library?.IsInitialized == true)
                await ReturnToLibrary();
        });
        setup.Children.Add(existing);
        setup.Children.Add(initialize);
        var choice = Identify(new ComboBox { ItemsSource = new[] { "Keep existing tags", "Review suggested matches" }, SelectedIndex = 1 },
            "Settings.Library.BehaviorChoice");
        edit.Children.Add(choice);
        var save = Button("Settings.Library.SaveImportDefaults");
        edit.Children.Add(save);
        save.Click += async (_, _) =>
        {
            var picked = choice.SelectedIndex == 0 ? "keep-tags" : "review-suggested-matches";
            await host.ApplyConfigurationCommand.ExecuteAsync(Profile with { ImportDefaults = Profile.ImportDefaults.SetItem("behavior", picked) });
            edit.IsVisible = false;
            Project();
        };
        category.Click += async (_, _) =>
        {
            local.IsVisible = true;
            if (hasHost)
                await settings.EditImportDefaultsCommand.ExecuteAsync(null);
            Project();
        };
        view.Click += async (_, _) =>
        {
            await host.OpenLibraryCommand.ExecuteAsync(null);
            setup.IsVisible = true;
            Project();
        };

        void Project()
        {
            view.IsEnabled = hasHost;
            existing.IsEnabled = host.Library?.IsInitialized == true;
            initialize.IsEnabled = host.Library is { IsInitialized: false, CanEdit: true };
            behavior.Text = host.Configuration?.Settings.ImportDefaults["behavior"] == "keep-tags" ? "Keep existing tags" : "Review suggested matches";
            editDefaults.IsEnabled = hasHost && (binding == "grants edit" || host.Configuration?.CanEdit == true);
        }
        async Task ReturnToLibrary()
        {
            setup.IsVisible = false;
            local.IsVisible = false;
            await shell.NavigateCommand.ExecuteAsync(new(Workspace.Library));
        }
        static Button Action(string id, Func<Task> run)
        {
            var button = Button(id);
            button.Click += async (_, _) => await run();
            return button;
        }
        static Button Button(string id) => Identify(new Button { Content = id }, id);
        return root;
    }

    private static T Identify<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }

    /// <summary>Records the exact profile and host revision at the authorized adapter boundary.</summary>
    private sealed record HostWrite(HostLibrarySettings Settings, long Revision, bool Initialize);

    private sealed class SetupPort(bool initialized, bool canEdit, bool failFirstInitialize) : IHostLibrarySetup
    {
        private HostLibrarySettings profile = Profile;
        private long revision = 17;
        internal List<HostWrite> Writes { get; } = [];
        internal List<Guid> InitializeOperations { get; } = [];
        internal int Reads { get; private set; }

        public Task<Outcome<HostLibraryState>> ReadAsync(CancellationToken token)
        {
            Reads++;
            return Success(State());
        }

        public Task<Outcome<HostLibraryConfiguration>> ReadConfigurationAsync(CancellationToken token)
        {
            Reads++;
            return Success(Configuration());
        }

        public Task<Outcome<HostLibraryState>> InitializeAsync(HostLibrarySettings settings, long expectedRevision, Guid operation, CancellationToken token)
        {
            Writes.Add(new(settings, expectedRevision, true));
            InitializeOperations.Add(operation);
            if (failFirstInitialize && InitializeOperations.Count == 1)
                return Task.FromResult<Outcome<HostLibraryState>>(new Outcome<HostLibraryState>.DependencyFailure("setup-reply-lost", true));
            initialized = true;
            revision++;
            return Success(State());
        }

        public Task<Outcome<HostLibraryConfiguration>> SaveConfigurationAsync(HostLibrarySettings settings, long expectedRevision, Guid operation, CancellationToken token)
        {
            Writes.Add(new(settings, expectedRevision, false));
            profile = settings;
            revision++;
            return Success(Configuration());
        }

        private HostLibraryState State() => new(LibraryId, revision, initialized, true, canEdit);
        private HostLibraryConfiguration Configuration() => new(LibraryId, revision, profile, canEdit);
        private static Task<Outcome<T>> Success<T>(T value) => Task.FromResult<Outcome<T>>(new Outcome<T>.Success(value));
    }
}
