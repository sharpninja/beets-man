using System.Collections.Immutable;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Rendering.Composition;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Tests;
using BeetsMan.Desktop.Views;
using Grpc.Core;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Verifies the local notification edits and explicit reset review from STB07.</summary>
/// <remarks>2026-11-26: Cover FR-SETTINGS-001#ac-precedence and ac-availability at the settings surface.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class NotificationSettingsScreenTests
{
    private static readonly Guid PlanId = Guid.Parse("ce110000-0000-0000-0000-000000000001");

    /// <summary>Checks staged Apply, full preview, cancellation, and the exact confirmed reset.</summary>
    /// <remarks>2026-11-26: Reject immediate edits, omitted reset entries and resetting the wrong revision.</remarks>
    /// <remarks>2026-11-27: Capture production STB07-6 through STB07-8 for TEST-SETTINGS-002.</remarks>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("eager write", "wait for Apply")]
    [InlineData("missing row", "show both local overrides")]
    [InlineData("wrong reset", "use the displayed reset plan")]
    [InlineData("production", null)]
    [Trait("Category", "Integration")]
    public async Task NotificationResetRequiresTheDisplayedPlan(string fixture, string? rejected)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var port = new NotificationPort(fixture == "wrong reset");
            var routes = new RequestDispatcher.Builder()
                .RegisterQuery<GetPreferenceCategory, PreferenceCategorySnapshot>(port)
                .RegisterQuery<GetPreferenceResetPlan, PreferenceResetPlan>(port)
                .RegisterCommand<SetLocalPreferences, PreferenceCategorySnapshot>(port)
                .RegisterCommand<ResetLocalPreferences, PreferenceCategorySnapshot>(port).Build();
            var services = new PresentationServices(routes, new AvaloniaUiScheduler());
            using var model = new SettingsViewModel(services, Guid.NewGuid());
            using var shell = new ShellViewModel(services, Guid.NewGuid());
            var driver = fixture == "production" ? BindProduction(model, shell) : BindMock(model, fixture);
            var window = new Window { Content = driver.Root, Width = 1050, Height = 640 };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                Task Verify() => ObserveAsync(driver, model, port, client, headers, deadline, token, fixture == "production" ? window : null);
                if (rejected is null)
                    await Verify();
                else
                {
                    var error = await Assert.ThrowsAnyAsync<XunitException>(Verify);
                    Assert.Contains(rejected, error.Message, StringComparison.Ordinal);
                }
            }, token);
            return true;
        }, token);
    }

    /// <summary>Binds the same notification and reset scenario to the production Settings view.</summary>
    /// <remarks>2026-11-26: Read the actual toggle, source labels and reviewed values in STB07.</remarks>
    /// <remarks>2026-11-27: Inspect the SCR34 reset table cells for FR-SETTINGS-001#ac-precedence.</remarks>
    private static Driver BindProduction(SettingsViewModel model, ShellViewModel shell)
    {
        var view = new SettingsView(model, shell);
        T Find<T>(string id) where T : Control
        {
            view.UpdateLayout();
            return Assert.Single(view.GetVisualDescendants().OfType<T>(), control => AutomationProperties.GetAutomationId(control) == id);
        }
        string Source(string id) => Find<TextBlock>($"Settings.Notifications.{id}.Source").Text!;
        return new(view, () => Find<ToggleSwitch>("Settings.Notifications.SyncCompleted").IsChecked == true,
            () => Source("SyncCompleted"), () => Source("PeerNeedsAttention"), () => Source("PlaybackErrors"),
            () => Find<Border>("Settings.Notifications.Reset.Dialog").IsEffectivelyVisible,
            () => Find<StackPanel>("Settings.Notifications.Reset.Rows").Children.OfType<Grid>()
                .Select(row => string.Join(' ', row.Children.OfType<TextBlock>().Select(cell => cell.Text))));
    }

    /// <summary>Probes the same actions and resulting states through any driver.</summary>
    /// <remarks>2026-11-27: Retain the acknowledged values and reset review captures for FR-SETTINGS-001#ac-precedence.</remarks>
    /// <remarks>2026-11-27: Compare the setting and inherited source independently of fixture order for TEST-SETTINGS-002.</remarks>
    /// <remarks>2026-12-03: Verify the original switch target dimensions in real settings cards for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    /// <remarks>2026-12-03: Await the completed composition batch before sampling Notification hit targets for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    private static async Task ObserveAsync(Driver driver, SettingsViewModel model, NotificationPort port,
        RemoteControl.RemoteControlClient client, Metadata headers, DateTime deadline, CancellationToken token, Window? capture)
    {
        void Capture(string fileName)
        {
            if (capture is not null)
                RemoteControlIntegrationTests.CaptureEvidence(capture, fileName);
        }

        async Task Click(string id)
        {
            var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
            var control = Assert.Single(tree.Nodes.Where(node => node.IsEnabled && node.IsVisible).Select(node => (node.AutomationId, node.Id)),
                item => item.AutomationId == id);
            var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = control.Id }, headers, deadline, token);
            Assert.True(result.Succeeded, result.Message);
        }
        await Click("Settings.Notifications");
        await Assert.IsAssignableFrom<Task>(model.OpenCategoryCommand.ExecutionTask).WaitAsync(token);
        Assert.Equal(NotificationPreferences.Category, port.Loaded?.CategoryId);
        Assert.False(driver.SyncCompleted());
        Assert.Equal("Local override", driver.SyncSource());
        Assert.Equal("Built-in default", driver.PeerSource());
        if (capture is not null)
        {
            capture.UpdateLayout();
            var composition = ElementComposition.GetElementVisual(capture);
            Assert.NotNull(composition);
            await composition.Compositor.RequestCompositionBatchCommitAsync().Rendered.WaitAsync(TimeSpan.FromSeconds(5), token);
            Capture("stb07-06-notifications.png");
            var cards = capture.GetVisualDescendants().OfType<Border>().Where(card => card.IsEffectivelyVisible).ToArray();
            foreach (var flag in new[] { "SyncCompleted", "PeerNeedsAttention", "PlaybackErrors" })
            {
                var id = $"Settings.Notifications.{flag}";
                var card = Assert.Single(cards, item => AutomationProperties.GetAutomationId(item) == id + ".Card");
                var toggle = Assert.Single(card.GetVisualDescendants().OfType<ToggleSwitch>(), control => AutomationProperties.GetAutomationId(control) == id);
                Assert.True(toggle.IsEffectivelyEnabled, $"Expected the {flag} switch to be enabled before measuring its hit target.");
                var (horizontalHits, verticalHits) = WhitespaceGeometry.ObserveCenterlineHits(toggle, capture);
                WhitespaceAssertions.VerifyNotificationTarget(flag, WhitespaceGeometry.Observe(toggle, capture), horizontalHits, verticalHits);
                Assert.Contains(card.GetVisualDescendants().OfType<TextBlock>(), source => AutomationProperties.GetAutomationId(source) == id + ".Source");
            }
        }
        await Click("Settings.Notifications.SyncCompleted");
        Assert.True(driver.SyncCompleted());
        Assert.True(port.Writes.Count == 0, "A notification edit must wait for Apply.");
        await Click("SCR31.C01");
        await Assert.IsAssignableFrom<Task>(model.ApplyNotificationsCommand.ExecutionTask).WaitAsync(token);
        var written = Assert.Single(port.Writes);
        Assert.Equal(NotificationPreferences.Category, written.CategoryId);
        Assert.Equal(8, written.ExpectedRevision);
        Assert.Equal(NotificationPreferences.SyncCompleted, Assert.Single(written.Changes).Key);
        Assert.Equal(new PreferenceValue.Flag(true), Assert.Single(written.Changes).Value);

        await Click("SCR31.C02");
        await Assert.IsAssignableFrom<Task>(model.PreviewResetCommand.ExecutionTask).WaitAsync(token);
        Assert.Equal(NotificationPreferences.Category, port.Previewed?.CategoryId);
        Assert.True(driver.DialogOpen());
        var rows = driver.Rows().ToArray();
        Assert.True(rows.Length == 2, "The preview must show both local overrides.");
        Assert.Contains(rows, row => row.Contains("Sync completed", StringComparison.Ordinal) && row.Contains("Shared default", StringComparison.Ordinal));
        Assert.Contains(rows, row => row.Contains("Playback errors", StringComparison.Ordinal) && row.Contains("Built-in default", StringComparison.Ordinal));
        Capture("stb07-07-reset-preview.png");
        await Click("SCR34.C02");
        Assert.False(driver.DialogOpen());
        Assert.Empty(port.Resets);
        Assert.Equal("Local override", driver.SyncSource());

        await Click("SCR31.C02");
        await model.PreviewResetCommand.ExecutionTask!.WaitAsync(token);
        await Click("SCR34.C01");
        await Assert.IsAssignableFrom<Task>(model.ConfirmResetCommand.ExecutionTask).WaitAsync(token);
        Assert.True(Assert.Single(port.Resets) == new ResetLocalPreferences(PlanId, 9), "The confirmation must use the displayed reset plan.");
        Assert.False(driver.DialogOpen());
        Assert.True(driver.SyncCompleted());
        Assert.Equal("Shared default", driver.SyncSource());
        Assert.Equal("Built-in default", driver.PlaybackSource());
        Capture("stb07-08-defaults-restored.png");
    }

    /// <summary>Runs independent expected UI state and scripted faulty bindings before product changes.</summary>
    private static Driver BindMock(SettingsViewModel model, string fixture)
    {
        var changed = false;
        Button Action(string id, Func<Task> action)
        {
            var button = new Button { Content = id };
            AutomationProperties.SetAutomationId(button, id);
            button.Click += async (_, _) => await action();
            return button;
        }
        Task Apply() => model.ApplyNotificationsCommand.ExecuteAsync(new(NotificationPreferences.Category,
            ImmutableDictionary<string, PreferenceValue>.Empty.Add(NotificationPreferences.SyncCompleted, new PreferenceValue.Flag(true)), model.Category!.Revision));
        var root = new StackPanel { Children =
            {
                Action("Settings.Notifications", () => model.OpenCategoryCommand.ExecuteAsync(NotificationPreferences.Category)),
                Action("Settings.Notifications.SyncCompleted", () => { changed = true; return fixture == "eager write" ? Apply() : Task.CompletedTask; }),
                Action("SCR31.C01", Apply), Action("SCR31.C02", () => model.PreviewResetCommand.ExecuteAsync(NotificationPreferences.Category)),
                Action("SCR34.C02", () => { model.ResetPlan = null; return Task.CompletedTask; }), Action("SCR34.C01", () => model.ConfirmResetCommand.ExecuteAsync(null))
            } };
        EffectivePreference Read(string key) => model.Category!.Preferences.Single(item => item.Key == key);
        string Source(string key) => Read(key).Source switch
        {
            PreferenceSource.LocalOverride => "Local override", PreferenceSource.HostDefault => "Shared default", _ => "Built-in default"
        };
        return new(root, () => changed || Read(NotificationPreferences.SyncCompleted).Value is PreferenceValue.Flag { Value: true },
            () => Source(NotificationPreferences.SyncCompleted), () => Source(NotificationPreferences.PeerNeedsAttention),
            () => Source(NotificationPreferences.PlaybackErrors), () => model.ResetPlan is not null,
            () => fixture == "missing row" ? ["Sync completed Shared default"] : ["Sync completed Shared default", "Playback errors Built-in default"]);
    }

    private sealed record Driver(Control Root, Func<bool> SyncCompleted, Func<string> SyncSource, Func<string> PeerSource,
        Func<string> PlaybackSource, Func<bool> DialogOpen, Func<IEnumerable<string>> Rows);

    /// <summary>Supplies exact local and shared values and distinct reset receipts.</summary>
    private sealed class NotificationPort(bool wrongPlan) : IQueryHandler<GetPreferenceCategory, PreferenceCategorySnapshot>,
        IQueryHandler<GetPreferenceResetPlan, PreferenceResetPlan>, ICommandHandler<SetLocalPreferences, PreferenceCategorySnapshot>,
        ICommandHandler<ResetLocalPreferences, PreferenceCategorySnapshot>
    {
        private PreferenceCategorySnapshot current = Snapshot(8, false, false);
        internal GetPreferenceCategory? Loaded { get; private set; }
        internal GetPreferenceResetPlan? Previewed { get; private set; }
        internal List<SetLocalPreferences> Writes { get; } = [];
        internal List<ResetLocalPreferences> Resets { get; } = [];

        public Task<Outcome<PreferenceCategorySnapshot>> HandleAsync(GetPreferenceCategory query, RequestContext context, CancellationToken token)
        {
            Loaded = query;
            return Success(current);
        }

        public Task<Outcome<PreferenceResetPlan>> HandleAsync(GetPreferenceResetPlan query, RequestContext context, CancellationToken token)
        {
            Previewed = query;
            var inherited = Snapshot(current.Revision, true, true).Preferences;
            return Success(new PreferenceResetPlan(wrongPlan ? Guid.NewGuid() : PlanId, query.CategoryId, current.Revision,
                [inherited[0], inherited[2]], [current.Preferences[0], current.Preferences[2]], current.HostRevision));
        }

        public Task<Outcome<PreferenceCategorySnapshot>> HandleAsync(SetLocalPreferences command, CommandContext context, CancellationToken token)
        {
            Writes.Add(command);
            current = Snapshot(9, true, false);
            return Success(current);
        }

        public Task<Outcome<PreferenceCategorySnapshot>> HandleAsync(ResetLocalPreferences command, CommandContext context, CancellationToken token)
        {
            Resets.Add(command);
            current = Snapshot(10, true, true);
            return Success(current);
        }

        private static PreferenceCategorySnapshot Snapshot(long revision, bool sync, bool inherited) => new(NotificationPreferences.Category, revision, 3,
            [new(NotificationPreferences.SyncCompleted, new PreferenceValue.Flag(sync), inherited ? PreferenceSource.HostDefault : PreferenceSource.LocalOverride,
                revision, true, false) { SharedDefault = new PreferenceValue.Flag(true) },
             new(NotificationPreferences.PeerNeedsAttention, new PreferenceValue.Flag(true), PreferenceSource.BuiltIn, revision, true, false),
             new(NotificationPreferences.PlaybackErrors, new PreferenceValue.Flag(inherited), inherited ? PreferenceSource.BuiltIn : PreferenceSource.LocalOverride,
                revision, true, false)]);

        private static Task<Outcome<T>> Success<T>(T value) => Task.FromResult<Outcome<T>>(new Outcome<T>.Success(value));
    }
}
