using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Avalonia.RemoteControl.Protocol.V1;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Tests;
using BeetsMan.Host.Adapters.Persistence;
using BeetsMan.Host.Adapters.Syncthing;
using BeetsMan.Host.Api;
using BeetsMan.Host.Application;
using BeetsMan.Host.Bootstrap;
using BeetsMan.Host.Tests;
using Grpc.Core;
using Grpc.Net.Client;
using LiteDB;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;
using JsonSerializer = System.Text.Json.JsonSerializer;
using Rect = Avalonia.Rect;
using SettingsContract = BeetsMan.Desktop.Tests.FluentSettingsLayoutAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Observes actual desktop geometry across two native app processes.</summary>
/// <remarks>2026-11-27: Prove Apply, persistence and Appearance reset without simulating system input for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
[Trait("Category", "NativeDesktop")]
public sealed partial class NativeWhitespaceScreenTests
{
    private const string Picker = "Settings.Appearance.Whitespace";
    private const string Apply = "Settings.Appearance.ApplyWhitespace";

    /// <summary>Checks layout before and after each accepted command and after closing and restarting.</summary>
    /// <remarks>2026-11-28: Check usable native Settings and confirmation bounds at every transition for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    [Fact]
    public async Task NativeWhitespaceRestoresAndResets()
    {
        var token = TestContext.Current.CancellationToken;
        var fixture = typeof(NativeFixture.Program).Assembly.Location;
        var desktop = typeof(BeetsMan.Desktop.Bootstrap.DesktopStartup).Assembly.Location;
        var root = Directory.CreateTempSubdirectory("beets-native-whitespace-");
        var profile = root.CreateSubdirectory("profile");
        profile.CreateSubdirectory("Music");
        var evidence = Environment.GetEnvironmentVariable(RemoteControlTestApp.FramesDirectoryVariable);
        var normal = 0d;
        var draft = 0d;
        var minimal = 0d;
        var spacious = 0d;
        var reopened = 0d;
        var reset = 0d;
        var applyAfterRestart = true;
        var applyAfterReset = true;
        var targets = new List<WhitespaceAssertions.AppearanceTargets>();
        var viewports = new List<SettingsViewport>();
        IReadOnlyList<NativeSettingsPage> settingsPages = [];
        WhitespaceAssertions.TargetBounds? resetConfirm = null;
        WhitespaceAssertions.TargetBounds? resetCancel = null;
        try
        {
            await RunDesktopAsync(root, profile, "first", async remote =>
            {
                await remote.Click("SCR01.C01");
                await remote.OpenAppearance();
                settingsPages = await remote.VerifySettingsRoutes(evidence);
                await remote.Resize(700, 480);
                await remote.Click("Settings.Categories");
                await remote.Capture(evidence, "settings-categories-700");
                await remote.Click("Settings.Playback");
                await remote.Find("Settings.Heading", observed: heading => heading.IsFocused);
                foreach (var (width, height) in new[] { (700, 480), (1007, 680), (1008, 680), (1280, 800) })
                {
                    await remote.Resize(width, height);
                    var compact = width < 1008;
                    await remote.ExpectCategoryNavigation(compact);
                    var resume = await remote.Geometry("Settings.Playback.Resume");
                    Assert.True(resume.Width > 0 && resume.Height > 0);
                    Assert.Equal(resume.Width, resume.VisibleWidth, precision: 1);
                    Assert.Equal(resume.Height, resume.VisibleHeight, precision: 1);
                    viewports.Add(new(width, height, compact, resume));
                    await remote.Capture(evidence, $"settings-playback-{width}");
                }
                await remote.Click("Settings.Appearance");
                await remote.Find(Picker, enabled: true);
                normal = await remote.Margin();
                targets.Add(await remote.AppearanceTargets("Normal"));
                await remote.Select(0);
                await remote.Find(Apply, enabled: true);
                draft = await remote.Margin();
                targets.Add(await remote.AppearanceTargets("Draft"));
                await remote.Click(Apply);
                minimal = await remote.Margin(previous: normal);
                await remote.Find(Apply, enabled: false);
                targets.Add(await remote.AppearanceTargets("Minimal"));
                await remote.Capture(evidence, "minimal");

                await remote.Select(2);
                await remote.Click(Apply);
                spacious = await remote.Margin(previous: minimal);
                await remote.Find(Apply, enabled: false);
                targets.Add(await remote.AppearanceTargets("Spacious"));
                await remote.Capture(evidence, "spacious");
            }, token);
            await RunDesktopAsync(root, profile, "restart", async remote =>
            {
                await remote.OpenAppearance();
                applyAfterRestart = RemoteWindow.IsEnabled(await remote.Find(Apply));
                reopened = await remote.Margin();
                targets.Add(await remote.AppearanceTargets("Reopened"));
                await remote.Capture(evidence, "restart");
                await remote.Click("Settings.Appearance.ReviewReset");
                resetConfirm = await remote.Geometry("Settings.Appearance.ConfirmReset");
                resetCancel = await remote.Geometry("Settings.Appearance.CancelReset", requireFocus: true);
                WhitespaceAssertions.VerifyNativeResetTargets(resetConfirm, resetCancel);
                await remote.Capture(evidence, "confirmation");
                await remote.Click("Settings.Appearance.ConfirmReset");
                reset = await remote.Margin(previous: reopened);
                applyAfterReset = RemoteWindow.IsEnabled(await remote.Find(Apply));
                targets.Add(await remote.AppearanceTargets("Reset"));
                await remote.Capture(evidence, "reset");
            }, token);

            var result = new WhitespaceAssertions.NativeLayout(normal, draft, minimal, spacious, reopened, reset,
                applyAfterRestart, applyAfterReset);
            WhitespaceAssertions.VerifyNativeLayout(result);
            WhitespaceAssertions.VerifyAppearanceTargets([.. targets]);
            if (evidence is not null)
            {
                using var fixtureStream = File.OpenRead(fixture);
                using var desktopStream = File.OpenRead(desktop);
                var receipt = new
                {
                    Observed = result,
                    Controls = targets,
                    SettingsViewports = viewports,
                    SettingsPages = settingsPages,
                    ResetDialog = new { Confirm = resetConfirm, Cancel = resetCancel },
                    Platform = OperatingSystem.IsWindows() ? "win32" : "x11",
                    Display = Environment.GetEnvironmentVariable("DISPLAY"),
                    FixtureSha256 = Convert.ToHexString(SHA256.HashData(fixtureStream)),
                    DesktopSha256 = Convert.ToHexString(SHA256.HashData(desktopStream))
                };
                await File.WriteAllTextAsync(Path.Combine(evidence, "settings-whitespace-native.json"), JsonSerializer.Serialize(receipt), token);
            }
        }
        finally { await DeleteFixtureAsync(root); }
    }

