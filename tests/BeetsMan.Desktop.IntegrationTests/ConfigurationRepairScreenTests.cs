using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Xunit;
using Xunit.Sdk;
using LayoutContract = BeetsMan.Desktop.Tests.StartupWinuiLayoutAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Checks the repair location, configuration handoff and reopening of the same cached catalog.</summary>
/// <remarks>2026-11-26: Exercise the STB11 control path for TEST-CONFIG-001 and FR-CONFIG-001#ac-repair.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class ConfigurationRepairScreenTests
{
    private static readonly Guid CacheIdentity = Guid.Parse("b2110000-0000-0000-0000-000000000002");

    /// <summary>Requires the precise error location, same-path handoff, and original ready cache after Retry.</summary>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("wrong column", "one-based location")]
    [InlineData("wrong file", "open the reported configuration")]
    [InlineData("replaced cache", "preserve the original cache")]
    [InlineData("production", null)]
    [Trait("Category", "Integration")]
    public async Task RepairsTheExactConfigurationAndKeepsTheCatalog(string fixture, string? rejection)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch<bool>(async () =>
        {
            var directory = Directory.CreateTempSubdirectory("configuration-repair-fixture-");
            var defaults = JsonBootstrapFile.ResolveDefaults(directory.FullName, Path.Combine(directory.FullName, "Music"));
            var production = fixture == "production";
            try
            {
                var editor = new FixtureConfigurationEditor();
                var expectedCache = production ? await SeedRepairAsync(defaults, editor, token) : CacheIdentity;
                await using var startup = production ? new DesktopStartup(defaults, [], Guid.NewGuid(), Guid.NewGuid(),
                    presentationScheduler: new AvaloniaUiScheduler(), openConfigurationFile: editor.OpenAsync) : null;
                var window = startup is null ? new Window { Width = 1050, Height = 720 } :
                    new DesktopWindow(startup, DesktopApp.CreateWorkspace) { Width = 700, Height = 480 };
                var observation = startup is null ? MockControls(window, fixture, defaults.SettingsPath) :
                    ActualObservation(startup, editor, expectedCache, token);
                await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
                {
                    async Task Click(string id)
                    {
                        var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                        var action = Assert.Single(tree.Nodes, item => item.AutomationId == id && item.IsVisible && item.IsEnabled);
                        var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = action.Id }, headers, deadline, token);
                        Assert.True(result.Succeeded, result.Message);
                    }

                    async Task Check()
                    {
                        if (window is DesktopWindow desktop)
                            await desktop.StartupReady.WaitAsync(token);
                        // 2026-11-26: Observe the rendered repair template after startup for FR-CONFIG-001#ac-repair.
                        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                        window.UpdateLayout();
                        var location = Assert.Single(window.GetVisualDescendants().OfType<TextBlock>(),
                            item => AutomationProperties.GetAutomationId(item) == "Startup.RepairLocation");
                        Assert.True(location.Text?.Contains("line 3, byte column 14", StringComparison.OrdinalIgnoreCase) == true,
                            "Repair must identify the one-based location.");
                        Assert.DoesNotContain("fixture-only-secret", location.Text, StringComparison.Ordinal);
                        if (production)
                        {
                            var dialog = Assert.Single(window.GetVisualDescendants().OfType<Border>(),
                                item => AutomationProperties.GetAutomationId(item) == "Startup.RepairDialog" && item.IsEffectivelyVisible);
                            var backgroundPath = Assert.Single(window.GetVisualDescendants().OfType<TextBox>(),
                                item => AutomationProperties.GetAutomationId(item) == "Startup.SettingsPath");
                            var retry = Assert.Single(window.GetVisualDescendants().OfType<Button>(),
                                item => AutomationProperties.GetAutomationId(item) == "SCR02.C01" && item.IsEffectivelyVisible);
                            var open = Assert.Single(window.GetVisualDescendants().OfType<Button>(),
                                item => AutomationProperties.GetAutomationId(item) == "SCR02.C02" && item.IsEffectivelyVisible);
                            StartupExperienceTests.VerifyWinuiAction(retry, window);
                            StartupExperienceTests.VerifyWinuiAction(open, window);
                            var locationInside = dialog.GetVisualDescendants().Contains(location);
                            var setupEnabled = backgroundPath.IsEffectivelyEnabled;
                            var retryFocused = retry.IsFocused;
                            RemoteControlIntegrationTests.CaptureEvidence(window, "stb11-repair-minimum-size.png");
                            await Click("SCR02.C01");
                            await startup!.Setup!.Configuration.RetryCommand.ExecutionTask!.WaitAsync(token);
                            LayoutContract.VerifyRepair(new(locationInside, setupEnabled, retryFocused,
                                dialog.IsEffectivelyVisible, startup.ActiveWorkspace is not null));
                        }
                        await Click("SCR02.C02");
                        await observation.OpenFinished().WaitAsync(token);
                        Assert.True(observation.Opened().SequenceEqual([defaults.SettingsPath]), "Repair must open the reported configuration.");
                        if (production)
                        {
                            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), item =>
                                item.IsEffectivelyVisible && item.Text == "Save changes to the configuration file, then choose Retry.");
                            RemoteControlIntegrationTests.CaptureEvidence(window, "stb11-config-repaired-retry-pending.png");
                        }
                        await Click("SCR02.C01");
                        await observation.RetryFinished().WaitAsync(token);
                        Assert.True(observation.Cache() == observation.ExpectedCache, "Retry must preserve the original cache.");
                        Assert.Contains(window.GetVisualDescendants().OfType<Control>(), item =>
                            AutomationProperties.GetAutomationId(item) == "Diagnostics.Events" && item.IsEffectivelyVisible);
                        if (startup?.ActiveWorkspace?.Presentation?.Diagnostics.Page is { } page)
                        {
                            var reload = Assert.Single(page.Entries, item => item.Code == "1004");
                            var cache = Assert.Single(page.Entries, item => item.Code == "1003");
                            Assert.NotNull(reload.CorrelationId);
                            Assert.Equal(reload.CorrelationId, cache.CorrelationId);
                        }
                    }

                    if (rejection is null)
                        await Check();
                    else
                        Assert.Contains(rejection, (await Assert.ThrowsAnyAsync<XunitException>(Check)).Message, StringComparison.Ordinal);
                }, token);
            }
            finally { directory.Delete(recursive: true); }
            return true;
        }, token);
    }

    /// <summary>Creates a previously valid catalog and then reproduces the malformed source of the repair screen.</summary>
    private static async Task<Guid> SeedRepairAsync(BootstrapSettings settings, FixtureConfigurationEditor editor, CancellationToken token)
    {
        var file = new JsonBootstrapFile(settings);
        var missing = await file.ReadAsync(token);
        Assert.IsType<Outcome<BootstrapFileRead>.Success>(await file.WriteAsync(settings, missing.Stamp, token));
        editor.Restored = await File.ReadAllTextAsync(settings.SettingsPath, token);
        await File.WriteAllTextAsync(settings.SettingsPath, "{\n  \"Private\": \"fixture-only-secret\",\n  \"Library\": !\n}\n", token);
        using var store = LiteDbDesktopPlaylistStore.Open(settings.DatabasePath, allowCreate: true);
        return store.StoreId;
    }

    private static Observation ActualObservation(DesktopStartup startup, FixtureConfigurationEditor editor, Guid expectedCache, CancellationToken token)
    {
        var setup = startup.Setup!.Configuration;
        return new(() => editor.Paths, () => startup.ActiveWorkspace?.PlaybackSessionId, expectedCache,
            () => setup.OpenConfigurationCommand.ExecutionTask ?? Task.CompletedTask,
            async () =>
            {
                await setup.RetryCommand.ExecutionTask!.WaitAsync(token);
                var active = Assert.IsType<DesktopPresentation>(startup.ActiveWorkspace?.Presentation);
                await active.Shell.NavigateCommand.ExecutionTask!.WaitAsync(token);
                await active.Diagnostics.LoadCommand.ExecutionTask!.WaitAsync(token);
                Assert.NotNull(active.Diagnostics.Page);
            });
    }

    private sealed class FixtureConfigurationEditor
    {
        public List<string> Paths { get; } = [];
        public string Restored { get; set; } = string.Empty;

        public async Task<bool> OpenAsync(string path, CancellationToken token)
        {
            Paths.Add(path);
            await File.WriteAllTextAsync(path, Restored, token);
            return true;
        }
    }

    private static Observation MockControls(Window window, string fixture, string configPath)
    {
        var actions = new List<string>();
        Guid? currentCache = null;
        var location = Named(new TextBlock { Text = fixture == "wrong column" ? "Line 3, byte column 13" : "Line 3, byte column 14" },
            "Startup.RepairLocation");
        var open = Named(new Button { Content = "Open configuration" }, "SCR02.C02");
        var retry = Named(new Button { Content = "Retry" }, "SCR02.C01");
        open.Click += (_, _) => actions.Add(fixture == "wrong file" ? Path.Combine(Path.GetTempPath(), "elsewhere.json") : configPath);
        retry.Click += (_, _) =>
        {
            currentCache = fixture == "replaced cache" ? Guid.Empty : CacheIdentity;
            window.Content = Named(new DataGrid(), "Diagnostics.Events");
        };
        window.Content = new StackPanel { Children = { location, open, retry } };
        return new(() => actions, () => currentCache, CacheIdentity, () => Task.CompletedTask, () => Task.CompletedTask);
    }

    private static T Named<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }

    private sealed record Observation(Func<IReadOnlyList<string>> Opened, Func<Guid?> Cache, Guid ExpectedCache,
        Func<Task> OpenFinished, Func<Task> RetryFinished);
}
