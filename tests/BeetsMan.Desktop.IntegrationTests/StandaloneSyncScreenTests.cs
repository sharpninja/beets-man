using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaSync;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Guards the Library's optional Sync feature on a desktop with no registered host.</summary>
/// <remarks>2026-11-26: Cover standalone availability for FR-FILESYNC-001 and keep FR-DISPATCH-001#ac-responsive on the ordinary Library entry point.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class StandaloneSyncScreenTests
{
    /// <summary>Checks the visible disabled route and the typed unavailable result for a direct query.</summary>
    /// <remarks>2026-11-26: Reject a clickable standalone Sync tab or an untyped fallback.</remarks>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("enabled", "disabled Sync action")]
    [InlineData("wrong outcome", "typed host-required failure")]
    [InlineData("production", null)]
    [Trait("Category", "Integration")]
    public async Task StandaloneOffersLibraryAndGuardsSync(string fixture, string? rejected)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var library = new Button { Content = "Browse Library" };
            AutomationProperties.SetAutomationId(library, "Library.Details");
            var sync = new Button { Content = "Sync", IsEnabled = fixture == "enabled" };
            AutomationProperties.SetAutomationId(sync, "Library.List.Sync");
            var temp = Directory.CreateTempSubdirectory("beets-standalone-sync-");
            var defaults = JsonBootstrapFile.ResolveDefaults(temp.FullName, Path.Combine(temp.FullName, "Music"));
            await using var startup = fixture == "production" ? new DesktopStartup(defaults, [], Guid.NewGuid(), Guid.NewGuid(),
                presentationScheduler: new AvaloniaUiScheduler()) : null;
            var window = startup is null ? new Window { Content = new StackPanel { Children = { library, sync } } } :
                new DesktopWindow(startup, DesktopApp.CreateWorkspace);
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                async Task Check()
                {
                    if (startup is not null)
                    {
                        var setup = Assert.IsType<DesktopSetupPresentation>(startup.Setup).Configuration;
                        await Assert.IsType<DesktopWindow>(window).StartupReady.WaitAsync(token);
                        var initial = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                        var useDefaults = Assert.Single(initial.Nodes, node => node.AutomationId == "SCR01.C01" && node.IsVisible && node.IsEnabled);
                        var started = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = useDefaults.Id }, headers, deadline, token);
                        Assert.True(started.Succeeded, started.Message);
                        await Assert.IsAssignableFrom<Task>(setup.UseDefaultsCommand.ExecutionTask).WaitAsync(token);
                    }
                    var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                    Assert.Contains(snapshot.Nodes, node => node.AutomationId == "Library.Details" && node.IsEnabled && node.IsVisible);
                    Assert.True(snapshot.Nodes.Any(node => node.AutomationId == "Library.List.Sync" && node.IsVisible && !node.IsEnabled),
                        "A standalone desktop must expose a disabled Sync action.");
                    Outcome<MediaSyncState> result = startup is not null
                        ? await Assert.IsAssignableFrom<IRequestDispatcher>(startup.ActiveWorkspace?.Workspace)
                            .QueryAsync(new GetMediaSyncState(), new(Guid.NewGuid(), null), token)
                        : fixture == "wrong outcome" ? (Outcome<MediaSyncState>)new Outcome<MediaSyncState>.Success(new(0, [], [])) :
                            new Outcome<MediaSyncState>.DependencyFailure("media-sync-host-required", false);
                    Assert.True(result is Outcome<MediaSyncState>.DependencyFailure { Code: "media-sync-host-required", Retryable: false },
                        "The standalone query must return a typed host-required failure.");
                }
                if (rejected is null)
                    await Check();
                else
                    Assert.Contains(rejected, (await Assert.ThrowsAnyAsync<XunitException>(Check)).Message, StringComparison.Ordinal);
            }, token);
            return true;
        }, token);
    }
}