    /// <summary>Verifies the responsive interactions through a standalone native Beets Man window.</summary>
    /// <remarks>2026-11-28: Reuse the mounted interaction assertions for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    [Fact]
    public async Task NativeStandaloneFluentSettingsInteractionsMatchContract()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-native-settings-interactions-");
        try
        {
            var profile = root.CreateSubdirectory("profile");
            profile.CreateSubdirectory("Music");
            var evidence = Environment.GetEnvironmentVariable(RemoteControlTestApp.FramesDirectoryVariable);
            await RunDesktopAsync(root, profile, "standalone", async remote =>
            {
                await remote.Click("SCR01.C01");
                await remote.VerifySettingsInteractions(evidence, connectedOperator: false);
            }, token);
        }
        finally { await DeleteFixtureAsync(root); }
    }

    /// <summary>Observes the complete native Settings layout through a registered operator's authenticated host.</summary>
    /// <remarks>2026-11-28: Exercise every route and permission-sensitive Library actions for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    /// <remarks>2026-11-28: Exercise the mounted interactions in the authorized host workspace for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    [Fact]
    public async Task NativeConnectedFluentSettingsLayoutMatchesContract()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-native-connected-settings-");
        try
        {
            var profile = root.CreateSubdirectory("profile");
            var music = profile.CreateSubdirectory("Music").FullName;
            var library = Guid.NewGuid();
            var instance = Guid.NewGuid();
            var hostDatabase = Path.Combine(root.FullName, "host.db");
            using (LiteDbHostPlaylistStore.Open(hostDatabase, true)) { }
            using (var catalog = new LiteDatabase(hostDatabase))
            {
                catalog.GetCollection<BsonDocument>("registered_instances").Insert(new BsonDocument
                    { ["_id"] = instance, ["LibraryId"] = library, ["Role"] = "Desktop", ["Status"] = "Active" });
            }
            using var certificate = LoopbackHttpsFixture.CreateCertificate();
            var certPath = Path.Combine(root.FullName, "fixture.cer");
            await File.WriteAllBytesAsync(certPath, certificate.Export(X509ContentType.Cert), token);
            var credential = new NativeHostCredential(library, instance);
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(listener => listener.Listen(IPAddress.Loopback, 0,
                endpoint => endpoint.UseHttps(certificate)));
            var beet = Environment.GetEnvironmentVariable("BEETSMAN_TEST_BEETS") ?? "/usr/bin/beet";
            Assert.True(File.Exists(beet), "The release gate must supply an existing beets executable.");
            var options = new LibraryHostOptions(library, hostDatabase, music, Path.Combine(root.FullName, "stage"),
                Path.Combine(root.FullName, "work"), [], Beets: new(beet, Path.Combine(root.FullName, "beets.db"),
                    ConfigurationPath: Path.Combine(root.FullName, "beets.yaml")));
            await using var host = LibraryHostStartup.Build(builder, options, credential, credential, credential);
            await host.StartAsync(token);
            var storage = JsonBootstrapFile.ResolveDefaults(profile.FullName, music);
            var profileDirectory = Path.GetDirectoryName(storage.SettingsPath)!;
            Directory.CreateDirectory(profileDirectory);
            var registered = new DesktopHostProfile(new Uri(host.Urls.Single()), library, instance, "beets-test/native-settings", []);
            await File.WriteAllTextAsync(Path.Combine(profileDirectory, DesktopHostProfile.FileName),
                JsonSerializer.Serialize(registered, new JsonSerializerOptions(JsonSerializerDefaults.Web)), token);
            var evidence = Environment.GetEnvironmentVariable(RemoteControlTestApp.FramesDirectoryVariable);
            await RunDesktopAsync(root, profile, "operator", async remote =>
            {
                await remote.Click("SCR01.C01");
                await remote.OpenAppearance();
                var pages = await remote.VerifySettingsRoutes(evidence, connectedOperator: true);
                await remote.Click("Settings.Back");
                await remote.VerifySettingsInteractions(evidence, connectedOperator: true);
                if (evidence is not null)
                {
                    using var fixture = File.OpenRead(typeof(NativeFixture.Program).Assembly.Location);
                    using var desktop = File.OpenRead(typeof(DesktopStartup).Assembly.Location);
                    var receipt = new
                    {
                        SettingsPages = pages,
                        Platform = OperatingSystem.IsWindows() ? "win32" : "x11",
                        Display = Environment.GetEnvironmentVariable("DISPLAY"),
                        FixtureSha256 = Convert.ToHexString(SHA256.HashData(fixture)),
                        DesktopSha256 = Convert.ToHexString(SHA256.HashData(desktop))
                    };
                    await File.WriteAllTextAsync(Path.Combine(evidence, "settings-fluent-connected-native.json"),
                        JsonSerializer.Serialize(receipt), token);
                }
            }, token, new(certPath, credential.TokenValue));
        }
        finally { await DeleteFixtureAsync(root); }
    }

    /// <summary>Removes the isolated fixture after the native desktop has exited.</summary>
    /// <remarks>2026-11-28: Allow transient Windows locks on the closed LiteDB log to clear before failing the cleanup.</remarks>
    private static async Task DeleteFixtureAsync(DirectoryInfo root)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                root.Delete(recursive: true);
                return;
            }
            catch (IOException) when (OperatingSystem.IsWindows() && elapsed.Elapsed < TimeSpan.FromSeconds(5))
            {
                await Task.Delay(100);
            }
        }
    }

    /// <summary>Runs the isolated native fixture until the action-only verification closes its window.</summary>
    /// <remarks>2026-12-03: Wait for the fixture to close its port file before reading it for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    private static async Task RunDesktopAsync(DirectoryInfo root, DirectoryInfo profile, string name,
        Func<RemoteWindow, Task> run, CancellationToken token, NativeHostConnection? connection = null, bool withMetadataSources = false)
    {
        var control = root.CreateSubdirectory(name).FullName;
        var tests = typeof(NativeWhitespaceScreenTests).Assembly.Location;
        var start = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardError = true, RedirectStandardOutput = true
        };
        if (withMetadataSources)
            start.Environment["BEETSMAN_TEST_METADATA_SETTINGS"] = "1";
        string[] arguments = ["exec", "--runtimeconfig", Path.ChangeExtension(tests, ".runtimeconfig.json"),
            "--depsfile", Path.ChangeExtension(tests, ".deps.json"), typeof(NativeFixture.Program).Assembly.Location, profile.FullName, control];
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        if (connection is not null)
            start.ArgumentList.Add(connection.CertificatePath);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("The native fixture process did not start.");
        var errors = process.StandardError.ReadToEndAsync(token);
        var output = process.StandardOutput.ReadToEndAsync(token);
        try
        {
            var auth = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            await process.StandardInput.WriteLineAsync(auth);
            if (connection is not null)
                await process.StandardInput.WriteLineAsync(connection.BearerToken);
            process.StandardInput.Close();
            var portFile = Path.Combine(control, "port");
            var portReady = Path.Combine(control, "port-ready");
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
            startup.CancelAfter(TimeSpan.FromSeconds(30));
            while (!File.Exists(portReady))
            {
                if (process.HasExited)
                    throw new InvalidOperationException($"Native fixture exit {process.ExitCode}: {await errors}\n{await output}");
                await Task.Delay(50, startup.Token);
            }
            var endpoint = await File.ReadAllTextAsync(portFile, startup.Token);
            if (!ushort.TryParse(endpoint, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port == 0)
                throw new InvalidDataException("The ready native fixture published an invalid Remote Control port.");
            using (var channel = GrpcChannel.ForAddress(new UriBuilder("http", "127.0.0.1", port).Uri,
                new GrpcChannelOptions { MaxReceiveMessageSize = 16 * 1024 * 1024 }))
                await run(new(new RemoteControl.RemoteControlClient(channel), new Metadata { { "authorization", $"Bearer {auth}" } }, control, token));
            await File.WriteAllTextAsync(Path.Combine(control, "close"), "", token);
            await process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(15), token);
            Assert.True(process.ExitCode == 0, $"Native fixture exit {process.ExitCode}: {await errors}");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    private sealed record SettingsViewport(int Width, int Height, bool Compact, WhitespaceAssertions.TargetBounds ResumeSwitch);
    private sealed record NativeSettingsPage(int Width, int Height, string Category, SettingsContract.Observation Observation);
    private sealed record NativeHostConnection(string CertificatePath, string BearerToken);

    /// <summary>Authenticates only the disposable native fixture's registered operator.</summary>
    private sealed class NativeHostCredential(Guid library, Guid instance) : IHostAccessTokenVerifier,
        IRegisteredSyncthingTokenProvider, IHostSenderTokenProvider
    {
        internal string TokenValue { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

        public ValueTask<AuthenticatedHostInstance?> VerifyAsync(string bearerToken, CancellationToken cancellationToken) =>
            ValueTask.FromResult<AuthenticatedHostInstance?>(string.Equals(bearerToken, TokenValue, StringComparison.Ordinal)
                ? new(library, instance, CanManageRegistrations: true) : null);

        ValueTask<string?> IRegisteredSyncthingTokenProvider.GetTokenAsync(Guid libraryId, Guid deviceId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<string?>(null);

        ValueTask<string?> IHostSenderTokenProvider.GetTokenAsync(Guid libraryId, string deviceId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<string?>(null);
    }

    /// <summary>Drives visible, enabled native controls and observes their layout through RemoteControl.</summary>
    private sealed class RemoteWindow(RemoteControl.RemoteControlClient client, Metadata headers, string control, CancellationToken token)
    {
        /// <summary>Allows an ordinary control to settle after the fixture connects.</summary>
        private static readonly TimeSpan ControlDeadline = TimeSpan.FromSeconds(15);
        /// <summary>Allows the launch and provisioning surfaces to finish within the native startup budget.</summary>
        private static readonly TimeSpan StartupDeadline = TimeSpan.FromSeconds(30);
        private int captureSequence;

        /// <summary>Waits for the identified control and records the visible navigation when it cannot be reached.</summary>
        /// <param name="id">The target automation ID.</param>
        /// <param name="enabled">The required enabled state, if applicable.</param>
        /// <param name="observed">An optional additional condition on the visible control.</param>
        /// <param name="waitForStartup">Whether to use the startup budget when a launch or provisioning surface is visible.</param>
        /// <returns>The matching visible node with the requested state.</returns>
        /// <remarks>2026-12-27: Distinguish the current startup and workspace surfaces in failures under TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
        internal async Task<TreeNode> Find(string id, bool? enabled = null, Func<TreeNode, bool>? observed = null,
            bool waitForStartup = false)
        {
            var timeout = Stopwatch.StartNew();
            var deadline = ControlDeadline;
            TreeSnapshot? last = null;
            while (timeout.Elapsed < deadline)
            {
                last = await Snapshot();
                if (waitForStartup && last.Nodes.Any(node => (node.AutomationId is "Startup.Working" or "Startup.Splash") && IsVisible(node)))
                    deadline = StartupDeadline;
                var result = last.Nodes.SingleOrDefault(node => node.AutomationId == id && IsVisible(node) &&
                    node.Bounds.Width > 0 && node.Bounds.Height > 0 &&
                    (enabled is null || IsEnabled(node) == enabled) && (observed?.Invoke(node) ?? true));
                if (result is not null)
                    return result;
                await Task.Delay(50, token);
            }
            var related = last?.Nodes.Where(node => node.AutomationId == id || node.AutomationId == "Settings.Status" ||
                node.AutomationId == Apply || node.AutomationId == Picker)
                .Select(node => $"{node.AutomationId} visible={IsVisible(node)} enabled={IsEnabled(node)} x={node.AbsoluteBounds.X}");
            var visible = last?.Nodes.Where(node => IsVisible(node) && !string.IsNullOrEmpty(node.AutomationId))
                .Select(node => node.AutomationId).Distinct(StringComparer.Ordinal).Take(40);
            throw new InvalidOperationException($"The native control '{id}' did not reach its expected state. " +
                $"Related nodes [{string.Join(", ", related ?? [])}]. Visible automation IDs [{string.Join(", ", visible ?? [])}].");
        }

        // The protocol's IsEnabled exposes the styled value. A disabled Toolkit command only changes Avalonia's effective value.
        internal static bool IsEnabled(TreeNode node) =>
            node.Properties.FirstOrDefault(property => property.Name == "IsEffectivelyEnabled")?.Value == bool.TrueString;

        private static bool IsVisible(TreeNode node) =>
            node.Properties.FirstOrDefault(property => property.Name == "IsEffectivelyVisible")?.Value == bool.TrueString;

        internal async Task Resize(int width, int height)
        {
            const string id = "NativeFixture.Window";
            var window = await Find(id);
            foreach (var (property, value) in new[] { ("Width", width), ("Height", height) })
            {
                var response = await client.SetPropertyAsync(new SetPropertyRequest
                {
                    NodeId = window.Id, PropertyName = property, Value = value.ToString(CultureInfo.InvariantCulture)
                }, headers, DateTime.UtcNow.AddSeconds(10), token);
                Assert.True(response.Succeeded, response.Message);
            }
            await Find(id, observed: node => Math.Abs(node.Bounds.Width - width) < 0.5 && Math.Abs(node.Bounds.Height - height) < 0.5);
        }

        internal async Task ExpectCategoryNavigation(bool compact)
        {
            var expected = compact ? "Settings.Categories" : "Settings.Playback";
            var hidden = compact ? "Settings.Playback" : "Settings.Categories";
            await Find(expected, enabled: true);
            var tree = await Snapshot();
            Assert.False(tree.Nodes.Any(node => node.AutomationId == hidden && IsVisible(node)), $"'{hidden}' is visible at this window width.");
        }

        /// <summary>Enters Appearance after the native workspace is reachable.</summary>
        /// <remarks>2026-12-27: Allow the observed first-run work to finish within the native startup budget for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
        internal async Task OpenAppearance()
        {
            await Click("Workspace.Settings", waitForStartup: true);
            await Find("Settings.Back", enabled: true);
            var tree = await Snapshot();
            if (!tree.Nodes.Any(node => node.AutomationId == "Settings.Appearance" && IsVisible(node)) &&
                tree.Nodes.Any(node => node.AutomationId == "Settings.Categories" && IsVisible(node)))
                await Click("Settings.Categories");
            await Click("Settings.Appearance");
            await Find(Picker, enabled: true);
        }

        /// <summary>Runs the shared layout observations in the native standalone window using RemoteControl actions.</summary>
        /// <remarks>2026-11-28: Verify every category and both themes for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
        internal async Task<IReadOnlyList<NativeSettingsPage>> VerifySettingsRoutes(string? evidence, bool connectedOperator = false)
        {
            var pages = new List<NativeSettingsPage>();
            foreach (var dark in new[] { true, false })
            {
                await Resize(1280, 800);
                await Click("Settings.Appearance");
                await SetSelection("Settings.Appearance.Theme", dark ? 1 : 0);
                await Click("SCR28.C01");
                var theme = dark ? "Dark" : "Light";
                await Find("NativeFixture.Window", observed: node => string.Equals(node.AutomationName, theme, StringComparison.Ordinal));
                foreach (var (width, height) in new[] { (700, 480), (1007, 680), (1008, 680), (1280, 800) })
                {
                    await Resize(width, height);
                    foreach (var route in SettingsContract.Routes)
                    {
                        var before = await Snapshot();
                        var toggle = before.Nodes.Any(node => node.AutomationId is "Settings.Categories" && IsVisible(node));
                        if (toggle && MenuOrder(before).Length == 0)
                            await Click("Settings.Categories");
                        var order = MenuOrder(await Snapshot());
                        await Click(route.AutomationId);
                        var after = await ObserveCategory(route, width, connectedOperator);
                        var focused = Assert.Single(after.Nodes, node => node.IsFocused);
                        var control = Assert.Single(after.Nodes, node => node.AutomationId == route.PrimaryControl && IsVisible(node));
                        var window = Assert.Single(after.Nodes, node => node.AutomationId is "NativeFixture.Window");
                        var observed = new SettingsContract.Observation(order, toggle, MenuOrder(after).Length > 0,
                            Heading(focused), focused.IsFocused, window.AutomationName is "Dark", IsEnabled(control),
                            control.Bounds.Width, VisibleBounds(after, control, horizontalOnly: true).Width);
                        SettingsContract.Verify(width, route, dark, connectedOperator, observed);
                        pages.Add(new(width, height, route.Category, observed));
                        if (width is 700 or 1280)
                            await Capture(evidence, $"fluent-{(connectedOperator ? "operator-" : "")}{route.Category.ToLowerInvariant()}-{theme.ToLowerInvariant()}-{width}");
                    }
                }
            }
            return pages;
        }

        private async Task<TreeSnapshot> ObserveCategory(SettingsContract.Route route, int width, bool connectedOperator)
        {
            var timeout = Stopwatch.StartNew();
            var heading = route.PageHeading ?? route.Category;
            while (timeout.Elapsed < TimeSpan.FromSeconds(15))
            {
                var snapshot = await Snapshot();
                if ((MenuOrder(snapshot).Length > 0) == (width >= 1008) &&
                    snapshot.Nodes.Any(node => node.IsFocused && Heading(node) == heading) &&
                    snapshot.Nodes.Any(node => node.AutomationId == route.PrimaryControl &&
                        IsVisible(node) && node.Bounds.Width > 0 &&
                        (!connectedOperator || route.Category is not "Library" || IsEnabled(node))))
                    return snapshot;
                await Task.Delay(50, token);
            }
            throw new InvalidOperationException($"The native {route.Category} Settings page did not settle at {width} logical pixels.");
        }

        /// <summary>Runs the shared test inside the native process and verifies that every responsive state was observed.</summary>
        /// <remarks>2026-11-28: Preserve actual minimum-sized states and the native binary identity for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
        /// <remarks>2026-11-28: Include the actionable last native observations when the contract rejects a state.</remarks>
        /// <remarks>2026-11-28: Write the mode before publishing the start marker so the Windows fixture reads a closed file.</remarks>
        internal async Task VerifySettingsInteractions(string? evidence, bool connectedOperator)
        {
            await Find("Workspace.Settings", enabled: true);
            FluentSettingsLayoutScreenTests.CreateArchives(new DirectoryInfo(control));
            await File.WriteAllTextAsync(Path.Combine(control, "settings-mode.txt"), connectedOperator.ToString(), token);
            await File.WriteAllTextAsync(Path.Combine(control, "verify-settings"), string.Empty, token);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromMinutes(8));
            while (!File.Exists(Path.Combine(control, "settings-verified")))
                await Task.Delay(100, limit.Token);
            var observationsPath = Path.Combine(control, "settings-observations.txt");
            var rows = await File.ReadAllLinesAsync(observationsPath, token);
            var scope = connectedOperator ? "operator" : "standalone";
            if (evidence is not null)
            {
                Directory.CreateDirectory(evidence);
                File.Copy(observationsPath, Path.Combine(evidence, $"settings-interactions-{scope}-observations.txt"));
            }
            var error = Path.Combine(control, "settings-error.txt");
            if (File.Exists(error))
                Assert.Fail((await File.ReadAllTextAsync(error, token)) + Environment.NewLine +
                    string.Join(Environment.NewLine, rows.TakeLast(8)));
            Assert.Equal(56, rows.Count(line => line.Contains("expected dark=", StringComparison.Ordinal)));
            Assert.Equal(8, rows.Count(line => line.StartsWith("Appearance interactions at ", StringComparison.Ordinal)));
            Assert.Equal(24, rows.Count(line => line.StartsWith("Table interactions for ", StringComparison.Ordinal)));
            foreach (var (width, height) in new[] { (700, 480), (1007, 680), (1008, 680), (1280, 800) })
            {
                foreach (var theme in new[] { "Light", "Dark" })
                {
                    var appearancePrefix = $"Appearance interactions at {width} × {height}, theme {theme}:";
                    if (rows.Count(line => line.StartsWith(appearancePrefix, StringComparison.Ordinal)) != 1)
                        Assert.Fail($"Expected one observation matching '{appearancePrefix}'.{Environment.NewLine}" +
                            string.Join(Environment.NewLine, rows.Where(line => line.StartsWith("Appearance interactions at ", StringComparison.Ordinal))));
                    foreach (var category in new[] { "Shortcuts", "Plugins", "Diagnostics" })
                        Assert.Contains($"Table interactions for {category} at {width} × {height}, theme {theme}.", rows);
                }
            }
            var frames = Directory.GetFiles(control, "interaction-*.png");
            Assert.Equal(10, frames.Length);
            Assert.All(frames, path => Assert.True(new FileInfo(path).Length > 0));
            if (evidence is null)
                return;

            var captured = frames.Order(StringComparer.Ordinal).Select(path =>
            {
                var name = $"settings-interactions-{scope}-{Path.GetFileName(path)}";
                File.Copy(path, Path.Combine(evidence, name));
                using var sample = File.OpenRead(path);
                return new { File = name, Sha256 = Convert.ToHexString(SHA256.HashData(sample)) };
            }).ToArray();
            using var fixture = File.OpenRead(typeof(NativeFixture.Program).Assembly.Location);
            using var desktop = File.OpenRead(typeof(DesktopStartup).Assembly.Location);
            var result = new
            {
                Scope = scope,
                Platform = OperatingSystem.IsWindows() ? "win32" : "x11",
                Display = Environment.GetEnvironmentVariable("DISPLAY"),
                FixtureSha256 = Convert.ToHexString(SHA256.HashData(fixture)),
                DesktopSha256 = Convert.ToHexString(SHA256.HashData(desktop)),
                Observations = rows,
                Captures = captured
            };
            await File.WriteAllTextAsync(Path.Combine(evidence, $"settings-interactions-{scope}.json"), JsonSerializer.Serialize(result), token);
        }

        /// <summary>Reads the current native visual tree with one bounded retry after an RPC deadline.</summary>
        /// <remarks>2026-12-03: Allow a second read when a resize delays the native snapshot for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
        private Task<TreeSnapshot> Snapshot() => FluentSettingsInteractionDriver.ReadSnapshotAsync(client, headers, token);

        private static string[] MenuOrder(TreeSnapshot tree) =>
            [.. tree.Nodes.Where(node => IsVisible(node) &&
                node.AutomationId.StartsWith("Settings.", StringComparison.Ordinal) &&
                node.AutomationId.AsSpan("Settings.".Length).IndexOf('.') < 0 &&
                node.AutomationId is not ("Settings.Navigation" or "Settings.Categories" or "Settings.Workspace" or
                    "Settings.Back" or "Settings.Heading" or "Settings.Status")).Select(node => node.AutomationId)];

        private static string Heading(TreeNode node) =>
            node.Properties.FirstOrDefault(property => property.Name is "Text")?.Value ?? node.AutomationName;

        /// <summary>Invokes one visible and enabled control after the expected surface is ready.</summary>
        /// <param name="id">The target automation ID.</param>
        /// <param name="waitForStartup">Whether to allow the observed startup surface to finish first.</param>
        /// <remarks>2026-12-27: Keep ordinary control deadlines separate from startup for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
        internal async Task Click(string id, bool waitForStartup = false)
        {
            var node = await Find(id, enabled: true, waitForStartup: waitForStartup);
            var response = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, DateTime.UtcNow.AddSeconds(10), token);
            Assert.True(response.Succeeded, response.Message);
        }

        internal Task Select(int index) => SetSelection(Picker, index);

        private async Task SetSelection(string id, int index)
        {
            var node = await Find(id, enabled: true);
            var response = await client.SetPropertyAsync(new SetPropertyRequest
            {
                NodeId = node.Id, PropertyName = "SelectedIndex", Value = index.ToString(CultureInfo.InvariantCulture)
            }, headers, DateTime.UtcNow.AddSeconds(10), token);
            Assert.True(response.Succeeded, response.Message);
        }

        internal async Task<double> Margin(double? previous = null) =>
            (await Find("Settings.Back", observed: node => node.AbsoluteBounds.X != previous)).AbsoluteBounds.X;

        /// <summary>Measures both Appearance hit areas on one native workspace state.</summary>
        /// <remarks>2026-11-28: Record the effective rectangles for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
        internal async Task<WhitespaceAssertions.AppearanceTargets> AppearanceTargets(string state) =>
            new(state, await Geometry(Picker), await Geometry(Apply));

        /// <summary>Measures the visible rectangle within the native window and each clipping visual ancestor.</summary>
        /// <remarks>2026-11-28: Observe native clipping and focus for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
        internal async Task<WhitespaceAssertions.TargetBounds> Geometry(string id, bool requireFocus = false)
        {
            var node = await Find(id, observed: item => !requireFocus || item.IsFocused);
            var tree = await Snapshot();
            var visible = VisibleBounds(tree, node);
            return new(node.Bounds.Width, node.Bounds.Height, visible.Width, visible.Height, node.IsFocused);
        }

        private static Rect VisibleBounds(TreeSnapshot tree, TreeNode node, bool horizontalOnly = false)
        {
            var parents = tree.Nodes.ToDictionary(item => item.Id);
            var target = parents[node.Id];
            var visible = Absolute(target);
            var parent = target;
            while (parents.TryGetValue(parent.ParentId, out var ancestor))
            {
                if (string.IsNullOrEmpty(ancestor.ParentId) || ancestor.Properties.Any(property =>
                    property.Name == "ClipToBounds" && property.Value == bool.TrueString))
                    visible = visible.Intersect(Absolute(ancestor));
                parent = ancestor;
            }
            return visible;

            Rect Absolute(TreeNode item) => horizontalOnly
                ? new(item.AbsoluteBounds.X, 0, item.AbsoluteBounds.Width, 1)
                : new(item.AbsoluteBounds.X, item.AbsoluteBounds.Y, item.AbsoluteBounds.Width, item.AbsoluteBounds.Height);
        }

        internal async Task Capture(string? directory, string state)
        {
            if (directory is null)
                return;
            Directory.CreateDirectory(directory);
            var sequence = ++captureSequence;
            using var capture = CancellationTokenSource.CreateLinkedTokenSource(token);
            capture.CancelAfter(TimeSpan.FromSeconds(10));
            await File.WriteAllTextAsync(Path.Combine(control, $"capture-{sequence}"), "", capture.Token);
            while (!File.Exists(Path.Combine(control, $"captured-{sequence}")))
                await Task.Delay(50, capture.Token);
            var frame = Path.Combine(control, $"frame-{sequence}.png");
            Assert.True(new FileInfo(frame).Length > 0);
            File.Copy(frame, Path.Combine(directory, $"settings-whitespace-native-{state}.png"));
        }
    }
}
