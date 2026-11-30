using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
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

/// <summary>Verifies the reviewed notification values and their persistence through the real Settings workflow.</summary>
/// <remarks>2026-11-27: Exercise STB07-6 through STB07-8 for FR-SETTINGS-001#ac-precedence and TEST-SETTINGS-002.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class NotificationResetLifecycleScreenTests
{
    /// <summary>Proves that the reset assertions reject a wrong grid, an omitted value, or an invalid lifecycle outcome.</summary>
    /// <remarks>2026-11-27: Rehearse notifications preview, cancel, confirm, and restart independently for FR-SETTINGS-001#ac-precedence.</remarks>
    [Theory]
    [InlineData(null)]
    [InlineData("missing heading")]
    [InlineData("missing row")]
    [InlineData("different current value")]
    [InlineData("wrong source")]
    [InlineData("preview wrote")]
    [InlineData("cancel wrote")]
    [InlineData("confirm failed")]
    [InlineData("restart reverted")]
    [InlineData("reset peer")]
    [InlineData("changed shared")]
    [InlineData("changed playback")]
    public void RecognizesTheApprovedResetLifecycle(string? defect)
    {
        var observation = new ResetLifecycle(
            defect == "missing heading" ? ["Override", "After reset"] : ["Override", "Local value", "After reset"],
            defect == "missing row" ? [new("Playback errors", "Off", "On · Built-in default")] :
            [
                new("Playback errors", "Off", "On · Built-in default"),
                new("Sync completed", defect == "different current value" ? "On" : "Off",
                    defect == "wrong source" ? "On · Built-in default" : "On · Shared default")
            ],
            defect != "preview wrote", defect != "cancel wrote", defect != "confirm failed", defect != "restart reverted",
            defect != "reset peer", defect != "changed shared", defect != "changed playback");
        if (defect is null)
            AssertResetLifecycle(observation);
        else
            Assert.ThrowsAny<XunitException>(() => AssertResetLifecycle(observation));
    }

    /// <summary>Checks the approved columns and that confirming changes only the reviewed overrides on this desktop.</summary>
    /// <remarks>2026-11-27: Share the exact screen and lifecycle assertions for TEST-SETTINGS-002.</remarks>
    private static void AssertResetLifecycle(ResetLifecycle observation)
    {
        Assert.Equal<string>(["Override", "Local value", "After reset"], observation.Columns);
        Assert.Equal<ReviewRow>(
            [new("Playback errors", "Off", "On · Built-in default"), new("Sync completed", "Off", "On · Shared default")],
            observation.Rows);
        Assert.True(observation.PreviewRetainsOverrides);
        Assert.True(observation.CancelRetainsOverrides);
        Assert.True(observation.ConfirmRestoresDefaults);
        Assert.True(observation.RestartRestoresDefaults);
        Assert.True(observation.PeerStayedBuiltIn);
        Assert.True(observation.SharedDefaultPreserved);
        Assert.True(observation.PlaybackOverridePreserved);
    }

    /// <summary>Opens the approved dialog and verifies the displayed values and confirmed change through a cold restart.</summary>
    /// <remarks>2026-11-27: Exercise real CQRS writes, Avalonia actions and LiteDB defaults for TEST-SETTINGS-002.</remarks>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApprovedResetChangesOnlyTheReviewedOverrides()
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var folder = Directory.CreateTempSubdirectory("beets-reset-lifecycle-");
            try { await VerifyWorkspaceAsync(folder, token); }
            finally { folder.Delete(recursive: true); }
            return true;
        }, token);
    }

    /// <summary>Prepares a received shared default and observes the approved preview, Cancel, and confirm actions.</summary>
    /// <remarks>2026-11-27: Bind rehearsed screen and persistence assertions to the production workspace for FR-SETTINGS-001#ac-precedence.</remarks>
    private static async Task VerifyWorkspaceAsync(DirectoryInfo folder, CancellationToken token)
    {
        var defaults = JsonBootstrapFile.ResolveDefaults(folder.FullName, folder.CreateSubdirectory("Music").FullName);
        var library = Guid.NewGuid();
        var instance = Guid.NewGuid();
        var context = new RequestContext(Guid.NewGuid(), instance);
        DesktopStartup CreateStartup() => new(defaults, [], library, instance, _ => new PluginWorkerIntegrationTests.TestPlaybackOutput(),
            presentationScheduler: new AvaloniaUiScheduler());
        await using (var initial = CreateStartup())
            Assert.IsType<Outcome<DesktopStartupState>.Success>(await initial.StartAsync(token));
        var shared = new ReplicaSharedDefault(NotificationPreferences.SyncCompleted, SharedLibraryDefaults.RegistryVersion, null, Flag: true);
        var feed = new CatalogFeedPage(library, instance, 0, 1, 1, [new(1, Guid.NewGuid(), Guid.NewGuid(),
            [new(CatalogEntityKind.SharedDefault, CatalogEntityOperation.Upsert, LibraryRecordIdentity.SharedDefault(library, shared.Key), shared)])]);
        using (var replica = LiteDbDesktopPlaylistStore.Open(defaults.DatabasePath, allowCreate: false))
            Assert.Equal(1, Assert.IsType<Outcome<ReplicationState>.Success>(await replica.ApplyCatalogPageAsync(feed, token)).Value.Cursor);

        string[] headings = [];
        ReviewRow[] rows = [];
        var previewRetains = false;
        var cancelRetains = false;
        var confirmRestores = false;
        var coldRestores = false;
        var peerUnchanged = false;
        var sharedUnchanged = false;
        var playbackUnchanged = false;

        await RunWindowAsync(async (window, state, settings, click) =>
        {
            var dispatcher = Assert.IsAssignableFrom<IRequestDispatcher>(state.Workspace);
            var seeded = Assert.IsType<Outcome<EffectivePreference>.Success>(
                await dispatcher.SendAsync(new SetLocalOverride(PlaybackPreferences.ResumeAfterRestart, new PreferenceValue.Flag(true), 0),
                    new(context, Guid.NewGuid()), token)).Value;
            Assert.Equal(PreferenceSource.LocalOverride, seeded.Source);
            await click("Settings.Notifications.SyncCompleted");
            await click("Settings.Notifications.PlaybackErrors");
            await click("SCR31.C01");
            await Assert.IsAssignableFrom<Task>(settings.ApplyNotificationsCommand.ExecutionTask).WaitAsync(token);
            var original = await ReadCategoryAsync(state);
            Assert.True(HasOverrides(original));
            RemoteControlIntegrationTests.CaptureEvidence(window, "stb07-reset-lifecycle-overrides.png");
            await OpenReviewAsync(settings, click);
            // 2026-11-27: Realize the newly visible ScrollViewer before inspecting the reset rows for TEST-SETTINGS-002.
            window.UpdateLayout();
            var dialog = Find<Border>(window, "Settings.Notifications.Reset.Dialog");
            Assert.True(dialog.IsEffectivelyVisible);
            headings = ReadCells(Find<Grid>(window, "Settings.Notifications.Reset.Headers"));
            rows = [.. Find<StackPanel>(window, "Settings.Notifications.Reset.Rows").Children.OfType<Grid>().Select(row =>
            {
                var columns = ReadCells(row);
                Assert.Equal(3, columns.Length);
                return new ReviewRow(columns[0], columns[1], columns[2]);
            })];
            var previewed = await ReadCategoryAsync(state);
            previewRetains = previewed.Revision == original.Revision && HasOverrides(previewed);
            RemoteControlIntegrationTests.CaptureEvidence(window, "stb07-reset-lifecycle-preview.png");

            await click("SCR34.C02");
            var cancelled = await ReadCategoryAsync(state);
            cancelRetains = !dialog.IsEffectivelyVisible && cancelled.Revision == original.Revision && HasOverrides(cancelled) &&
                !ReadToggle(window, "SyncCompleted") && !ReadToggle(window, "PlaybackErrors");
            await OpenReviewAsync(settings, click);
            await click("SCR34.C01");
            await Assert.IsAssignableFrom<Task>(settings.ConfirmResetCommand.ExecutionTask).WaitAsync(token);
            var confirmed = await ReadCategoryAsync(state);
            confirmRestores = confirmed.Revision == original.Revision + 1 && !dialog.IsEffectivelyVisible && ShowsDefaults(window);
            RemoteControlIntegrationTests.CaptureEvidence(window, "stb07-reset-lifecycle-confirmed.png");
        });

        await RunWindowAsync(async (window, state, _, _) =>
        {
            var cold = await ReadCategoryAsync(state);
            coldRestores = ShowsDefaults(window) && Has(cold, NotificationPreferences.SyncCompleted, true, PreferenceSource.HostDefault) &&
                Has(cold, NotificationPreferences.PlaybackErrors, true, PreferenceSource.BuiltIn);
            peerUnchanged = ReadToggle(window, "PeerNeedsAttention") &&
                Has(cold, NotificationPreferences.PeerNeedsAttention, true, PreferenceSource.BuiltIn);
            sharedUnchanged = cold.HostRevision == 1 && cold.Preferences.Single(item => item.Key == shared.Key).SharedDefault is
                PreferenceValue.Flag { Value: true };
            var playback = Assert.IsType<Outcome<EffectivePreference>.Success>(await state.Workspace!.QueryAsync(
                new GetPreference(PlaybackPreferences.ResumeAfterRestart), context, token)).Value;
            playbackUnchanged = playback is { Source: PreferenceSource.LocalOverride, Value: PreferenceValue.Flag { Value: true } };
            RemoteControlIntegrationTests.CaptureEvidence(window, "stb07-reset-lifecycle-cold.png");
        });
        AssertResetLifecycle(new(headings, rows, previewRetains, cancelRetains, confirmRestores, coldRestores, peerUnchanged,
            sharedUnchanged, playbackUnchanged));

        async Task<PreferenceCategorySnapshot> ReadCategoryAsync(DesktopStartupState state) =>
            Assert.IsType<Outcome<PreferenceCategorySnapshot>.Success>(await state.Workspace!.QueryAsync(
                new GetPreferenceCategory(NotificationPreferences.Category), context, token)).Value;

        async Task OpenReviewAsync(SettingsViewModel settings, Func<string, Task> click)
        {
            await click("SCR31.C02");
            await Assert.IsAssignableFrom<Task>(settings.PreviewResetCommand.ExecutionTask).WaitAsync(token);
        }

        async Task RunWindowAsync(Func<DesktopWindow, DesktopStartupState, SettingsViewModel, Func<string, Task>, Task> verify)
        {
            await using var startup = CreateStartup();
            var window = new DesktopWindow(startup, DesktopApp.CreateWorkspace) { Width = 1120, Height = 690 };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (remote, headers, deadline) =>
            {
                await window.StartupReady.WaitAsync(token);
                var state = Assert.IsType<DesktopStartupState>(startup.ActiveWorkspace);
                var settings = Assert.IsType<DesktopPresentation>(state.Presentation).Settings;
                await Click("Workspace.Settings");
                await Click("Settings.Notifications");
                await Assert.IsAssignableFrom<Task>(settings.OpenCategoryCommand.ExecutionTask).WaitAsync(token);
                await verify(window, state, settings, Click);

                async Task Click(string id)
                {
                    window.UpdateLayout();
                    var tree = await remote.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                    var node = Assert.Single(tree.Nodes, item => item.AutomationId == id && item.IsVisible && item.IsEnabled);
                    var result = await remote.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
                    Assert.True(result.Succeeded, result.Message);
                }
            }, token);
        }
    }

    /// <summary>Reads the exact arrangement of the visible reset columns.</summary>
    /// <remarks>2026-11-27: Verify that both values are separately labeled for FR-SETTINGS-001#ac-precedence.</remarks>
    private static string[] ReadCells(Grid grid) =>
        [.. grid.Children.OfType<TextBlock>().Where(child => child.IsEffectivelyVisible).OrderBy(child => Grid.GetColumn(child))
            .Select(child => child.Text ?? string.Empty)];

    /// <summary>Checks the effective labels and states after the approved reset.</summary>
    /// <remarks>2026-11-27: Bind the actual STB07-8 defaults to TEST-SETTINGS-002.</remarks>
    private static bool ShowsDefaults(Window window) => ReadToggle(window, "SyncCompleted") && ReadToggle(window, "PlaybackErrors") &&
        Find<TextBlock>(window, "Settings.Notifications.SyncCompleted.Source").Text == "Shared default" &&
        Find<TextBlock>(window, "Settings.Notifications.PlaybackErrors.Source").Text == "Built-in default";

    /// <summary>Reads the checked state from the mounted notification switch.</summary>
    /// <remarks>2026-11-27: Keep the TEST-SETTINGS-002 observation tied to the production controls.</remarks>
    private static bool ReadToggle(Window window, string key) => Find<ToggleSwitch>(window, $"Settings.Notifications.{key}").IsChecked == true;

    /// <summary>Finds an exact production control in the actual window.</summary>
    /// <remarks>2026-11-27: Locate the STB07 controls and review rows by their automation identifiers.</remarks>
    private static T Find<T>(Window window, string id) where T : Control =>
        Assert.Single(window.GetVisualDescendants().OfType<T>(), control => AutomationProperties.GetAutomationId(control) == id);

    /// <summary>Confirms that both original values still come from local overrides.</summary>
    /// <remarks>2026-11-27: Check nonmutating review and cancel boundaries for FR-SETTINGS-001#ac-precedence.</remarks>
    private static bool HasOverrides(PreferenceCategorySnapshot snapshot) =>
        Has(snapshot, NotificationPreferences.SyncCompleted, false, PreferenceSource.LocalOverride) &&
        Has(snapshot, NotificationPreferences.PlaybackErrors, false, PreferenceSource.LocalOverride);

    /// <summary>Checks the effective value and source for one registered setting.</summary>
    /// <remarks>2026-11-27: Make the independent CQRS readback cover both parts of FR-SETTINGS-001#ac-precedence.</remarks>
    private static bool Has(PreferenceCategorySnapshot snapshot, string key, bool value, PreferenceSource source) =>
        snapshot.Preferences.Single(item => item.Key == key) is { Value: PreferenceValue.Flag flag } item &&
        flag.Value == value && item.Source == source;

    /// <summary>Records the three visible columns for an approved reset review.</summary>
    /// <remarks>2026-11-27: Track current and inherited values independently for FR-SETTINGS-001#ac-precedence.</remarks>
    private sealed record ReviewRow(string Name, string Current, string Inherited);

    /// <summary>Records the observed reset review and before, cancel, confirm, and restart boundaries.</summary>
    /// <remarks>2026-11-27: Separate projection, persistence, and scope evidence for TEST-SETTINGS-002.</remarks>
    private sealed record ResetLifecycle(string[] Columns, ReviewRow[] Rows, bool PreviewRetainsOverrides,
        bool CancelRetainsOverrides, bool ConfirmRestoresDefaults, bool RestartRestoresDefaults, bool PeerStayedBuiltIn,
        bool SharedDefaultPreserved, bool PlaybackOverridePreserved);
}
