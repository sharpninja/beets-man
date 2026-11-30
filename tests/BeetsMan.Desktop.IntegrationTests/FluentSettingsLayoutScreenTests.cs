using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Tests;
using BeetsMan.Desktop.Views;
using Grpc.Core;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Observes the mounted Settings routes through the action-only controller.</summary>
/// <remarks>2026-11-28: Bind the proven layout assertions to standalone Settings for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class FluentSettingsLayoutScreenTests
{
    /// <summary>Traverses every category at the supported minimum and both sides of the navigation breakpoint.</summary>
    /// <remarks>2026-11-28: Seed standalone table data for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    /// <remarks>2026-11-28: Match the connected test client's snapshot bound for populated tables.</remarks>
    [Fact]
    public async Task FluentSettingsLayout_MatchesContractInStandaloneWorkspace()
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var profile = Directory.CreateTempSubdirectory("beets-fluent-settings-");
            try
            {
                var defaults = JsonBootstrapFile.ResolveDefaults(profile.FullName, Path.Combine(profile.FullName, "Music"));
                await using var startup = new DesktopStartup(defaults, [], Guid.NewGuid(), Guid.NewGuid(),
                    _ => new PluginWorkerIntegrationTests.TestPlaybackOutput(), presentationScheduler: new AvaloniaUiScheduler());
                var ready = Assert.IsType<Outcome<DesktopStartupState>.Success>(await startup.StartAsync(token)).Value;
                var models = Assert.IsType<DesktopPresentation>(ready.Presentation);
                Assert.NotNull(ready.Bootstrap.Effective);
                await SeedTablesAsync(startup, ready, profile, token);
                var workspace = DesktopApp.CreateWorkspace(models, ready.PluginPackages, ready.Bootstrap.Effective, hostName: null);
                var window = new Window { Content = workspace, Width = 1280, Height = 800 };
                await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, (client, headers, _) =>
                    VerifyRoutes(window, models, connectedOperator: false, client, headers, token), token, ["SelectedIndex"],
                    maxSnapshotBytes: 16 * 1024 * 1024);
            }
            finally
            {
                DesktopSpacing.Apply(AppearancePreferences.Normal);
                profile.Delete(recursive: true);
            }
            return true;
        }, token);
    }

    /// <summary>Supplies deterministic package fixture archives to the shared driver.</summary>
    /// <remarks>2026-11-28: Seed the connected and standalone test profiles for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    internal static Task SeedTablesAsync(DesktopStartup desktop, DesktopStartupState ready, DirectoryInfo profile,
        CancellationToken token) => FluentSettingsInteractionDriver.SeedTablesAsync(desktop, ready, CreateArchives(profile), token);

    /// <summary>Creates both inert versions in the caller's isolated fixture directory.</summary>
    /// <remarks>2026-11-28: Reuse the same files in the native and headless test lanes for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    internal static string[] CreateArchives(DirectoryInfo directory) => [.. FluentSettingsInteractionDriver.FixtureVersions.Select(
        version => PluginWorkerIntegrationTests.CreateArchive(directory.CreateSubdirectory("settings-plugin-" + version), "panel", version))];

    /// <summary>Drives the production workspace through the shared responsive contract.</summary>
    /// <remarks>2026-11-28: Use the native scenario's driver for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    internal static Task VerifyRoutes(Window window, DesktopPresentation models, bool connectedOperator,
        RemoteControl.RemoteControlClient client, Metadata headers, CancellationToken token) =>
        FluentSettingsInteractionDriver.VerifyRoutes(window, models, connectedOperator, client, headers, token,
            message => TestContext.Current.TestOutputHelper?.WriteLine(message));
}
