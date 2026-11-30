using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Adapters.Playback;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises the composed desktop window from first-run choice to the ready workspace.</summary>
/// <remarks>2026-11-26: Verify STB01 handoff for FR-CONFIG-001#ac-defaults, with an input-free driver for TEST-CONFIG-002.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class DesktopWindowIntegrationTests
{
    /// <summary>Exits setup as soon as a workspace owns the existing catalog, even when setup data did not change.</summary>
    /// <remarks>2026-11-26: Reproduce the configured-startup loop for FR-CONFIG-001#ac-repair and TEST-CONFIG-002, including a failed initial activation.</remarks>
    [Theory]
    [InlineData("configured mock", false, null)]
    [InlineData("custom mock", true, null)]
    [InlineData("stuck mock", false, "replace setup when the catalog is active")]
    [InlineData("configured production", false, null)]
    [InlineData("custom production", true, null)]
    [InlineData("repair mock", true, null)]
    [InlineData("restart loop mock", true, "replace setup when the catalog is active")]
    [InlineData("repair production", true, null)]
    [Trait("Category", "Integration")]
    public async Task OpensExistingCatalogWithoutLoopingThroughLocations(string fixture, bool chooseLocations, string? rejection)
    {
        var token = TestContext.Current.CancellationToken;
        var ui = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await ui.Dispatch<bool>(async () =>
        {
            var repair = fixture.StartsWith("repair", StringComparison.Ordinal) || fixture == "restart loop mock";
            var directory = Directory.CreateTempSubdirectory("beets-startup-existing-");
            try
            {
                var music = Directory.CreateDirectory(Path.Combine(directory.FullName, "Music"));
                var settings = JsonBootstrapFile.ResolveDefaults(directory.FullName, music.FullName);
                Guid catalogId;
                using (var catalog = LiteDbDesktopPlaylistStore.Open(settings.DatabasePath, allowCreate: true))
                    catalogId = catalog.StoreId;
                byte[]? original = null;
                if (!chooseLocations || repair)
                {
                    var file = new JsonBootstrapFile(settings);
                    var read = await file.ReadAsync(token);
                    await file.WriteAsync(settings, read.Stamp, token);
                    original = await File.ReadAllBytesAsync(settings.SettingsPath, token);
                }

                var activationAttempts = 0;
                await using var startup = fixture.EndsWith("production", StringComparison.Ordinal)
                    ? new DesktopStartup(settings, [], Guid.NewGuid(), Guid.NewGuid(), repair ? catalog =>
                    {
                        if (++activationAttempts == 1)
                            throw new IOException("Scripted failure after bootstrap resolves the configuration.");
                        return new SoundFlowPlaybackOutput(catalog);
                    } : null, presentationScheduler: new AvaloniaUiScheduler()) : null;
                var config = startup?.Setup?.Configuration;
                Guid? activeCatalog = null;
                var handoffs = 0;
                Window window;
                if (startup is not null)
                {
                    window = new DesktopWindow(startup, presentation =>
                    {
                        Assert.Same(presentation, startup.ActiveWorkspace?.Presentation);
                        activeCatalog = startup.ActiveWorkspace?.PlaybackSessionId;
                        handoffs++;
                        return DesktopApp.CreateWorkspace(presentation);
                    });
                }
                else
                {
                    var surface = new StackPanel();
                    var action = new Button { Content = "Use these locations", IsVisible = chooseLocations };
                    AutomationProperties.SetAutomationId(action, "Startup.ApplyLocations");
                    surface.Children.Add(action);
                    window = new Window { Content = surface, Width = 1120, Height = 690 };
                    void ShowConfigured()
                    {
                        activeCatalog = catalogId;
                    if (fixture is "stuck mock" or "restart loop mock")
                            return;
                        handoffs++;
                        var library = new Button { Content = "Library" };
                        AutomationProperties.SetAutomationId(library, "Library.Details");
                        window.Content = library;
                    }
                    window.Opened += (_, _) =>
                    {
                    if (!chooseLocations)
                            ShowConfigured();
                    };
                    action.Click += (_, _) => ShowConfigured();
                }

                await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
                {
                    async Task Click(string id)
                    {
                        var setup = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                        var action = Assert.Single(setup.Nodes, node => node.AutomationId == id && node.IsVisible && node.IsEnabled);
                        var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = action.Id }, headers, deadline, token);
                        Assert.True(result.Succeeded, result.Message);
                    }

                    async Task Check()
                    {
                        if (window is DesktopWindow desktop)
                            await desktop.StartupReady.WaitAsync(token);
                        if (repair)
                        {
                            Assert.Null(startup?.ActiveWorkspace);
                            Assert.Equal(0, handoffs);
                            Assert.Equal(original, await File.ReadAllBytesAsync(settings.SettingsPath, token));
                            if (startup is not null)
                            {
                                Assert.Equal("desktop-activation-failed", config?.Failure?.Code);
                                var diagnostics = startup.Setup!.Diagnostics;
                                await diagnostics.LoadCommand.ExecuteAsync(null).WaitAsync(token);
                                Assert.Contains(diagnostics.Page!.Entries, entry => entry.Code == "5604" && entry.CorrelationId is not null);
                                RemoteControlIntegrationTests.CaptureEvidence(window, "01-startup-activation-failed.png");
                            }
                        }
                        if (chooseLocations)
                        {
                            if (config is not null)
                            {
                                await Click("SCR01.C02");
                                await config.EditLocationsCommand.ExecutionTask!.WaitAsync(token);
                                if (repair)
                                    RemoteControlIntegrationTests.CaptureEvidence(window, "02-startup-review-locations.png");
                            }
                            await Click("Startup.ApplyLocations");
                            if (config is not null)
                                await config.ApplyLocationsCommand.ExecutionTask!.WaitAsync(token);
                        }

                        Assert.Equal(catalogId, activeCatalog);
                        var opened = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                        Assert.True(handoffs == 1 && opened.Nodes.Any(node => node.AutomationId == "Library.Details" && node.IsVisible),
                            "The window must replace setup when the catalog is active.");
                        Assert.DoesNotContain(opened.Nodes, node => node.AutomationId == "Startup.ApplyLocations" && node.IsVisible);
                        if (repair && startup is not null)
                        {
                            Assert.Equal(2, activationAttempts);
                            Assert.Equal(BootstrapStatus.Ready, config?.State?.Status);
                            RemoteControlIntegrationTests.CaptureEvidence(window, "03-startup-library-opened.png");
                        }
                        if (!chooseLocations && original is not null)
                            Assert.Equal(original, await File.ReadAllBytesAsync(settings.SettingsPath, token));
                    }

                    if (rejection is null)
                        await Check();
                    else
                        Assert.Contains(rejection, (await Assert.ThrowsAnyAsync<XunitException>(Check)).Message, StringComparison.Ordinal);
                }, token);
            }
            finally
            {
                directory.Delete(recursive: true);
            }
            return true;
        }, token);
    }

    /// <summary>Checks the first-run window keeps setup explicit and opens the workspace after success.</summary>
    /// <remarks>2026-11-26: Exercise the same STB01 assertions with the production window and a mock window that can omit the handoff.</remarks>
    [Theory]
    [InlineData("correct")]
    [InlineData("omit handoff")]
    [InlineData("production")]
    [InlineData("production recovery")]
    [Trait("Category", "Integration")]
    public async Task FirstRunWorkspaceHandoffMatchesContract(string fixture)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var directory = Directory.CreateTempSubdirectory("beets-ui-handoff-");
            try
            {
                var defaults = JsonBootstrapFile.ResolveDefaults(directory.FullName, Path.Combine(directory.FullName, "Music"));
                await using var startup = new DesktopStartup(defaults, [], Guid.NewGuid(), Guid.NewGuid(),
                    presentationScheduler: new AvaloniaUiScheduler());
                var config = Assert.IsType<DesktopSetupPresentation>(startup.Setup).Configuration;
                var opened = 0;
                var recovered = fixture == "production recovery";
                var reported = new List<Exception>();
                var openingError = new InvalidOperationException("scripted workspace rendering failure");
                Control ReadyWorkspace(DesktopPresentation presentation)
                {
                    Assert.Same(presentation, startup.ActiveWorkspace?.Presentation);
                    opened++;
                    if (recovered && opened == 1)
                        throw openingError;
                    if (fixture == "production" || recovered)
                        return DesktopApp.CreateWorkspace(presentation);
                    var library = new Button { Content = "Library" };
                    AutomationProperties.SetAutomationId(library, "Library.Details");
                    return library;
                }
                Window window;
                if (fixture == "production" || recovered)
                    window = new DesktopWindow(startup, ReadyWorkspace, reported.Add);
                else
                {
                    window = new Window { Content = new StartupView(config), Width = 860, Height = 590 };
                    window.Opened += (_, _) => config.LoadCommand.Execute(null);
                    config.PropertyChanged += (_, args) =>
                    {
                        if (fixture != "omit handoff" && args.PropertyName == nameof(BootstrapViewModel.State) &&
                            config.State?.Status == BootstrapStatus.Ready && startup.ActiveWorkspace?.Presentation is { } presentation)
                            window.Content = ReadyWorkspace(presentation);
                    };
                }
                await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
                {
                    async Task AssertHandoff()
                    {
                        await (window is DesktopWindow desktop ? desktop.StartupReady : config.LoadCommand.ExecutionTask!).WaitAsync(token);
                        Assert.False(File.Exists(defaults.SettingsPath));
                        Assert.False(File.Exists(defaults.DatabasePath));
                        Assert.Equal(0, opened);
                        var before = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                        var action = Assert.Single(before.Nodes, node => node.AutomationId == "SCR01.C01" && node.IsVisible && node.IsEnabled);
                        var clicked = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = action.Id }, headers, deadline, token);
                        Assert.True(clicked.Succeeded, clicked.Message);
                        await config.UseDefaultsCommand.ExecutionTask!.WaitAsync(token);
                        Assert.True(File.Exists(defaults.SettingsPath));
                        Assert.True(File.Exists(defaults.DatabasePath));
                        if (!recovered)
                            Assert.True(opened == 1, "Ready setup must hand off to the active workspace exactly once.");
                        var after = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                        if (recovered)
                        {
                            Assert.Same(openingError, Assert.Single(reported));
                            var retry = Assert.Single(after.Nodes, node => node.AutomationId == "Startup.RetryWorkspace" && node.IsVisible && node.IsEnabled);
                            var reopened = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = retry.Id }, headers, deadline, token);
                            Assert.True(reopened.Succeeded, reopened.Message);
                            after = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                        }
                        Assert.True(opened == (recovered ? 2 : 1) && after.Nodes.Any(node => node.AutomationId == "Library.Details" && node.IsVisible),
                            "Ready setup must hand off to the active workspace exactly once.");
                        if (fixture == "production" || recovered)
                            Assert.IsType<LibraryView>(window.Content);
                        Assert.DoesNotContain(after.Nodes, node => node.AutomationId == "SCR01.C01" && node.IsVisible);
                    }
                    if (fixture == "omit handoff")
                    {
                        var rejected = await Assert.ThrowsAnyAsync<XunitException>(AssertHandoff);
                        Assert.Contains("hand off to the active workspace", rejected.Message, StringComparison.Ordinal);
                    }
                    else
                        await AssertHandoff();
                }, token);
            }
            finally
            {
                directory.Delete(recursive: true);
            }
            return true;
        }, token);
    }
}
