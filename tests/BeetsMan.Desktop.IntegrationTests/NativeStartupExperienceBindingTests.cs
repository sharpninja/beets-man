using System.Collections.Concurrent;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using BeetsMan.Host.Contracts.V1;
using Grpc.Core;
using Xunit;
using static BeetsMan.Testing.NativeLibraryEntryAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Binds the approved native startup observations to the actual window, controls, handlers, and stock beets worker.</summary>
/// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-startup-experience and TEST-NATIVELIBRARY-001#ac-mock-then-bind.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed partial class NativeStartupExperienceBindingTests
{
    private const string NativeSetup = "Settings.Library.NativeSetup.";
    private const string Unavailable = "catalog-unavailable";
    private const string InvalidConfiguration = "invalid-configuration";
    private static readonly CatalogIdentity Primary = new(Guid.Parse("20dcaeae-02ee-48bd-a491-026bacf079f9"),
        Guid.Parse("acacbce6-9b27-4f7c-881d-cc09174c8167"));

    /// <summary>Observes the themed destination, exact authorized read path, retry cursor, and same verified browse owner.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-startup-experience reuses the approved startup oracle for every live routed surface.</remarks>
    [Theory]
    [InlineData("Light", "setup", null)]
    [InlineData("Dark", "setup", null)]
    [InlineData("Light", "workspace", null)]
    [InlineData("Dark", "workspace", null)]
    [InlineData("Light", "repair", InvalidConfiguration)]
    [InlineData("Dark", "repair", InvalidConfiguration)]
    [InlineData("Light", "repair", Unavailable)]
    [InlineData("Dark", "repair", Unavailable)]
    [Trait("Category", "NativeDesktop")]
    public async Task NativeSetupPreservesStartupExperience(string theme, string route, string? recovery)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new StartupFixture();
        await fixture.SeedAsync(route, recovery, token);
        var initialBytes = fixture.Fingerprints();
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        var result = await session.Dispatch(async () =>
        {
            var selectedTheme = theme == "Dark" ? ThemeVariant.Dark : ThemeVariant.Light;
            using var applicationTheme = new FixtureTheme(selectedTheme);
            var scheduler = new StartupScheduler();
            var terminal = new DesktopTerminal();
            await using var startup = new DesktopStartup(fixture.Storage, [], Primary.Library, fixture.Origin,
                _ => new PluginWorkerIntegrationTests.TestPlaybackOutput(), presentationScheduler: scheduler,
                indexStandaloneMusic: true, nativeWorker: fixture.Worker);
            var window = new DesktopWindow(startup, presentation => DesktopApp.CreateWorkspace(presentation,
                startup.ActiveWorkspace?.PluginPackages, startup.ActiveWorkspace?.Bootstrap.Effective, hostName: null),
                repositoryLauncher: terminal.LaunchUriAsync, nativeSetupFilePicker: terminal.PickFileAsync)
            {
                Width = 1150, Height = 850, RequestedThemeVariant = selectedTheme
            };
            SetupObservation? splash = null, routed = null, completed = null, retry = null, pending = null;
            var expectedReads = new List<StartupLocations>();
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, _) =>
            {
                try
                {
                    Assert.IsType<StartupSplash>(window.Content);
                    Assert.False(window.StartupReady.IsCompleted);

                    var hyperlink = Visible<HyperlinkButton>(window, "Startup.Repository");
                    var repository = Assert.IsType<Uri>(hyperlink.CommandParameter);
                    await Click(client, headers, "Startup.Repository", token);
                    await terminal.LinkClicked.Task.WaitAsync(token);
                    Assert.Contains(window.GetVisualDescendants().OfType<Image>(), image =>
                        image.IsEffectivelyVisible && image.Source is not null && image.Bounds.Width > 0);
                    splash = Observe("splash", repository, default!, state: null);

                    scheduler.Release();
                    await window.StartupReady.WaitAsync(token);
                    await Layout();
                    if (route == "setup")
                    {
                        Assert.IsType<StartupView>(window.Content);
                        routed = Observe("setup", repository, Contrast("SCR01.C02"), state: null);
                        await Click(client, headers, "SCR01.C01", token);
                        await startup.Setup!.Configuration.UseDefaultsCommand.ExecutionTask!.WaitAsync(token);
                        await Until(() => startup.ActiveWorkspace?.Presentation?.Shell.State?.Route.Workspace == Workspace.LibrarySettings,
                            window, token);
                    }
                    else
                    {
                        expectedReads.Add(StartupPaths(fixture.Original));
                        if (recovery is null)
                        {
                            var state = Assert.IsType<DesktopStartupState>(startup.ActiveWorkspace);
                            Assert.Equal(Workspace.Library, state.Presentation!.Shell.State?.Route.Workspace);
                            routed = Observe("workspace", repository, Contrast("Workspace.Settings"), Active(state));
                        }
                        else
                        {
                            var chooser = recovery == InvalidConfiguration ? "Repair.ChooseConfiguration" : "Repair.Browse";
                            await Until(() => Exists<Button>(window, NativeSetup + chooser), window, token);
                            routed = Observe("repair", repository, Contrast(NativeSetup + chooser), state: null);
                            Assert.Equal(recovery, routed.RecoveryCode);
                        }
                    }

                    var active = Assert.IsType<DesktopStartupState>(startup.ActiveWorkspace);
                    var settings = active.Presentation!.Settings;
                    if (route != "workspace")
                    {
                        if (route == "setup")
                        {
                            await Until(() => Exists<TextBox>(window, NativeSetup + "Configuration"), window, token);
                            SetLocations(fixture.MissingCandidate);
                            var action = NativeSetup + "Selection.Preview";
                            var preview = Visible<Button>(window, action);
                            await Until(() => preview.IsEffectivelyEnabled, window, token);
                            routed = Assert.IsType<SetupObservation>(routed) with { Action = Contrast(action) };
                            fixture.Worker.HoldNext(fixture.MissingCandidate);
                            expectedReads.Add(StartupPaths(fixture.MissingCandidate));
                            await Click(client, headers, action, token);
                            await fixture.Worker.HoldObserved.WaitAsync(token);
                            await Layout();
                            pending = Observe("setup", repository, default!, state: null);
                            fixture.Worker.Release();
                            await settings.PreviewNativeCatalogSelectionCommand.ExecutionTask!.WaitAsync(token);
                            retry = Observe("repair", repository, default!, state: null);
                            SetLocations(fixture.Target);
                            expectedReads.AddRange(Enumerable.Repeat(StartupPaths(fixture.Target), 3));
                            await Click(client, headers, action, token);
                            await settings.PreviewNativeCatalogSelectionCommand.ExecutionTask!.WaitAsync(token);
                            await Click(client, headers, NativeSetup + "Selection.Confirm", token);
                            await settings.ConfirmNativeCatalogSelectionCommand.ExecutionTask!.WaitAsync(token);
                            await Click(client, headers, NativeSetup + "OpenLibrary", token);
                            await settings.OpenNativeSetupLibraryCommand.ExecutionTask!.WaitAsync(token);
                        }
                        else
                        {
                            var chooser = NativeSetup + (recovery == InvalidConfiguration ? "Repair.ChooseConfiguration" : "Repair.Browse");
                            var configRepair = recovery == InvalidConfiguration;
                            var candidate = configRepair ? fixture.MalformedCandidate.ConfigurationPath : fixture.MissingCandidate.CatalogPath;
                            var invalid = configRepair ? fixture.MalformedCandidate : fixture.MissingCandidate;
                            fixture.Worker.HoldNext(invalid);
                            terminal.SelectedFile = candidate;
                            expectedReads.Add(StartupPaths(fixture.Original));
                            expectedReads.Add(StartupPaths(invalid));
                            await Click(client, headers, chooser, token);
                            await fixture.Worker.HoldObserved.WaitAsync(token);
                            await Layout();
                            pending = Observe("repair", repository, default!, state: null);
                            fixture.Worker.Release();
                            await AwaitPreview();
                            retry = Observe("repair", repository, default!, state: null);
                            Assert.False(Exists<Button>(window, NativeSetup + "Repair.Confirm"));

                            terminal.SelectedFile = configRepair ? fixture.Target.ConfigurationPath : fixture.Target.CatalogPath;
                            expectedReads.AddRange([StartupPaths(fixture.Original), StartupPaths(fixture.Target),
                                StartupPaths(fixture.Original), StartupPaths(fixture.Target), StartupPaths(fixture.Target)]);
                            await Click(client, headers, chooser, token);
                            await AwaitPreview();
                            await Click(client, headers, NativeSetup + "Repair.Confirm", token);
                            await settings.CommitNativeCatalogRepairCommand.ExecutionTask!.WaitAsync(token);

                            Task AwaitPreview() => configRepair
                                ? settings.PreviewNativeConfigurationRepairCommand.ExecutionTask!.WaitAsync(token)
                                : settings.PreviewNativeCatalogRepairCommand.ExecutionTask!.WaitAsync(token);
                        }
                    }

                    Assert.Equal(Workspace.Library, active.Presentation.Shell.State?.Route.Workspace);
                    var catalog = route == "workspace" ? Active(active) : settings.NativeSetupActivation?.Binding;
                    completed = Observe("workspace", repository, default!, catalog);
                    var pages = await active.Workspace!.QueryAsync(new BrowseCatalog(CatalogCategory.Tracks, new(), new(CatalogSortKey.Title)),
                        new(Guid.NewGuid(), fixture.Origin), token);
                    var row = Assert.Single(Accepted(pages).Rows);
                    Assert.Equal("Retained startup recording", row.Title);

                    void SetLocations(NativeLibraryLocations value)
                    {
                        Visible<TextBox>(window, NativeSetup + "Configuration").Text = value.ConfigurationPath;
                        Visible<TextBox>(window, NativeSetup + "Catalog").Text = value.CatalogPath;
                        Visible<TextBox>(window, NativeSetup + "Music").Text = value.MusicRoot;
                    }

                    ActionContrast Contrast(string action)
                    {
                        var ratio = StartupExperienceTests.MeasureContrast(Visible<Button>(window, action));
                        Assert.True(ratio.Normal >= 4.5 && ratio.Hover >= 4.5 && ratio.Pressed >= 4.5,
                            $"{theme} {action} text contrast for normal {ratio.Normal:F2}, hover {ratio.Hover:F2}, pressed {ratio.Pressed:F2}.");
                        return new(ratio.Normal, ratio.Hover, ratio.Pressed);
                    }

                    SetupObservation Observe(string destination, Uri uri, ActionContrast contrast, NativeLibraryBinding? state)
                    {
                        var presentation = startup.ActiveWorkspace?.Presentation?.Settings;
                        var code = presentation?.Failure?.Issues.FirstOrDefault()?.Code ??
                            presentation?.Failure?.Code ?? presentation?.NativeRepairFailureCode;
                        var cursor = window.Cursor ?? (window.Content as Control)?.Cursor ??
                            window.GetVisualDescendants().OfType<Control>().FirstOrDefault(child =>
                                child.IsEffectivelyVisible && AutomationProperties.GetAutomationId(child) == "Settings.Library.NativeSetup")?.Cursor;
                        var recoveryReason = RecoveryCode(code);
                        if (destination == "repair")
                        {
                            Assert.Equal(Workspace.LibrarySettings, startup.ActiveWorkspace?.Presentation?.Shell.State?.Route.Workspace);
                            Assert.Null(presentation?.NativeSetupActivation?.Binding);
                            var displayed = Visible<TextBlock>(window, NativeSetup + "Failure").Text;
                            Assert.Contains(recoveryReason == InvalidConfiguration ? "configuration" : "catalog",
                                displayed ?? "", StringComparison.OrdinalIgnoreCase);
                        }
                        return new(window.ActualThemeVariant == ThemeVariant.Dark ? "Dark" : "Light", destination, recoveryReason,
                            window.Title ?? "", window.Icon is not null, uri, contrast, fixture.Worker.Writes, cursor?.ToString() == nameof(StandardCursorType.Wait),
                            terminal.Browser.ToArray(), state is null ? null : new(state.LibraryId, state.LocalCatalogId));
                    }
                }
                finally
                {
                    scheduler.Release();
                    fixture.Worker.Release();
                }
            }, token, maxSnapshotBytes: 8 * 1024 * 1024);
            return (Splash: Assert.IsType<SetupObservation>(splash), Routed: Assert.IsType<SetupObservation>(routed),
                Completed: Assert.IsType<SetupObservation>(completed), Retry: retry, Pending: pending,
                Requested: expectedReads.ToArray());
        }, token);

        var independentlyRead = await fixture.ReadActivatedOwnerAsync(token);
        if (route != "setup")
            Assert.Equal(Primary, new(independentlyRead.LibraryId, independentlyRead.LocalCatalogId));
        Assert.Equal(fixture.Target, new(independentlyRead.ConfigPath, independentlyRead.CatalogPath, independentlyRead.MusicRoot));
        PreservesStartup(result.Splash, result.Routed, result.Completed, theme, route, recovery,
            new(independentlyRead.LibraryId, independentlyRead.LocalCatalogId), result.Requested, fixture.Worker.Reads.ToArray(),
            result.Retry, result.Pending, recovery == InvalidConfiguration ? InvalidConfiguration : Unavailable);
        Assert.Equal(initialBytes, fixture.Fingerprints());
    }

    private static NativeLibraryBinding? Active(DesktopStartupState state) =>
        Accepted(Assert.IsAssignableFrom<Outcome<NativeLibraryActivation>>(state.NativeLibrary)) is { Active: true, Binding: { } owner } ? owner : null;

    private static string? RecoveryCode(string? code) => code switch
    {
        "native-catalog-unavailable" => Unavailable,
        _ when NativeConfigurationRepairErrors.IsRepairable(code) => InvalidConfiguration,
        _ => code
    };

    private static StartupLocations StartupPaths(NativeLibraryLocations locations) =>
        new(locations.ConfigurationPath, locations.CatalogPath, locations.MusicRoot);

    private static async Task Layout() => await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);

    private static async Task Until(Func<bool> ready, Window window, CancellationToken token)
    {
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(token);
        bound.CancelAfter(TimeSpan.FromSeconds(10));
        while (!ready())
        {
            await Layout().WaitAsync(bound.Token);
            window.UpdateLayout();
            if (!ready()) await Task.Delay(15, bound.Token);
        }
    }

    private static bool Exists<T>(Window window, string id) where T : Control =>
        window.GetVisualDescendants().OfType<T>().Any(control => control.IsEffectivelyVisible &&
            string.Equals(AutomationProperties.GetAutomationId(control), id, StringComparison.Ordinal));

    private static T Visible<T>(Window window, string id) where T : Control =>
        Assert.Single(window.GetVisualDescendants().OfType<T>(), control => control.IsEffectivelyVisible &&
            string.Equals(AutomationProperties.GetAutomationId(control), id, StringComparison.Ordinal));

    private static async Task Click(RemoteControl.RemoteControlClient client, Metadata headers, string id, CancellationToken token)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
        var node = Assert.Single(tree.Nodes, item => string.Equals(item.AutomationId, id, StringComparison.Ordinal) && item.IsVisible && item.IsEnabled);
        var clicked = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
        Assert.True(clicked.Succeeded, clicked.Message);
    }

    private static T Accepted<T>(Outcome<T> outcome)
    {
        Assert.True(outcome is Outcome<T>.Success, $"The owning startup route returned {outcome}.");
        return ((Outcome<T>.Success)outcome).Value;
    }

    /// <summary>Delays only the initial result delivery so the real splash can be exercised by RemoteControl.</summary>
    private sealed class StartupScheduler : IUiScheduler
    {
        private readonly AvaloniaUiScheduler scheduler = new();
        private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Release() => ready.TrySetResult();

        public async Task PostAsync(Action apply, CancellationToken cancellationToken)
        {
            await ready.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            await scheduler.PostAsync(apply, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Holds only the selected native Inspect request and executes every request on the real stock worker.</summary>
    private sealed class StockWorker : INativeLibraryWorker
    {
        private sealed record HeldInspection(NativeLibraryLocations Location, TaskCompletionSource Seen, TaskCompletionSource Resume);
        private HeldInspection? pending;
        private readonly ConcurrentQueue<StartupLocations> reads = new();
        private int writes;
        internal IEnumerable<StartupLocations> Reads => reads;
        internal int Writes => Volatile.Read(ref writes);
        internal Task HoldObserved => Volatile.Read(ref pending)!.Seen.Task;

        internal void HoldNext(NativeLibraryLocations locations) => Volatile.Write(ref pending, new(locations,
            new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously)));

        internal void Release() => Volatile.Read(ref pending)?.Resume.TrySetResult();

        public async Task<NativeWorkerReply> ExecuteAsync(NativeWorkerRequest request, CancellationToken cancellationToken)
        {
            if (request.Operation != NativeWorkerOperation.Inspect)
                Interlocked.Increment(ref writes);
            else
                reads.Enqueue(StartupPaths(request.Locations));
            if (Volatile.Read(ref pending) is { } held && held.Location == request.Locations && held.Seen.TrySetResult())
                await held.Resume.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return await NativeCatalogRemovalIntegrationTests.RunAsync(request, cancellationToken).ConfigureAwait(false);
        }
    }
}
