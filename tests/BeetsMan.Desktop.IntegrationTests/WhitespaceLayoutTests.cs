using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Tests;
using BeetsMan.Desktop.Views;
using Grpc.Core;
using LiteDB;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Observes global spacing through the normal desktop window and its Settings controls.</summary>
/// <remarks>2026-11-27: Bind the mock-gated layout observations for TEST-SETTINGS-002#ac-ui-whitespace-desktop and FR-SETTINGS-001#ac-ui-whitespace.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
[Trait("Category", "Integration")]
public sealed class WhitespaceLayoutTests
{
    /// <summary>Exercises a real Settings command and shows feedback when its first save is rejected.</summary>
    /// <remarks>2026-11-27: Bind the shared failure and retry assertions for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    [Fact]
    public async Task DependencyFailureLeavesVisibleAndRetryableDraft()
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var folder = Directory.CreateTempSubdirectory("beets-whitespace-ui-failure-");
            try
            {
                using var store = LiteDbDesktopPlaylistStore.Open(Path.Combine(folder.FullName, "fixture.db"), allowCreate: true);
                var actual = new PlaybackPreferenceHandlers(Guid.Empty, store).Register(new()).Build();
                var services = new PresentationServices(new WhitespacePreferenceTests.FailFirstWhitespaceSave(actual), new AvaloniaUiScheduler());
                using var model = new SettingsViewModel(services, Guid.NewGuid());
                using var shell = new ShellViewModel(services, Guid.NewGuid());
                var window = new Window { Width = 900, Height = 620, Content = new SettingsView(model, shell) };
                model.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(SettingsViewModel.EffectiveWhitespace))
                        DesktopSpacing.Apply((model.EffectiveWhitespace?.Value as PreferenceValue.Text)?.Value);
                };
                await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
                {
                    await ClickAsync("Settings.Appearance");
                    await model.OpenCategoryCommand.ExecutionTask!.WaitAsync(token);
                    var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                    var pickerNode = Assert.Single(tree.Nodes, node => node.AutomationId == "Settings.Appearance.Whitespace" && node.IsVisible && node.IsEnabled);
                    var edit = await client.SetPropertyAsync(new SetPropertyRequest
                    {
                        NodeId = pickerNode.Id, PropertyName = "SelectedIndex", Value = "0"
                    }, headers, deadline, token);
                    Assert.True(edit.Succeeded, edit.Message);
                    var before = Observe();
                    await ApplyAsync();
                    var rejected = Observe();
                    RemoteControlIntegrationTests.CaptureEvidence(window, "settings-whitespace-save-failure.png");
                    await ApplyAsync();
                    var retried = Observe();
                    WhitespaceAssertions.VerifySaveFeedback(before, rejected, retried);

                    WhitespaceAssertions.SaveFeedback Observe()
                    {
                        window.UpdateLayout();
                        var picker = Find<ComboBox>(window, "Settings.Appearance.Whitespace");
                        var error = Find<TextBlock>(window, "Settings.Status");
                        var button = Find<Button>(window, "Settings.Appearance.ApplyWhitespace");
                        Assert.True(button.IsEffectivelyVisible);
                        return new(picker.SelectedItem?.ToString() ?? "", error.IsEffectivelyVisible ? error.Text : null,
                            button.IsEffectivelyEnabled, Assert.IsType<WrapPanel>(picker.Parent).ItemSpacing);
                    }

                    async Task ApplyAsync()
                    {
                        await ClickAsync("Settings.Appearance.ApplyWhitespace");
                        await model.ApplyWhitespaceCommand.ExecutionTask!.WaitAsync(token);
                        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                    }

                    async Task ClickAsync(string id)
                    {
                        var current = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                        var target = Assert.Single(current.Nodes, node => node.AutomationId == id && node.IsVisible && node.IsEnabled);
                        var click = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = target.Id }, headers, deadline, token);
                        Assert.True(click.Succeeded, click.Message);
                    }
                }, token, ["SelectedIndex"]);
            }
            finally
            {
                DesktopSpacing.Apply(AppearancePreferences.Normal);
                folder.Delete(recursive: true);
            }
            return true;
        }, token);
    }

    /// <summary>Changes settings without keyboard or mouse, measures attached surfaces and reopens the real catalog.</summary>
    [Fact]
    public async Task WhitespaceLayout_MatchesContract()
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var folder = Directory.CreateTempSubdirectory("beets-whitespace-layout-");
            var defaults = JsonBootstrapFile.ResolveDefaults(folder.FullName, Path.Combine(folder.FullName, "Music"));
            var library = Guid.NewGuid();
            var origin = Guid.NewGuid();
            var request = new RequestContext(Guid.NewGuid(), origin);
            try
            {
                string[] choices = [];
                string draft = "", whileDrafting = "", afterFailure = "", afterRetry = "", restarted = "", reset = "";
                WhitespaceAssertions.Surface[] surfaces = [];
                await using (var first = CreateStartup())
                {
                    var window = new DesktopWindow(first, DesktopApp.CreateWorkspace) { Width = 1090, Height = 700 };
                    await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
                    {
                        await window.StartupReady.WaitAsync(token);
                        var config = Assert.IsType<DesktopSetupPresentation>(first.Setup).Configuration;
                        await ClickAsync("SCR01.C01");
                        await config.UseDefaultsCommand.ExecutionTask!.WaitAsync(token);
                        var active = Assert.IsType<DesktopStartupState>(first.ActiveWorkspace);
                        var presentation = Assert.IsType<DesktopPresentation>(active.Presentation);
                        var model = presentation.Settings;
                        await ClickAsync("Workspace.Settings");
                        await presentation.Shell.NavigateCommand.ExecutionTask!.WaitAsync(token);
                        await ClickAsync("Settings.Appearance");
                        await model.OpenCategoryCommand.ExecutionTask!.WaitAsync(token);
                        var picker = Find<ComboBox>(window, "Settings.Appearance.Whitespace");
                        choices = picker.Items.Cast<object>().Select(item => item.ToString()!).ToArray();
                        var probes = CreateProbes(presentation, config);
                        probes.Window.Show();
                        try
                        {
                            VerifyTransport(probes);
                            var normal = Measure(probes);
                            Assert.Equal([8d, 12d, 8d, 10d, 18d, 32d, 7d], normal);
                            var requiredTargets = MeasureTargets(probes);
                            Assert.All(requiredTargets, size => Assert.True(size > 0));
                            await SelectAsync(0);
                            draft = Assert.IsType<PreferenceValue.Text>(model.WhitespaceDraft!.Value).Value;
                            whileDrafting = Effective(presentation);
                            Assert.Equal(normal, Measure(probes));

                            var revision = model.EffectiveWhitespace!.Revision;
                            var external = await active.Workspace!.SendAsync(new SetLocalOverride(AppearancePreferences.Theme, new PreferenceValue.Text("dark"), revision),
                                new(request, Guid.NewGuid()), token);
                            Assert.IsType<Outcome<EffectivePreference>.Success>(external);
                            await ApplyAsync();
                            afterFailure = Effective(presentation);
                            Assert.Equal("stale-local-preferences", model.Failure?.Code);
                            Assert.Equal("Dark", Find<TextBlock>(window, "Settings.Appearance.Effective").Text);
                            Assert.Equal(ThemeVariant.Dark, window.RequestedThemeVariant);
                            Assert.Equal(normal, Measure(probes));
                            Assert.True(model.WhitespaceDraft!.Revision > revision);
                            await ApplyAsync();
                            afterRetry = Effective(presentation);
                            Assert.Equal("Dark", Find<TextBlock>(window, "Settings.Appearance.Effective").Text);
                            Assert.Equal(ThemeVariant.Dark, window.RequestedThemeVariant);
                            var minimal = Measure(probes);
                            var minimalTargets = MeasureTargets(probes);
                            RemoteControlIntegrationTests.CaptureEvidence(window, "settings-whitespace-minimal.png");

                            await SelectAsync(2);
                            await ApplyAsync();
                            var spacious = Measure(probes);
                            var spaciousTargets = MeasureTargets(probes);
                            RemoteControlIntegrationTests.CaptureEvidence(window, "settings-whitespace-spacious.png");
                            var reopened = CreateProbes(presentation, config);
                            reopened.Window.Show();
                            double[] newMeasures;
                            try
                            {
                                newMeasures = Measure(reopened);
                                Assert.NotSame(probes.Settings, reopened.Settings);
                                Assert.NotSame(probes.Library, reopened.Library);
                                Assert.NotSame(probes.Queue, reopened.Queue);
                            }
                            finally { reopened.Window.Close(); }
                            probes.Window.RequestedThemeVariant = ThemeVariant.Dark;
                            window.Width = 850;
                            var dark = Measure(probes);
                            var darkTargets = MeasureTargets(probes);
                            string[] names = ["Settings", "Library", "Queue", "Sync", "Setup", "Dialog", "Player"];
                            surfaces = [.. names.Select((name, index) => new WhitespaceAssertions.Surface(name, minimal[index],
                                normal[index], spacious[index], newMeasures[index], dark[index],
                                Math.Min(minimalTargets[index], Math.Min(spaciousTargets[index], darkTargets[index])), requiredTargets[index]))];
                        }
                        finally { probes.Window.Close(); }
                        await SelectAsync(0);
                        await ApplyAsync();

                        double[] Measure(ProbeWindow sample)
                        {
                            window.UpdateLayout();
                            sample.Window.UpdateLayout();
                            var appearancePicker = Find<ComboBox>(sample.Settings, "Settings.Appearance.Whitespace");
                            var review = Find<Border>(sample.Settings, "Settings.Appearance.ResetDialog");
                            var grid = Find<DataGrid>(sample.Library, "Library.Details");
                            return [Assert.IsType<WrapPanel>(appearancePicker.Parent).ItemSpacing, Assert.IsType<Grid>(grid.Parent).RowSpacing,
                                Assert.IsType<Grid>(sample.Queue.Content).RowSpacing, Assert.IsType<Grid>(sample.Sync.Content).RowSpacing,
                                Find<StackPanel>(sample.Setup, "Startup.StorageForm").Spacing, review.Padding.Left,
                                Assert.IsType<Border>(sample.Player.Content).Padding.Top];
                        }

                        static double[] MeasureTargets(ProbeWindow sample)
                        {
                            var controls = new Control[]
                            {
                                Find<Button>(sample.Settings, "Settings.Appearance.ApplyWhitespace"),
                                Find<Button>(sample.Library, "Library.SubmitSearch"),
                                Find<Button>(sample.Queue, "Queue.SaveAsPlaylist"),
                                Find<ComboBox>(sample.Sync, "Sync.Device"),
                                Find<Button>(sample.Setup, "SCR01.C02"),
                                Find<Button>(sample.Settings, "Settings.Appearance.ReviewReset"),
                                Find<Button>(sample.Player, "Player.PlayPause")
                            };
                            return [.. controls.Select(control => control.Bounds.Width)];
                        }

                        async Task SelectAsync(int index)
                        {
                            var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                            var control = Assert.Single(tree.Nodes, node => node.AutomationId == "Settings.Appearance.Whitespace" && node.IsEnabled && node.IsVisible);
                            var result = await client.SetPropertyAsync(new SetPropertyRequest { NodeId = control.Id, PropertyName = "SelectedIndex",
                                Value = index.ToString(System.Globalization.CultureInfo.InvariantCulture) }, headers, deadline, token);
                            Assert.True(result.Succeeded, result.Message);
                        }

                        async Task ApplyAsync()
                        {
                            await ClickAsync("Settings.Appearance.ApplyWhitespace");
                            await model.ApplyWhitespaceCommand.ExecutionTask!.WaitAsync(token);
                        }

                        async Task ClickAsync(string id)
                        {
                            var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                            var control = Assert.Single(tree.Nodes, node => node.AutomationId == id && node.IsEnabled && node.IsVisible);
                            var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = control.Id }, headers, deadline, token);
                            Assert.True(result.Succeeded, result.Message);
                        }
                    }, token, ["SelectedIndex"]);
                }

                DesktopSpacing.Apply(AppearancePreferences.Normal);
                await using var second = CreateStartup();
                var reopenedWindow = new DesktopWindow(second, presentation =>
                {
                    restarted = Effective(presentation);
                    return DesktopApp.CreateWorkspace(presentation);
                }) { Width = 1090, Height = 700 };
                await RemoteControlIntegrationTests.WithRemoteWindowAsync(reopenedWindow, async (client, headers, deadline) =>
                {
                    await reopenedWindow.StartupReady.WaitAsync(token);
                    var presentation = Assert.IsType<DesktopPresentation>(second.ActiveWorkspace?.Presentation);
                    var libraryGrid = Find<DataGrid>(reopenedWindow, "Library.Details");
                    Assert.Equal(9, Assert.IsType<Grid>(libraryGrid.Parent).RowSpacing);
                    await ClickAsync("Workspace.Settings");
                    await presentation.Shell.NavigateCommand.ExecutionTask!.WaitAsync(token);
                    await ClickAsync("Settings.Appearance");
                    await presentation.Settings.OpenCategoryCommand.ExecutionTask!.WaitAsync(token);
                    await ClickAsync("Settings.Appearance.ReviewReset");
                    await presentation.Settings.PreviewResetCommand.ExecutionTask!.WaitAsync(token);
                    Assert.Contains(presentation.Settings.ResetPlan!.Inherited, item => item.Key == AppearancePreferences.Whitespace);
                    await ClickAsync("Settings.Appearance.ConfirmReset");
                    await presentation.Settings.ConfirmResetCommand.ExecutionTask!.WaitAsync(token);
                    reset = Effective(presentation);
                    Assert.Equal(12, Assert.IsType<Grid>(libraryGrid.Parent).RowSpacing);

                    async Task ClickAsync(string id)
                    {
                        var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                        var control = Assert.Single(tree.Nodes, node => node.AutomationId == id && node.IsEnabled && node.IsVisible);
                        var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = control.Id }, headers, deadline, token);
                        Assert.True(result.Succeeded, result.Message);
                    }
                }, token);
                WhitespaceAssertions.VerifyLayout(new(choices, draft, whileDrafting, afterFailure, afterRetry, restarted, reset, surfaces));
            }
            finally
            {
                DesktopSpacing.Apply(AppearancePreferences.Normal);
                folder.Delete(recursive: true);
            }
            return true;

            DesktopStartup CreateStartup() => new(defaults, [], library, origin, presentationScheduler: new AvaloniaUiScheduler());
        }, token);
    }

    /// <summary>Verifies the standalone composition places the real Appearance dialog inside a narrow window in both themes.</summary>
    /// <remarks>2026-11-28: Mount the normal standalone workspace at a known client size for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    [Fact]
    public async Task StandaloneAppearanceResetFitsInBothThemes()
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var folder = Directory.CreateTempSubdirectory("beets-whitespace-standalone-dialog-");
            var defaults = JsonBootstrapFile.ResolveDefaults(folder.FullName, Path.Combine(folder.FullName, "Music"));
            try
            {
                await using var desktop = new DesktopStartup(defaults, [], Guid.NewGuid(), Guid.NewGuid(),
                    _ => new PluginWorkerIntegrationTests.TestPlaybackOutput(), presentationScheduler: new AvaloniaUiScheduler());
                var ready = Assert.IsType<Outcome<DesktopStartupState>.Success>(await desktop.StartAsync(token)).Value;
                var models = Assert.IsType<DesktopPresentation>(ready.Presentation);
                var window = new Window { Content = DesktopApp.CreateWorkspace(models), Width = 850, Height = 580 };
                await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, (client, headers, deadline) =>
                    VerifyNarrowResetDialogs(window, models, "standalone", client, headers, deadline, token), token, ["SelectedIndex"]);
            }
            finally
            {
                DesktopSpacing.Apply(AppearancePreferences.Normal);
                folder.Delete(recursive: true);
            }
            return true;
        }, token);
    }

    /// <summary>Opens, measures and dismisses the production reset overlay in both themes at a narrow client size.</summary>
    /// <remarks>2026-11-28: Share the actual dialog route across standalone and connected TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    internal static async Task VerifyNarrowResetDialogs(Window window, DesktopPresentation models, string composition,
        RemoteControl.RemoteControlClient client, Metadata headers, DateTime deadline, CancellationToken token)
    {
        var model = models.Settings;
        window.Width = composition == "standalone" ? 850 : 760;
        window.Height = composition == "standalone" ? 580 : 540;
        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
        await Click("Workspace.Settings");
        await models.Shell.NavigateCommand.ExecutionTask!.WaitAsync(token);
        await Click("Settings.Categories");
        await Click("Settings.Appearance");
        await model.OpenCategoryCommand.ExecutionTask!.WaitAsync(token);
        await Select("Settings.Appearance.Whitespace", 2);
        await Click("Settings.Appearance.ApplyWhitespace");
        await model.ApplyWhitespaceCommand.ExecutionTask!.WaitAsync(token);
        foreach (var (index, expected) in new[] { (1, "Dark"), (0, "Light") })
        {
            // Each theme needs time to render and inspect its own reset dialog.
            deadline = DateTime.UtcNow.AddSeconds(15);
            await Select("Settings.Appearance.Theme", index);
            if (model.AppearanceDraft is not null)
            {
                await Click("SCR28.C01");
                await model.ApplyAppearanceCommand.ExecutionTask!.WaitAsync(token);
            }
            await Click("Settings.Appearance.ReviewReset");
            await model.PreviewResetCommand.ExecutionTask!.WaitAsync(token);
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            var dialog = Find<Border>(window, "Settings.Appearance.ResetDialog");
            Assert.True(dialog.IsEffectivelyVisible);
            var navigation = Find<Grid>(window, "Workspace.Navigation");
            Assert.False(navigation.IsEffectivelyEnabled);
            var sheet = Assert.IsType<Border>(dialog.Child);
            var confirm = Find<Button>(dialog, "Settings.Appearance.ConfirmReset");
            var cancel = Find<Button>(dialog, "Settings.Appearance.CancelReset");
            Assert.True(confirm.IsEffectivelyEnabled);
            Assert.True(cancel.IsEffectivelyEnabled);
            var observation = new WhitespaceAssertions.ResetDialog(composition, sheet.ActualThemeVariant.ToString(),
                window.ClientSize.Width, window.ClientSize.Height, dialog.Padding.Left,
                WhitespaceGeometry.Observe(confirm, window), WhitespaceGeometry.Observe(cancel, window), false);
            RemoteControlIntegrationTests.CaptureEvidence(window, $"settings-whitespace-{composition}-reset-{expected.ToLowerInvariant()}.png");
            await Click("Settings.Appearance.CancelReset");
            Assert.True(navigation.IsEffectivelyEnabled);
            WhitespaceAssertions.VerifyResetDialog(observation with { Dismissed = !dialog.IsEffectivelyVisible }, composition, expected);
        }

        async Task Select(string id, int index)
        {
            var picker = await Locate(id);
            var selection = await client.SetPropertyAsync(new SetPropertyRequest
            {
                NodeId = picker.Id, PropertyName = "SelectedIndex",
                Value = index.ToString(System.Globalization.CultureInfo.InvariantCulture)
            }, headers, deadline, token);
            Assert.True(selection.Succeeded, selection.Message);
        }

        async Task<TreeNode> Locate(string id)
        {
            var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
            return Assert.Single(tree.Nodes, node => node.AutomationId == id && node.IsVisible && node.IsEnabled);
        }

        async Task Click(string id)
        {
            var node = await Locate(id);
            var reply = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
            Assert.True(reply.Succeeded, reply.Message);
        }
    }

    /// <summary>Requires a failed Appearance read to keep startup recoverable with Normal spacing until the catalog is repaired.</summary>
    /// <remarks>2026-11-27: Exercise malformed revision metadata with the existing Retry action for FR-SETTINGS-001#ac-ui-whitespace.</remarks>
    [Fact]
    public async Task UnreadableAppearanceUsesStartupRecoveryUntilRetrySucceeds()
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var folder = Directory.CreateTempSubdirectory("beets-whitespace-recovery-");
            var defaults = JsonBootstrapFile.ResolveDefaults(folder.FullName, Path.Combine(folder.FullName, "Music"));
            var library = Guid.NewGuid();
            var origin = Guid.NewGuid();
            try
            {
                await using (var first = CreateStartup())
                {
                    var model = first.Setup!.Configuration;
                    await model.LoadCommand.ExecuteAsync(null).WaitAsync(token);
                    await model.UseDefaultsCommand.ExecuteAsync(null).WaitAsync(token);
                    Assert.NotNull(first.ActiveWorkspace);
                }
                SeedRevision(new BsonValue("malformed"));

                await using var startup = CreateStartup();
                var window = new DesktopWindow(startup, DesktopApp.CreateWorkspace) { Width = 1090, Height = 700 };
                await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
                {
                    await window.StartupReady.WaitAsync(token);
                    var workspaceExposed = startup.ActiveWorkspace is not null;
                    window.UpdateLayout();
                    var setup = Assert.IsType<StartupView>(window.Content);
                    var baseline = Find<StackPanel>(setup, "Startup.StorageForm").Spacing;
                    var failure = startup.Setup!.Configuration.Failure?.Code;
                    var feedback = setup.GetVisualDescendants().OfType<TextBlock>().Any(text => text.IsEffectivelyVisible &&
                        text.Text?.Contains("Appearance settings", StringComparison.Ordinal) == true);

                    SeedRevision(new BsonValue(1L));
                    var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                    var retry = Assert.Single(snapshot.Nodes, node => node.AutomationId == "SCR02.C01" && node.IsVisible);
                    var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = retry.Id }, headers, deadline, token);
                    Assert.True(result.Succeeded, result.Message);
                    await startup.Setup.Configuration.RetryCommand.ExecutionTask!.WaitAsync(token);
                    var active = Assert.IsType<DesktopPresentation>(startup.ActiveWorkspace?.Presentation);
                    var density = Assert.IsType<Grid>(Find<DataGrid>(window, "Library.Details").Parent).RowSpacing;
                    WhitespaceAssertions.VerifyStartupReadRecovery(new(workspaceExposed, failure, feedback, retry.IsEnabled, baseline,
                        startup.ActiveWorkspace is not null, Effective(active), density));
                }, token);
            }
            finally
            {
                DesktopSpacing.Apply(AppearancePreferences.Normal);
                folder.Delete(recursive: true);
            }
            return true;

            DesktopStartup CreateStartup() => new(defaults, [], library, origin, presentationScheduler: new AvaloniaUiScheduler());
            void SeedRevision(BsonValue revision)
            {
                using var database = new LiteDatabase(defaults.DatabasePath);
                database.GetCollection<BsonDocument>("preference_overrides").Upsert(new BsonDocument
                {
                    ["_id"] = AppearancePreferences.Whitespace, ["RegistryVersion"] = 1, ["LocalRevision"] = revision,
                    ["Value"] = "spacious"
                });
            }
        }, token);
    }

    private static ProbeWindow CreateProbes(DesktopPresentation presentation, BootstrapViewModel configuration)
    {
        var settings = new SettingsView(presentation.Settings, presentation.Shell);
        var library = new LibraryView(presentation.Library, presentation.PlaylistDraft);
        var queue = new QueueView(presentation.Queue, presentation.PlaylistDraft, static _ => null, compact: false, static () => { });
        var sync = new SyncWorkspaceView(presentation.Sync, presentation.SyncList, presentation.DeviceExport, hasMediaHost: false);
        var setup = new StartupView(configuration);
        var player = new PlaybackBar(presentation.Player, _ => null);
        var columnOne = new StackPanel { Children = { player, sync, setup } };
        var columnTwo = new StackPanel { Children = { settings, library, queue } };
        Grid.SetColumn(columnTwo, 1);
        var columns = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), Children = { columnOne, columnTwo } };
        var window = new Window { Width = 1800, Height = 1100, Content = columns };
        return new(window, settings, library, queue, sync, setup, player);
    }

    private static string Effective(DesktopPresentation presentation) =>
        Assert.IsType<PreferenceValue.Text>(presentation.Settings.EffectiveWhitespace!.Value).Value;

    /// <summary>Checks the same attached playback controls in every presentation mode.</summary>
    /// <remarks>2026-11-27: Bind the independently verified player assertions for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    /// <summary>Observes density and control availability in each mounted playback transport.</summary>
    /// <remarks>2026-12-29: Include full-screen Now Playing for TEST-SETTINGS-002#ac-ui-whitespace-desktop and FR-PLAYQUEUE-001#ac-fullscreen-queue.</remarks>
    private static void VerifyTransport(ProbeWindow probe)
    {
        var observed = new List<WhitespaceAssertions.PlayerLayout>();
        var player = probe.Player;
        try
        {
            foreach (var mode in Enum.GetValues<PresentationMode>())
            {
                player.ApplyPresentation(mode);
                var playId = mode switch
                {
                    PresentationMode.Minimum => "SCR16.C01",
                    PresentationMode.FullVisualization => "SCR18.C02",
                    PresentationMode.FullNowPlaying => "Player.FullNowPlaying.PlayPause",
                    _ => "Player.PlayPause"
                };
                var volumeId = mode switch
                {
                    PresentationMode.FullVisualization => "Player.FullVisualization.Volume",
                    PresentationMode.FullNowPlaying => "Player.FullNowPlaying.Volume",
                    _ => "Player.Minimum.Volume"
                };
                var normal = Observe(AppearancePreferences.Normal);
                var minimal = Observe(AppearancePreferences.Minimal);
                var spacious = Observe(AppearancePreferences.Spacious);
                observed.Add(new(mode.ToString(), minimal.Spacing, normal.Spacing, spacious.Spacing,
                    Math.Min(normal.Width, Math.Min(minimal.Width, spacious.Width)),
                    normal.Seek && minimal.Seek && spacious.Seek, normal.Volume && minimal.Volume && spacious.Volume));

                (double Spacing, double Width, bool Seek, bool Volume) Observe(string density)
                {
                    DesktopSpacing.Apply(density);
                    probe.Window.UpdateLayout();
                    return (Assert.IsType<Border>(player.Content).Padding.Top, Find<Button>(player, playId).Bounds.Width,
                        Find<Slider>(player, "Player.Seek").IsEffectivelyVisible, Find<Slider>(player, volumeId).IsEffectivelyVisible);
                }
            }
        }
        finally
        {
            player.ApplyPresentation(PresentationMode.Normal);
            DesktopSpacing.Apply(AppearancePreferences.Normal);
        }
        WhitespaceAssertions.VerifyPlayerLayout([.. observed]);
    }

    private static T Find<T>(Control root, string id) where T : Control =>
        Assert.Single(root.GetVisualDescendants().OfType<T>(), item => AutomationProperties.GetAutomationId(item) == id);

    private sealed record ProbeWindow(Window Window, SettingsView Settings, LibraryView Library, QueueView Queue, SyncWorkspaceView Sync,
        StartupView Setup, PlaybackBar Player);
}
