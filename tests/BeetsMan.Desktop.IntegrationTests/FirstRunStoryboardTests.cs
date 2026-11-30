using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Grpc.Core;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Connects the approved first-run choices to the active catalog and diagnostics after restart.</summary>
/// <remarks>2026-11-27: Verify STB01 for TEST-CONFIG-002 and FR-CONFIG-001#ac-defaults, ac-overrides, ac-repair and ac-logs.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class FirstRunStoryboardTests
{
    private const string PrivateValue = "fixture-private-config-value";
    private static readonly Guid Cache = Guid.Parse("c3110000-0000-0000-0000-000000000001");
    private static readonly Guid Opened = Guid.Parse("c3110000-0000-0000-0000-000000000002");
    private static readonly Guid Reopened = Guid.Parse("c3110000-0000-0000-0000-000000000003");

    /// <summary>Checks the event caption at its measured boundary and rejects a clipped caption.</summary>
    /// <remarks>2026-11-27: Prove the STB01 Diagnostics caption width assertion for FR-CONFIG-001#ac-logs.</remarks>
    [Theory]
    [InlineData(156, 121, false)]
    [InlineData(121, 121, false)]
    [InlineData(116, 121, true)]
    public void EventCaptionWidthMatchesTheRenderedText(double available, double measured, bool clipped)
    {
        void Check() => AssertCaptionWidth(available, measured);
        if (clipped)
            Assert.Contains("event caption", Assert.ThrowsAny<XunitException>(Check).Message, StringComparison.Ordinal);
        else
            Check();
    }

    /// <summary>Checks the independent first-run observations and rejects a wrong result at each boundary.</summary>
    /// <remarks>2026-11-27: Prove the visible settings and event assertions before connecting the STB01 desktop lifecycle for TEST-CONFIG-002.</remarks>
    [Theory]
    [InlineData(false, null, null)]
    [InlineData(true, null, null)]
    [InlineData(false, "wrong offered settings", "show the offered")]
    [InlineData(true, "writes before approval", "wait for approval")]
    [InlineData(true, "creates both catalogs", "create only")]
    [InlineData(false, "stale root after restart", "show the new Music Root")]
    [InlineData(false, "cache replaced", "reopen the original catalog")]
    [InlineData(false, "wrong event correlation", "share the startup correlation")]
    [InlineData(false, "shared event correlation", "record a new startup attempt")]
    [InlineData(false, "raw diagnostic values", "keep private configuration values out")]
    public void FirstRunObservationsRejectIncorrectOutcomes(bool custom, string? defect, string? rejected)
    {
        var folder = Path.Combine(Path.GetTempPath(), "beets-first-run-observations");
        var defaults = new Paths(Path.Combine(folder, "appsettings.json"), Path.Combine(folder, "data", "catalog.db"), Path.Combine(folder, "Music"));
        var expected = custom ? defaults with { Database = Path.Combine(folder, "Custom", "catalog.db"), Music = Path.Combine(folder, "Records") } : defaults;
        var afterRestart = expected with { Music = Path.Combine(folder, "Renamed records") };

        var activated = new DiagnosticsSnapshot(expected, Cache, "1002", "1003", Opened, Opened, "Cache opened · Event 1003");
        var restarted = new DiagnosticsSnapshot(afterRestart, Cache, "1004", "1003", Reopened, Reopened, "Cache opened · Event 1003");
        var observed = new FirstRunObservation(defaults, false, true, !custom,
            custom ? expected.Database : null, custom, activated, restarted);
        observed = defect switch
        {
            "wrong offered settings" => observed with { Shown = expected with { Music = afterRestart.Music } },
            "writes before approval" => observed with { StorageBeforeApproval = true },
            "creates both catalogs" => observed with { DefaultDatabaseExistsAfter = true },
            "stale root after restart" => observed with { Restarted = restarted with { Resolved = expected } },
            "cache replaced" => observed with { Restarted = restarted with { CacheId = Guid.Empty } },
            "wrong event correlation" => observed with { Restarted = restarted with { CacheCorrelation = Opened } },
            "shared event correlation" => observed with { Restarted = restarted with { SettingsCorrelation = Opened, CacheCorrelation = Opened } },
            "raw diagnostic values" => observed with { Restarted = restarted with { DiagnosticText = PrivateValue } },
            _ => observed
        };
        void Verify() => AssertStoryboard(defaults, expected, afterRestart, observed, custom);
        if (rejected is null)
            Verify();
        else
            Assert.Contains(rejected, Assert.ThrowsAny<XunitException>(Verify).Message, StringComparison.Ordinal);
    }

    /// <summary>Drives both approved first-run choices through the normal window and reads Diagnostics after a fresh launch.</summary>
    /// <remarks>2026-11-27: Bind STB01 using actual storage and startup events for TEST-CONFIG-002. No OS pointer or keyboard input is used.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Integration")]
    public async Task FirstRunChoiceReachesDiagnosticsAndReopensTheCatalog(bool custom)
    {
        var token = TestContext.Current.CancellationToken;
        var headless = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await headless.Dispatch<bool>(async () =>
        {
            var folder = Directory.CreateTempSubdirectory("beets-first-run-");
            try { await VerifyDesktopAsync(folder, custom, token); }
            finally { folder.Delete(recursive: true); }
            return true;
        }, token);
    }

    /// <summary>Opens the production setup, approves storage, and relaunches with a changed local Music Root.</summary>
    /// <remarks>2026-11-27: Use a disposable profile and a distinct subsequent startup for FR-CONFIG-001#ac-overrides.</remarks>
    private static async Task VerifyDesktopAsync(DirectoryInfo folder, bool custom, CancellationToken token)
    {
        var defaults = JsonBootstrapFile.ResolveDefaults(folder.FullName, folder.CreateSubdirectory("Music").FullName);
        var offered = new Paths(defaults.SettingsPath, defaults.DatabasePath, defaults.MusicRoot);
        var accepted = custom ? offered with
        {
            Database = Path.Combine(folder.FullName, "custom", "catalog.db"), Music = folder.CreateSubdirectory("Records").FullName
        } : offered;
        var restart = accepted with { Music = folder.CreateSubdirectory("Renamed records").FullName };
        var library = Guid.NewGuid();
        var origin = Guid.NewGuid();
        DesktopStartup CreateStartup() => new(defaults, [], library, origin,
            _ => new PluginWorkerIntegrationTests.TestPlaybackOutput(), presentationScheduler: new AvaloniaUiScheduler());
        static DesktopWindow CreateWindow(DesktopStartup startup) => new(startup, DesktopApp.CreateWorkspace)
        {
            Width = 1120, Height = 860
        };
        bool StorageExists() => File.Exists(offered.Configuration) || File.Exists(offered.Database) || File.Exists(accepted.Database);
        Paths? shown = null;
        string? approvalPath = null;
        var hadStorageBeforeApproval = false;
        var approvalRequired = false;
        DiagnosticsSnapshot? first = null;
        DiagnosticsSnapshot? second = null;

        await using (var startup = CreateStartup())
        {
            var window = CreateWindow(startup);
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                await window.StartupReady.WaitAsync(token);
                var setup = startup.Setup!.Configuration;
                Assert.Equal(BootstrapStatus.FirstRun, setup.State?.Status);
                shown = new Paths(Field(window, "Startup.SettingsPath"), Field(window, "Startup.DatabasePath"), Field(window, "Startup.MusicRoot"));
                hadStorageBeforeApproval = StorageExists();
                if (custom)
                {
                    await ClickAsync(client, headers, deadline, "SCR01.C02", token);
                    await setup.EditLocationsCommand.ExecutionTask!.WaitAsync(token);
                    Find<TextBox>(window, "Startup.DatabasePath").Text = accepted.Database;
                    Find<TextBox>(window, "Startup.MusicRoot").Text = accepted.Music;
                    await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
                    await ClickAsync(client, headers, deadline, "Startup.ApplyLocations", token);
                    await setup.ApplyLocationsCommand.ExecutionTask!.WaitAsync(token);
                    Assert.Equal(BootstrapStatus.CreationApprovalRequired, setup.State?.Status);
                    hadStorageBeforeApproval |= StorageExists();
                    approvalPath = setup.State?.CreationProposal?.DatabasePath;
                    approvalRequired = !Find<Button>(window, "Startup.ApplyLocations").IsEffectivelyEnabled;
                    RemoteControlIntegrationTests.CaptureEvidence(window, "stb01-05-custom-locations.png");
                    Find<CheckBox>(window, "Startup.CreateDatabase").IsChecked = true;
                    Assert.Equal(setup.State?.CreationProposal, setup.DatabaseApproval);
                    RemoteControlIntegrationTests.CaptureEvidence(window, "stb01-06-custom-database-approved.png");
                    await ClickAsync(client, headers, deadline, "Startup.ApplyLocations", token);
                    await setup.ApplyLocationsCommand.ExecutionTask!.WaitAsync(token);
                }
                else
                {
                    RemoteControlIntegrationTests.CaptureEvidence(window, "stb01-01-first-run.png");
                    await ClickAsync(client, headers, deadline, "SCR01.C01", token);
                    await setup.UseDefaultsCommand.ExecutionTask!.WaitAsync(token);
                }

                Assert.Equal(BootstrapStatus.Ready, setup.State?.Status);
                first = await InspectDiagnosticsAsync(startup, window, client, headers, deadline, "1002", token);
                RemoteControlIntegrationTests.CaptureEvidence(window, custom ? "stb01-07-custom-locations-applied.png" : "stb01-03-default-settings-applied.png");
            }, token);
        }

        Assert.True(File.Exists(offered.Configuration));
        var json = JsonNode.Parse(await File.ReadAllTextAsync(offered.Configuration, token))!.AsObject();
        Assert.Equal(accepted.Database, json["Storage"]!["LiteDbPath"]!.GetValue<string>());
        Assert.Equal(accepted.Music, json["Library"]!["LocalMusicRoot"]!.GetValue<string>());
        json["Library"]!["LocalMusicRoot"] = restart.Music;
        json["PrivateExtension"] = PrivateValue;
        await File.WriteAllTextAsync(offered.Configuration, json.ToJsonString(), token);

        await using (var startup = CreateStartup())
        {
            var window = CreateWindow(startup);
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                await window.StartupReady.WaitAsync(token);
                Assert.IsType<LibraryView>(window.Content);
                second = await InspectDiagnosticsAsync(startup, window, client, headers, deadline, "1004", token);
                if (!custom)
                    RemoteControlIntegrationTests.CaptureEvidence(window, "stb01-04-music-root-after-restart.png");
            }, token);
        }
        AssertStoryboard(offered, accepted, restart, new(Assert.IsType<Paths>(shown), hadStorageBeforeApproval,
            File.Exists(accepted.Database), File.Exists(offered.Database), approvalPath, approvalRequired,
            Assert.IsType<DiagnosticsSnapshot>(first), Assert.IsType<DiagnosticsSnapshot>(second)), custom);
    }

    /// <summary>Reads the real Diagnostics controls and rendered detail text for the startup events.</summary>
    /// <remarks>2026-11-27: Open Diagnostics from the normal Settings controls for FR-CONFIG-001#ac-logs.</remarks>
    private static async Task<DiagnosticsSnapshot> InspectDiagnosticsAsync(DesktopStartup startup, Window window,
        RemoteControl.RemoteControlClient client, Metadata headers, DateTime deadline, string settingsCode, CancellationToken token)
    {
        var workspace = Assert.IsType<DesktopStartupState>(startup.ActiveWorkspace);
        var models = Assert.IsType<DesktopPresentation>(workspace.Presentation);
        await ClickAsync(client, headers, deadline, "Workspace.Settings", token);
        await models.Shell.NavigateCommand.ExecutionTask!.WaitAsync(token);
        await ClickAsync(client, headers, deadline, "Settings.Diagnostics", token);
        await models.Shell.NavigateCommand.ExecutionTask!.WaitAsync(token);
        await models.Diagnostics.LoadCommand.ExecutionTask!.WaitAsync(token);
        await models.Diagnostics.LoadResolvedSettingsCommand.ExecutionTask!.WaitAsync(token);
        window.UpdateLayout();

        var events = Find<DataGrid>(window, "Diagnostics.Events");
        var rows = events.ItemsSource!.Cast<DiagnosticEntry>().ToArray();
        var settings = Assert.Single(rows, entry => entry.Code == settingsCode);
        var cache = Assert.Single(rows, entry => entry.Code == "1003");
        var caption = settingsCode == "1004" ? "Settings reloaded" : "Settings resolved";
        var captionCell = Assert.Single(events.GetVisualDescendants().OfType<TextBlock>(),
            control => control.IsEffectivelyVisible && control.Text == caption);
        var unconstrained = new TextBlock
        {
            Text = caption, FontFamily = captionCell.FontFamily, FontSize = captionCell.FontSize,
            FontStyle = captionCell.FontStyle, FontWeight = captionCell.FontWeight
        };
        unconstrained.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        AssertCaptionWidth(captionCell.Bounds.Width, unconstrained.DesiredSize.Width);
        events.SelectedItem = cache;
        var detail = Find<TextBlock>(window, "Diagnostics.EventDetails").Text;
        Assert.Contains("Cache opened · Event 1003", detail, StringComparison.Ordinal);
        Assert.Contains(Assert.IsType<Guid>(cache.CorrelationId).ToString(), detail, StringComparison.Ordinal);
        var paths = new Paths(Value("Diagnostics.ConfigurationFile"), Value("Diagnostics.Database"), Value("Diagnostics.MusicRoot"));
        var text = string.Join(Environment.NewLine, window.GetVisualDescendants().OfType<TextBlock>()
            .Where(control => control.IsEffectivelyVisible).Select(control => control.Text));
        return new(paths, Assert.IsType<Guid>(workspace.PlaybackSessionId), settings.Code, cache.Code, settings.CorrelationId,
            cache.CorrelationId, text);

        string Value(string id) => Assert.IsType<string>(Find<TextBlock>(window, id).Text);
    }

    /// <summary>Invokes the visible test action through the action-only RemoteControl API.</summary>
    /// <remarks>2026-11-27: Use the UI entry point specified by STB01 for TEST-CONFIG-002.</remarks>
    private static async Task ClickAsync(RemoteControl.RemoteControlClient client, Metadata headers, DateTime deadline, string id,
        CancellationToken token)
    {
        var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
        var node = Assert.Single(tree.Nodes, node => node.AutomationId == id && node.IsVisible && node.IsEnabled);
        var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
        Assert.True(result.Succeeded, result.Message);
    }

    private static T Find<T>(Window window, string id) where T : Control
    {
        window.UpdateLayout();
        var controls = window.GetVisualDescendants().OfType<T>().Where(control => control.IsEffectivelyVisible
            && AutomationProperties.GetAutomationId(control) == id);
        return Assert.Single(controls);
    }

    private static string Field(Window window, string id) => Assert.IsType<string>(Find<TextBox>(window, id).Text);

    /// <summary>Checks that the actual content area can show a complete diagnostic caption.</summary>
    /// <remarks>2026-11-27: Show the settings reload label in STB01 for FR-CONFIG-001#ac-logs.</remarks>
    private static void AssertCaptionWidth(double available, double measured) =>
        Assert.True(available >= measured, $"The event caption needs {measured:0.##} pixels but has {available:0.##}.");

    /// <summary>Verifies the visible paths, write boundaries, and separate cache-open events for both approved routes.</summary>
    /// <remarks>2026-11-27: Keep the same assertions for mock and application entry points for TEST-CONFIG-002.</remarks>
    private static void AssertStoryboard(Paths offered, Paths accepted, Paths expectedRestart, FirstRunObservation observed, bool custom)
    {
        Assert.True(observed.Shown == offered, "First Run must show the offered configuration, catalog and Music folder.");
        Assert.True(!observed.StorageBeforeApproval, "The fixture must wait for approval before creating configuration or a database.");
        if (custom)
        {
            Assert.True(observed.ApprovalPath == accepted.Database && observed.ApprovalWasRequired,
                "Custom locations must require approval for the selected database.");
            Assert.True(observed.ActivatedDatabaseExists && !observed.DefaultDatabaseExistsAfter,
                "Custom setup must create only the selected catalog.");
        }
        else
            Assert.True(observed.ActivatedDatabaseExists && observed.DefaultDatabaseExistsAfter, "Default setup must create the offered catalog.");

        Assert.Equal(accepted, observed.Activated.Resolved);
        Assert.True(observed.Restarted.Resolved.Music == expectedRestart.Music, "Diagnostics must show the new Music Root after restart.");
        Assert.Equal(expectedRestart, observed.Restarted.Resolved);
        Assert.True(observed.Activated.CacheId != Guid.Empty && observed.Activated.CacheId == observed.Restarted.CacheId,
            "Restart must reopen the original catalog.");
        VerifyEvents(observed.Activated, "1002");
        VerifyEvents(observed.Restarted, "1004");
        Assert.True(observed.Activated.SettingsCorrelation != observed.Restarted.SettingsCorrelation,
            "Restart must record a new startup attempt.");
    }

    /// <summary>Checks the diagnostic rows visible for the activated settings and catalog.</summary>
    /// <remarks>2026-11-27: Verify FR-CONFIG-001#ac-logs without consuming the raw configuration.</remarks>
    private static void VerifyEvents(DiagnosticsSnapshot snapshot, string settingsCode)
    {
        Assert.Equal(settingsCode, snapshot.SettingsCode);
        Assert.Equal("1003", snapshot.CacheCode);
        Assert.True(snapshot.SettingsCorrelation is { } id && id != Guid.Empty && snapshot.CacheCorrelation == id,
            "The settings and cache events must share the startup correlation.");
        Assert.False(snapshot.DiagnosticText.Contains(PrivateValue, StringComparison.Ordinal),
            "Diagnostics must keep private configuration values out of startup events.");
    }

    private sealed record Paths(string Configuration, string Database, string Music);
    private sealed record DiagnosticsSnapshot(Paths Resolved, Guid CacheId, string SettingsCode, string CacheCode,
        Guid? SettingsCorrelation, Guid? CacheCorrelation, string DiagnosticText);
    private sealed record FirstRunObservation(Paths Shown, bool StorageBeforeApproval, bool ActivatedDatabaseExists,
        bool DefaultDatabaseExistsAfter, string? ApprovalPath, bool ApprovalWasRequired, DiagnosticsSnapshot Activated, DiagnosticsSnapshot Restarted);
}
