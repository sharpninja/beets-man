using System.Diagnostics;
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
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Verifies the approved Appearance workflow across fresh desktop window lifetimes.</summary>
/// <remarks>2026-11-27: Exercise STB07-2 through STB07-5 for FR-SETTINGS-001#ac-precedence.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class AppearanceLifecycleScreenTests
{
    /// <summary>Rejects previews that leak into saved settings and overrides that disappear or persist after inheritance.</summary>
    /// <remarks>2026-11-27: Prove the startup and storage assertions with independent controls before binding STB07 to the real window.</remarks>
    [Theory]
    [InlineData(null)]
    [InlineData("preview applies")]
    [InlineData("draft persists")]
    [InlineData("apply ignored")]
    [InlineData("override lost")]
    [InlineData("inherit ignored")]
    [InlineData("cleared override restored")]
    [InlineData("shared changed")]
    public void RecognizesOnlyTheAcceptedTheme(string? defect)
    {
        var observation = new ThemeLifecycle(
            defect == "preview applies" ? ThemeVariant.Dark : ThemeVariant.Default,
            defect == "draft persists" ? ThemeVariant.Dark : ThemeVariant.Default,
            defect == "apply ignored" ? ThemeVariant.Default : ThemeVariant.Dark,
            defect == "override lost" ? ThemeVariant.Default : ThemeVariant.Dark,
            defect == "inherit ignored" ? ThemeVariant.Dark : ThemeVariant.Default,
            defect == "cleared override restored" ? ThemeVariant.Dark : ThemeVariant.Default,
            defect != "shared changed");
        if (defect is null)
            AssertLifecycle(observation);
        else
            Assert.ThrowsAny<XunitException>(() => AssertLifecycle(observation));
    }

    /// <summary>Checks the main window variant at every accepted boundary and the retained shared value.</summary>
    /// <remarks>2026-11-27: Reuse one acceptance check for the mock cases and real STB07 startup.</remarks>
    private static void AssertLifecycle(ThemeLifecycle observation)
    {
        Assert.Equal(ThemeVariant.Default, observation.PreviewWindow);
        Assert.Equal(ThemeVariant.Default, observation.AfterDiscard);
        Assert.Equal(ThemeVariant.Dark, observation.AfterApply);
        Assert.Equal(ThemeVariant.Dark, observation.RestoredOverride);
        Assert.Equal(ThemeVariant.Default, observation.AfterInherit);
        Assert.Equal(ThemeVariant.Default, observation.RestoredInheritance);
        Assert.True(observation.SharedValuePreserved);
    }

    /// <summary>Records which theme the main window actually applied, including at startup before Settings opens.</summary>
    /// <remarks>2026-11-27: Track the distinct dry run, write, clear and reopen boundaries for FR-SETTINGS-001#ac-precedence.</remarks>
    private sealed record ThemeLifecycle(ThemeVariant? PreviewWindow, ThemeVariant? AfterDiscard, ThemeVariant? AfterApply,
        ThemeVariant? RestoredOverride, ThemeVariant? AfterInherit, ThemeVariant? RestoredInheritance, bool SharedValuePreserved);

    /// <summary>Closes and reopens the normal desktop after preview, apply, and inherit against one real preference store.</summary>
    /// <remarks>2026-11-27: Verify FR-SETTINGS-001#ac-precedence and ac-availability through the actual STB07 controls and cold starts.</remarks>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task RestartsRestoreOnlyTheAcceptedTheme()
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var folder = Directory.CreateTempSubdirectory("beets-appearance-lifecycle-");
            try { await ExerciseLifecycleAsync(folder, token); }
            finally { folder.Delete(recursive: true); }
            return true;
        }, token);
    }

    /// <summary>Uses the production startup, dispatcher and cached preference feed to exercise real window lifetimes.</summary>
    /// <remarks>2026-11-27: Verify a cached shared default remains available and unmodified through the STB07 round trip.</remarks>
    private static async Task ExerciseLifecycleAsync(DirectoryInfo folder, CancellationToken token)
    {
        var storage = JsonBootstrapFile.ResolveDefaults(folder.FullName, folder.CreateSubdirectory("Music").FullName);
        var library = Guid.NewGuid();
        var instance = Guid.NewGuid();
        DesktopStartup CreateStartup() => new(storage, [], library, instance, _ => new PluginWorkerIntegrationTests.TestPlaybackOutput(),
            presentationScheduler: new AvaloniaUiScheduler());
        await using (var configured = CreateStartup())
            Assert.IsType<Outcome<DesktopStartupState>.Success>(await configured.StartAsync(token));
        var feed = new CatalogFeedPage(library, instance, 0, 1, 1, [new(1, Guid.NewGuid(), Guid.NewGuid(),
            [new(CatalogEntityKind.SharedDefault, CatalogEntityOperation.Upsert, LibraryRecordIdentity.SharedDefault(library, SharedLibraryDefaults.Theme),
                new ReplicaSharedDefault(SharedLibraryDefaults.Theme, SharedLibraryDefaults.RegistryVersion, null, Text: SharedLibraryDefaults.FollowSystem))])]);
        using (var replica = LiteDbDesktopPlaylistStore.Open(storage.DatabasePath, allowCreate: false))
        {
            var received = Assert.IsType<Outcome<ReplicationState>.Success>(await replica.ApplyCatalogPageAsync(feed, token));
            Assert.Equal(1, received.Value.Cursor);
        }

        ThemeVariant? previewWindow = null;
        ThemeVariant? afterDiscard = null;
        ThemeVariant? afterApply = null;
        ThemeVariant? restoredOverride = null;
        ThemeVariant? afterInherit = null;
        ThemeVariant? restoredInheritance = null;
        var sharedValuePreserved = false;
        await RunWindowAsync(async (window, models, click) =>
        {
            await OpenAppearanceAsync(window, models, click);
            ReadAppearance(window, "Follow system", "Shared default", "Follow system");
            RemoteControlIntegrationTests.CaptureEvidence(window, "stb07-lifecycle-inherited.png");
            Find<ComboBox>(window, "Settings.Appearance.Theme").SelectedIndex = 1;
            ReadAppearance(window, "Follow system", "Draft · Shared default currently applied", "Dark");
            previewWindow = window.RequestedThemeVariant;
            RemoteControlIntegrationTests.CaptureEvidence(window, "stb07-lifecycle-preview.png");
        });
        await RunWindowAsync(async (window, models, click) =>
        {
            afterDiscard = window.RequestedThemeVariant;
            await OpenAppearanceAsync(window, models, click);
            ReadAppearance(window, "Follow system", "Shared default", "Follow system");
            Find<ComboBox>(window, "Settings.Appearance.Theme").SelectedIndex = 1;
            await click("SCR28.C01");
            await Assert.IsAssignableFrom<Task>(models.Settings.ApplyAppearanceCommand.ExecutionTask).WaitAsync(token);
            ReadAppearance(window, "Dark", "Local override · Shared default is Follow system", "Dark");
            afterApply = window.RequestedThemeVariant;
            RemoteControlIntegrationTests.CaptureEvidence(window, "stb07-lifecycle-applied.png");
        });
        await RunWindowAsync(async (window, models, click) =>
        {
            restoredOverride = window.RequestedThemeVariant;
            RemoteControlIntegrationTests.CaptureEvidence(window, "stb07-lifecycle-cold-dark.png");
            await OpenAppearanceAsync(window, models, click);
            ReadAppearance(window, "Dark", "Local override · Shared default is Follow system", "Dark");
            await click("SCR28.C02");
            await Assert.IsAssignableFrom<Task>(models.Settings.InheritAppearanceCommand.ExecutionTask).WaitAsync(token);
            ReadAppearance(window, "Follow system", "Shared default", "Follow system");
            afterInherit = window.RequestedThemeVariant;
            RemoteControlIntegrationTests.CaptureEvidence(window, "stb07-lifecycle-inherit.png");
        });
        await RunWindowAsync(async (window, models, click) =>
        {
            restoredInheritance = window.RequestedThemeVariant;
            await OpenAppearanceAsync(window, models, click);
            ReadAppearance(window, "Follow system", "Shared default", "Follow system");
            Assert.False(Find<Button>(window, "SCR28.C02").IsEffectivelyEnabled);
            sharedValuePreserved = models.Settings.Category?.HostRevision == 1 &&
                models.Settings.EffectiveAppearance is { Source: PreferenceSource.HostDefault, Value: PreferenceValue.Text { Value: SharedLibraryDefaults.FollowSystem } };
        });
        AssertLifecycle(new(previewWindow, afterDiscard, afterApply, restoredOverride, afterInherit, restoredInheritance, sharedValuePreserved));

        async Task OpenAppearanceAsync(Window window, DesktopPresentation models, Func<string, Task> click)
        {
            await click("Workspace.Settings");
            await click("Settings.Appearance");
            await Assert.IsAssignableFrom<Task>(models.Settings.OpenCategoryCommand.ExecutionTask).WaitAsync(token);
            Assert.True(Find<ComboBox>(window, "Settings.Appearance.Theme").IsEffectivelyVisible);
        }

        async Task RunWindowAsync(Func<DesktopWindow, DesktopPresentation, Func<string, Task>, Task> verify)
        {
            await using var startup = CreateStartup();
            var window = new DesktopWindow(startup, DesktopApp.CreateWorkspace) { Width = 1120, Height = 690 };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                await window.StartupReady.WaitAsync(token);
                Assert.IsType<LibraryView>(window.Content);
                var models = Assert.IsType<DesktopPresentation>(startup.ActiveWorkspace?.Presentation);
                var ready = Stopwatch.StartNew();
                while (models.Settings.Preference?.Key != AppearancePreferences.Theme)
                {
                    Assert.True(ready.Elapsed < TimeSpan.FromSeconds(5), "Startup must apply the effective theme before Settings is opened.");
                    await Task.Delay(20, token);
                }
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                await verify(window, models, Click);

                async Task Click(string id)
                {
                    window.UpdateLayout();
                    var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                    var node = Assert.Single(tree.Nodes, item => item.AutomationId == id && item.IsVisible && item.IsEnabled);
                    var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
                    Assert.True(result.Succeeded, result.Message);
                }
            }, token);
        }
    }

    /// <summary>Checks the applied value, its current source, and the separate Appearance preview for STB07.</summary>
    /// <remarks>2026-11-27: Read the actual captions that specify FR-SETTINGS-001#ac-precedence.</remarks>
    private static void ReadAppearance(Window window, string applied, string source, string preview)
    {
        Assert.Equal(applied, Find<TextBlock>(window, "Settings.Appearance.Effective").Text);
        Assert.Equal(source, Find<TextBlock>(window, "Settings.Appearance.Source").Text);
        Assert.Equal(preview, Find<TextBlock>(window, "Settings.Appearance.Preview").Text);
    }

    /// <summary>Resolves a real appearance control by the application's automation identifier.</summary>
    /// <remarks>2026-11-27: Keep the STB07 checks tied to production controls for FR-SETTINGS-001#ac-precedence.</remarks>
    private static T Find<T>(Window window, string id) where T : Control =>
        Assert.Single(window.GetVisualDescendants().OfType<T>(), item => AutomationProperties.GetAutomationId(item) == id);
}
