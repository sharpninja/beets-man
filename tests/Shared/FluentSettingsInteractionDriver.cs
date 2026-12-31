using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Extensions;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using BeetsMan.Host.Contracts.V1;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Xunit;
using Contract = BeetsMan.Desktop.Tests.FluentSettingsLayoutAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Runs the responsive Settings workflow in a mounted headless or native window.</summary>
/// <remarks>2026-11-28: Share the exact observation and RemoteControl action sequence for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
internal static class FluentSettingsInteractionDriver
{
    /// <summary>Identifies the inert versions installed before exercising the package table.</summary>
    internal static IReadOnlyList<string> FixtureVersions { get; } = ["1.0.0", "1.1.0"];

    /// <summary>Installs two inert fixture packages and adds a diagnostic to the isolated test profile.</summary>
    /// <remarks>2026-11-28: Supply the same inputs to both settings compositions for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    internal static async Task SeedTablesAsync(DesktopStartup desktop, DesktopStartupState ready, IReadOnlyList<string> archives,
        CancellationToken token)
    {
        var packages = Assert.IsType<LocalPluginPackages>(ready.PluginPackages);
        var dispatcher = Assert.IsAssignableFrom<IRequestDispatcher>(ready.Workspace);
        var request = new RequestContext(Guid.NewGuid(), null);
        foreach (var archive in archives)
        {
            var selection = packages.SelectPackage(archive);
            Assert.IsType<Outcome<PluginState>.Success>(await dispatcher.SendAsync(new InstallPluginPackage(selection),
                new(request, Guid.NewGuid()), token));
        }

        desktop.FaultLogger.LogWarning(new EventId(9201), "Settings table test event");
    }

    /// <summary>Applies the same assertions to a mounted workspace with a known connection and permission state.</summary>
    /// <remarks>2026-11-28: Set an isolated light system theme for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    internal static async Task VerifyRoutes(Window window, DesktopPresentation models, bool connectedOperator,
        RemoteControl.RemoteControlClient client, Metadata headers, CancellationToken token, Action<string>? report,
        Action<string>? capture = null)
    {
        var application = Assert.IsAssignableFrom<Avalonia.Application>(Avalonia.Application.Current);
        var originalTheme = application.RequestedThemeVariant;
        application.RequestedThemeVariant = ThemeVariant.Light;
        try
        {
            await VerifyProjectedRoutes(window, models, connectedOperator, client, headers, token, report, capture);
        }
        finally
        {
            application.RequestedThemeVariant = originalTheme;
        }
    }

    /// <summary>Observes selected routes, then exercises Appearance at the current viewport.</summary>
    /// <remarks>2026-11-28: Wait for the visible transition after cross-route navigation for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    /// <remarks>2026-11-28: Bind the proven Appearance interaction checks to the responsive workspace for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    /// <remarks>2026-11-28: Operate each dedicated table in both mounted compositions for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    /// <remarks>2026-11-28: Wait for the registered Library summary before observing the operator action.</remarks>
    /// <remarks>2026-11-28: Report the verified logical client size consistently on fractional-scale Windows displays.</remarks>
    /// <remarks>2026-12-26: TEST-SETTINGS-002#ac-fluent-settings-desktop records the reset plan, dialog visibility, focus and navigation state when Appearance Reset Cancel exceeds its deadline. It observes the original action without clicking again.</remarks>
    private static async Task VerifyProjectedRoutes(Window window, DesktopPresentation models, bool connectedOperator,
        RemoteControl.RemoteControlClient client, Metadata headers, CancellationToken token, Action<string>? report, Action<string>? capture)
    {
        await Click("Workspace.Settings");
        await models.Shell.NavigateCommand.ExecutionTask!.WaitAsync(token);
        await Settle();
        var navigation = Find<Grid>("Settings.Navigation");
        var toggle = Find<Button>("Settings.Categories");
        var buttons = navigation.GetVisualDescendants().OfType<Button>()
            .Where(button => !ReferenceEquals(button, toggle) &&
                AutomationProperties.GetAutomationId(button)?.StartsWith("Settings.", StringComparison.Ordinal) == true)
            .ToArray();
        var foundClippedReset = false;
        foreach (var dark in new[] { false, true })
        {
            await Resize(1280, 800);
            await Click("Settings.Appearance");
            await models.Settings.OpenCategoryCommand.ExecutionTask!.WaitAsync(token);
            await Settle();
            var picker = await Action("Settings.Appearance.Theme", waitForAvailability: true);
            var selected = await client.SetPropertyAsync(new SetPropertyRequest
            {
                NodeId = picker.Id,
                PropertyName = "SelectedIndex",
                Value = (dark ? 1 : 0).ToString(CultureInfo.InvariantCulture)
            }, headers, DateTime.UtcNow.AddSeconds(5), token);
            Assert.True(selected.Succeeded, selected.Message);
            if (models.Settings.AppearanceDraft is not null)
            {
                await Click("SCR28.C01");
                await models.Settings.ApplyAppearanceCommand.ExecutionTask!.WaitAsync(token);
            }
            foreach (var (width, height) in new[] { (700, 480), (1007, 680), (1008, 680), (1280, 800) })
            {
                await Resize(width, height);
                foreach (var route in Contract.Routes)
                {
                    var toggleVisible = toggle.IsEffectivelyVisible;
                    if (toggleVisible && !buttons.Any(button => button.IsEffectivelyVisible))
                    {
                        await Click("Settings.Categories");
                        await Settle();
                    }
                    var order = buttons.Where(button => button.IsEffectivelyVisible)
                        .Select(button => AutomationProperties.GetAutomationId(button) ?? "").ToArray();
                    await Click(route.AutomationId);
                    if (models.Shell.NavigateCommand.ExecutionTask is { } navigationDone)
                        await navigationDone.WaitAsync(token);
                    if (models.Settings.OpenCategoryCommand.ExecutionTask is { } preferenceRead)
                        await preferenceRead.WaitAsync(token);
                    if (route.Category is "Library" && models.HostLibrary.OpenConfigurationCommand.ExecutionTask is { } libraryRead)
                        await libraryRead.WaitAsync(token);
                    var control = Find<Control>(route.PrimaryControl);
                    var enabledAfterLibraryRead = route.Category is "Library" && connectedOperator ? control : null;
                    var heading = await ObserveHeading(route.PageHeading ?? route.Category, toggleVisible, enabledAfterLibraryRead);
                    var observation = new Contract.Observation(order, toggleVisible,
                        buttons.Any(button => button.IsEffectivelyVisible), heading?.Text ?? "", heading?.IsFocused == true,
                        window.ActualThemeVariant == ThemeVariant.Dark, control.IsEffectivelyEnabled, control.Bounds.Width,
                        SizeInsideClips(control, window).Width);
                    report?.Invoke(
                        $"{route.Category} at {width} × {height}, expected dark={dark}, observed {observation}.");
                    Contract.Verify(width, route, dark, connectedOperator, observation);
                    VerifyRightSideControls(window, report);
                    switch (route.Category)
                    {
                        case "Appearance":
                            foundClippedReset |= await VerifyAppearanceInteraction();
                            break;
                        case "Shortcuts":
                            await VerifyShortcuts();
                            break;
                        case "Plugins":
                            await VerifyPlugins();
                            break;
                        case "Diagnostics":
                            await VerifyDiagnostics();
                            break;
                    }
                }
            }
        }
        Assert.True(foundClippedReset, "The responsive views must include a reset action initially below the fold.");

        T Find<T>(string id) where T : Control => Assert.Single(window.GetVisualDescendants().OfType<T>(),
            control => AutomationProperties.GetAutomationId(control) == id);

        /// <summary>Stages and applies spacing, then scrolls to a reviewed reset and dismisses it through the real controls.</summary>
        /// <remarks>2026-11-28: Exercise the same Appearance states as the independent fixtures for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
        /// <remarks>2026-11-28: Reject a real stale write, observe feedback in the current viewport, and retry through the same action.</remarks>
        async Task<bool> VerifyAppearanceInteraction()
        {
            const string applyId = "Settings.Appearance.ApplyWhitespace";
            const string reviewId = "Settings.Appearance.ReviewReset";
            const string cancelId = "Settings.Appearance.CancelReset";
            var model = models.Settings;
            var picker = Find<ComboBox>("Settings.Appearance.Whitespace");
            var card = Find<Border>("Settings.Appearance.WhitespaceCard");
            var apply = Find<Button>(applyId);
            var review = Find<Button>(reviewId);
            var cancel = Find<Button>(cancelId);
            var dialog = Find<Border>("Settings.Appearance.ResetDialog");
            var feedback = Find<TextBlock>("Settings.Status");
            var shellNavigation = Find<Grid>("Workspace.Navigation");
            var scroll = Assert.Single(review.GetVisualAncestors().OfType<ScrollViewer>());
            scroll.Offset = default;
            await Settle();
            var initial = Density();
            await SelectIndex("Settings.Appearance.Whitespace", 2);
            var staged = Density();
            var actualTheme = window.ActualThemeVariant;
            var currentTheme = Assert.IsType<PreferenceValue.Text>(model.EffectiveAppearance?.Value);
            var revision = Assert.IsType<PreferenceEdit>(model.WhitespaceDraft).Revision;

            // Change the local revision through the same store without introducing a theme change in this scenario.
            var changed = await WriteTheme(new(currentTheme.Value == SharedLibraryDefaults.Dark
                ? SharedLibraryDefaults.FollowSystem : SharedLibraryDefaults.Dark), revision);
            var restored = await WriteTheme(currentTheme, changed.Revision);
            Assert.True(restored.Revision > revision, "The competing theme writes must advance the local Appearance revision.");
            await Reveal(apply);
            await ApplyDensity();
            var conflict = new Contract.DensityConflict(Density(), model.WhitespaceDraft?.Revision ?? -1, model.Failure?.Code,
                feedback.IsEffectivelyVisible ? feedback.Text : null, feedback.Bounds.Height,
                feedback.IsEffectivelyVisible ? SizeInsideClips(feedback, window).Height : 0, actualTheme == window.ActualThemeVariant);
            CaptureMinimum("appearance-failed-apply");
            var retryVisible = SizeInsideClips(apply, window).Height >= apply.Bounds.Height - 0.5;
            await ApplyDensity();
            Contract.VerifyDensityConflict(staged, conflict, feedback.IsEffectivelyVisible);
            Assert.True(retryVisible, "The retry action must remain in the current viewport.");
            var applied = Density();
            Contract.VerifyDensityApply(initial, staged, applied);

            var before = SizeInsideClips(review, window).Height;
            var initialOffset = scroll.Offset.Y;
            review.BringIntoView();
            await Settle();
            var access = new Contract.VerticalAccess(review.Bounds.Height, before,
                SizeInsideClips(review, window).Height, initialOffset, scroll.Offset.Y);
            Contract.VerifyVerticalAccess(access);
            await Click(reviewId);
            await model.PreviewResetCommand.ExecutionTask!.WaitAsync(token);
            await Settle();
            var opened = Reset();
            CaptureMinimum("appearance-reset");
            try
            {
                await Click(cancelId);
            }
            catch (RpcException error) when (error.StatusCode == StatusCode.DeadlineExceeded && !token.IsCancellationRequested)
            {
                // Observe the state already on the UI thread. Reissuing Cancel could hide a late first action.
                throw new TimeoutException(
                    $"Reset Cancel exceeded its RemoteControl deadline at {ViewportText()} in {window.ActualThemeVariant}. " +
                    $"Plan present: {model.ResetPlan is not null}. Dialog visible: {dialog.IsEffectivelyVisible}. " +
                    $"Cancel focused: {cancel.IsFocused}. Navigation enabled: {shellNavigation.IsEffectivelyEnabled}.", error);
            }
            await Settle();
            var dismissed = Reset();
            Contract.VerifyResetCancel(applied, opened, dismissed, Density());
            report?.Invoke(
                $"Appearance interactions at {ViewportText()}, theme {window.ActualThemeVariant}: {initial}, {staged}, {conflict}, {applied}, {access}, {opened}, {dismissed}.");

            picker.BringIntoView();
            await Settle();
            await SelectIndex("Settings.Appearance.Whitespace", 1);
            await ApplyDensity();
            Assert.Equal(AppearancePreferences.Normal, Density().Accepted);
            return access.VisibleBefore < access.Height - 0.5;

            Contract.DensityState Density()
            {
                var current = Assert.IsType<EffectivePreference>(model.EffectiveWhitespace);
                return new(Assert.IsType<PreferenceValue.Text>(current.Value).Value,
                    (model.WhitespaceDraft?.Value as PreferenceValue.Text)?.Value, current.Revision,
                    card.Padding.Left, apply.IsEffectivelyEnabled);
            }

            Contract.ResetReview Reset() => new(dialog.IsEffectivelyVisible, cancel.IsFocused,
                shellNavigation.IsEffectivelyEnabled,
                (model.ResetPlan?.Inherited.SingleOrDefault(preference =>
                    preference.Key.Equals(AppearancePreferences.Whitespace, StringComparison.Ordinal))?.Value as PreferenceValue.Text)?.Value);

            async Task<EffectivePreference> WriteTheme(PreferenceValue.Text value, long expectedRevision)
            {
                var result = await models.Services.Dispatcher.SendAsync(new SetLocalOverride(AppearancePreferences.Theme, value, expectedRevision),
                    new(models.Services.NewRequest(), Guid.NewGuid()), token);
                return Assert.IsType<Outcome<EffectivePreference>.Success>(result).Value;
            }

            async Task ApplyDensity()
            {
                await Click(applyId);
                await model.ApplyWhitespaceCommand.ExecutionTask!.WaitAsync(token);
                await Settle();
            }
        }

        /// <summary>Selects a row and exercises actual capture state without typing a gesture.</summary>
        /// <remarks>2026-11-28: Bind the shared shortcut selection checks for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
        async Task VerifyShortcuts()
        {
            const string rowId = "Shortcuts.Player.PlayPause";
            const string reassignId = "SCR32.C01";
            var model = models.Shortcuts;
            await model.LoadBindingsCommand.ExecutionTask!.WaitAsync(token);
            var row = Find<Button>(rowId);
            var gesture = Assert.Single(row.GetVisualDescendants().OfType<TextBlock>(),
                item => AutomationProperties.GetAutomationId(item) == rowId + ".Gesture").Text;
            // Route activation cancels capture. Filtering the same table clears any prior row selection.
            await SelectIndex("Shortcuts.Scope", 1);
            await model.LoadBindingsCommand.ExecutionTask!.WaitAsync(token);
            await Settle();
            var initiallyEnabled = window.GetVisualDescendants().OfType<Button>().Any(button =>
                AutomationProperties.GetAutomationId(button) == reassignId && button.IsEffectivelyVisible && button.IsEffectivelyEnabled);
            await Reveal(row);
            await Click(rowId);
            await Reveal(Find<Button>(reassignId));
            await Click(reassignId);
            await model.BeginCaptureCommand.ExecutionTask!.WaitAsync(token);
            await Settle();
            var capture = Find<TextBox>("Shortcuts.Capture");
            var target = model.CaptureTarget;
            var focused = capture.IsEffectivelyVisible && capture.IsFocused;
            CaptureMinimum("shortcuts-capture");
            await Reveal(row);
            await Click(rowId);
            await Settle();
            Contract.VerifyShortcutSelection(new(gesture, initiallyEnabled, target?.ActionId, target?.Scope, focused,
                !capture.IsEffectivelyVisible && model.CaptureTarget is null));
            await SelectIndex("Shortcuts.Scope", 0);
            await model.LoadBindingsCommand.ExecutionTask!.WaitAsync(token);
            await Settle();
            ReportTable("Shortcuts");
        }

        /// <summary>Changes the selected package version, opens its review, and cancels it.</summary>
        /// <remarks>2026-11-28: Bind the shared package selection checks for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
        async Task VerifyPlugins()
        {
            var model = models.Extensions;
            await model.LoadCommand.ExecutionTask!.WaitAsync(token);
            await Settle();
            var identity = Find<TextBlock>("Plugins.Selected.Identity");
            await ClickPackage("1.0.0");
            var first = identity.Text;
            await ClickPackage("1.1.0");
            var second = identity.Text;
            var enable = Find<Button>("SCR22.C02").IsEffectivelyEnabled;
            await Reveal(Find<Button>("Plugins.ReviewTrust"));
            await Click("Plugins.ReviewTrust");
            await Settle();
            var review = Find<Border>("Plugins.TrustReview");
            Assert.True(review.IsEffectivelyVisible);
            var reviewed = Find<TextBlock>("Plugins.Trust.Identity").Text;
            CaptureMinimum("plugins-trust");
            foreach (var id in new[] { "SCR23.C01", "SCR23.C02" })
            {
                var action = Find<Button>(id);
                var visible = SizeInsideClips(action, window).Height;
                Contract.VerifyVerticalAccess(new(action.Bounds.Height, visible, visible, 0, 0));
            }
            await Reveal(Find<Button>("SCR23.C02"));
            await Click("SCR23.C02");
            await Settle();
            Contract.VerifyPackageSelection(new(first, second, reviewed, enable, !review.IsEffectivelyVisible,
                Find<TextBlock>("Plugins.Selected.Trust").Text));
            ReportTable("Plugins");

            async Task ClickPackage(string version)
            {
                var id = "Plugins.Package.example.visualizer." + version;
                await Reveal(Find<Button>(id));
                await Click(id);
            }
        }

        /// <summary>Filters the actual diagnostic rows, selects the wanted event, and clears the filter.</summary>
        /// <remarks>2026-11-28: Bind the shared diagnostics selection checks for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
        async Task VerifyDiagnostics()
        {
            var model = models.Diagnostics;
            await model.LoadCommand.ExecutionTask!.WaitAsync(token);
            await Settle();
            var categories = Find<ComboBox>("Diagnostics.Category");
            var grid = Find<DataGrid>("Diagnostics.Events");
            var before = Events().Length;
            var values = Assert.IsType<string[]>(categories.ItemsSource);
            var selected = Array.IndexOf(values, "Desktop.Lifetime");
            Assert.True(selected > 0, "The test event's category must be selectable.");
            await Reveal(categories);
            await SelectIndex("Diagnostics.Category", selected);
            await model.LoadCommand.ExecutionTask!.WaitAsync(token);
            await Settle();
            var filtered = Events();
            var filter = model.Filter.Category;
            await SelectIndex("Diagnostics.Events", 0);
            var row = Assert.Single(grid.GetVisualDescendants().OfType<DataGridRow>(), item => item.IsEffectivelyVisible && item.IsSelected);
            await Reveal(row);
            var detail = Find<TextBlock>("Diagnostics.EventDetails");
            await Reveal(detail);
            var visibleDetail = detail.Text;
            CaptureMinimum("diagnostics-detail");
            await Reveal(Find<Button>("SCR03.C02"));
            await Click("SCR03.C02");
            await model.ClearFilterCommand.ExecutionTask!.WaitAsync(token);
            await Settle();
            Contract.VerifyDiagnosticsSelection(new(filter, filtered.Select(item => item.Code).ToArray(), visibleDetail,
                model.Filter.Category, before, Events().Length));
            ReportTable("Diagnostics");

            DiagnosticEntry[] Events() => Assert.IsAssignableFrom<IEnumerable<DiagnosticEntry>>(grid.ItemsSource).ToArray();
        }

        void CaptureMinimum(string state)
        {
            if (Math.Abs(window.ClientSize.Width - 700) < 0.5)
                capture?.Invoke($"{state}-{window.ActualThemeVariant.ToString().ToLowerInvariant()}");
        }

        async Task Resize(int width, int height)
        {
            window.Width = width;
            window.Height = height;
            var deadline = DateTime.UtcNow.AddSeconds(5);
            do
            {
                await Settle();
                if (Math.Abs(window.ClientSize.Width - width) < 0.5 && Math.Abs(window.ClientSize.Height - height) < 0.5)
                {
                    report?.Invoke(FormattableString.Invariant(
                        $"Verified Settings client size at {width} × {height}: {window.ClientSize.Width:G17} × {window.ClientSize.Height:G17}."));
                    return;
                }
                await Task.Delay(25, token);
            } while (DateTime.UtcNow < deadline);
            Assert.Fail($"The Settings client did not reach {width} × {height}. Actual size: {window.ClientSize}.");
        }

        void ReportTable(string category) => report?.Invoke(
            $"Table interactions for {category} at {ViewportText()}, theme {window.ActualThemeVariant}.");

        string ViewportText() => FormattableString.Invariant($"{window.ClientSize.Width:F0} × {window.ClientSize.Height:F0}");

        async Task Reveal(Control action)
        {
            action.BringIntoView();
            await Settle();
            var visible = SizeInsideClips(action, window);
            Assert.True(action.Bounds.Height > 0 && visible.Height >= action.Bounds.Height - 0.5,
                $"Action {AutomationProperties.GetAutomationId(action)} must fit vertically at {window.Width} × {window.Height}.");
        }

        async Task SelectIndex(string id, int index)
        {
            var node = await Action(id, waitForAvailability: true);
            var response = await client.SetPropertyAsync(new SetPropertyRequest
            {
                NodeId = node.Id, PropertyName = "SelectedIndex", Value = index.ToString(CultureInfo.InvariantCulture)
            }, headers, DateTime.UtcNow.AddSeconds(5), token);
            Assert.True(response.Succeeded, response.Message);
            await Settle();
        }

        async Task<TextBlock?> ObserveHeading(string text, bool compact, Control? enabledAfterLibraryRead)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (true)
            {
                await Settle();
                var heading = window.FocusManager?.GetFocusedElement() as TextBlock;
                if ((heading is { IsFocused: true } && heading.Text == text &&
                    enabledAfterLibraryRead?.IsEffectivelyEnabled != false &&
                    buttons.Any(button => button.IsEffectivelyVisible) != compact) || DateTime.UtcNow >= deadline)
                    return heading;
                await Task.Delay(25, token);
            }
        }

        async Task<TreeNode> Action(string id, bool waitForAvailability = false)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            TreeSnapshot snapshot;
            TreeNode[] matching;
            while (true)
            {
                snapshot = await ReadSnapshotAsync(client, headers, token);
                matching = snapshot.Nodes.Where(item => item.AutomationId == id).ToArray();
                if (!waitForAvailability || matching.Length > 1 ||
                    matching is [{ IsVisible: true, IsEnabled: true }] || DateTime.UtcNow >= deadline)
                    break;
                await Task.Delay(25, token);
            }
            Assert.True(matching.Length == 1, $"Expected one {id} action at {window.Width} × {window.Height}, found {matching.Length}. " +
                $"Settings actions: {string.Join(", ", snapshot.Nodes.Where(item => item.AutomationId.StartsWith("Settings.", StringComparison.Ordinal)).Select(item => item.AutomationId))}.");
            var node = matching[0];
            Assert.True(node.IsVisible && node.IsEnabled,
                $"The {id} action must be available at {window.Width} × {window.Height}. Visible={node.IsVisible}. Enabled={node.IsEnabled}. " +
                $"Category={models.Settings.Category?.CategoryId}. Writing={models.Settings.IsWriting}. Failure={models.Settings.Failure?.Code}.");
            return node;
        }

        async Task Click(string id)
        {
            var node = await Action(id);
            var response = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, DateTime.UtcNow.AddSeconds(5), token);
            Assert.True(response.Succeeded, response.Message);
        }

        async Task Settle()
        {
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
        }
    }

    /// <summary>Checks the mounted Settings card actions against their row's inner right edge.</summary>
    /// <remarks>2026-12-29: Exercise both card layouts for TEST-SETTINGS-002#ac-settings-right-control-alignment-regression.</remarks>
    private static void VerifyRightSideControls(Window window, Action<string>? report)
    {
        var current = window.GetVisualDescendants().OfType<Control>().ToArray();
        foreach (var card in current.OfType<Border>())
        {
            var id = AutomationProperties.GetAutomationId(card);
            if (!card.IsEffectivelyVisible || id is null ||
                !(id.StartsWith("Settings.", StringComparison.Ordinal) || id.StartsWith("Plugins.", StringComparison.Ordinal) ||
                  id.StartsWith("Shortcuts.", StringComparison.Ordinal)) ||
                card.Child is not Grid { Children: [StackPanel, { } actions] } row ||
                !actions.IsEffectivelyVisible || actions is Border { Child: null })
                continue;
            Contract.VerifyRightAligned(row.Bounds.Width, actions.Bounds.Left, actions.Bounds.Right, id);
            report?.Invoke(FormattableString.Invariant(
                $"Settings right edge {window.ClientSize.Width:0.##} × {window.ClientSize.Height:0.##} · {id} · row={row.Bounds.Width:0.##} · action right={actions.Bounds.Right:0.##}"));
            if (actions is ToggleSwitch toggle)
                VerifyVisibleSwitchRightEdge(toggle, row, id);
        }

        foreach (var (cardId, buttonId) in new[]
            {
                ("Settings.Playback.TargetCard", "Settings.Playback.ReloadPolicy"),
                ("Settings.Notifications.SyncCompleted.Card", "SCR31.C01")
            })
        {
            var card = current.OfType<Border>().SingleOrDefault(control => AutomationProperties.GetAutomationId(control) == cardId);
            var action = current.OfType<Button>().SingleOrDefault(control => AutomationProperties.GetAutomationId(control) == buttonId);
            if (card is { IsEffectivelyVisible: true, Child: Grid row } && action is { IsEffectivelyVisible: true })
                VerifyControlRightEdge(action, row, buttonId);
        }
    }

    /// <summary>Checks the visible Fluent switch and its state text independently from the hit area.</summary>
    /// <remarks>2026-12-29: Bind the visible bounds to TEST-SETTINGS-002#ac-settings-right-control-alignment-regression.</remarks>
    internal static void VerifyVisibleSwitchRightEdge(ToggleSwitch toggle, Grid row, string label)
    {
        var hit = Assert.Single(toggle.GetVisualDescendants().OfType<Grid>(), grid => grid.Name is "SwitchAreaGrid");
        var visible = Assert.IsType<Grid>(hit.GetVisualParent());
        VerifyControlRightEdge(visible, row, label + " visible switch");
    }

    /// <summary>Checks controls in separate rows against the Settings card's right edge.</summary>
    /// <remarks>2026-12-29: Compare switch and footer control coordinates for TEST-SETTINGS-002#ac-settings-right-control-alignment-regression.</remarks>
    internal static void VerifyControlRightEdge(Control control, Grid row, string label)
    {
        var left = Assert.IsType<Point>(control.TranslatePoint(default, row)).X;
        Contract.VerifyRightAligned(row.Bounds.Width, left, left + control.Bounds.Width, label);
    }

    /// <summary>Reads the Settings tree with one bounded retry when a resize delays a snapshot.</summary>
    /// <remarks>2026-12-04: Reuse the native read retry for TEST-SETTINGS-002 without retrying any action.</remarks>
    internal static async Task<TreeSnapshot> ReadSnapshotAsync(RemoteControl.RemoteControlClient client, Metadata headers, CancellationToken token)
    {
        Task<TreeSnapshot> Read() => client.GetSnapshotAsync(new GetSnapshotRequest(), headers,
            DateTime.UtcNow.AddSeconds(15), token).ResponseAsync;

        try
        {
            return await Read();
        }
        catch (RpcException error) when (error.StatusCode == StatusCode.DeadlineExceeded && !token.IsCancellationRequested)
        {
            return await Read();
        }
    }

    /// <summary>Measures the effective horizontal and vertical intersection with the viewport clips.</summary>
    /// <remarks>2026-11-28: Distinguish effective visibility from on-screen reach for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    internal static Size SizeInsideClips(Control control, Window window)
    {
        var origin = control.TranslatePoint(default, window) ?? throw new InvalidOperationException("The control is not mounted.");
        var left = origin.X;
        var right = left + control.Bounds.Width;
        var top = origin.Y;
        var bottom = top + control.Bounds.Height;
        foreach (var ancestor in control.GetVisualAncestors().Where(item => item.ClipToBounds || ReferenceEquals(item, window)))
        {
            var clip = ancestor.TranslatePoint(default, window) ?? throw new InvalidOperationException("The clip is not mounted.");
            left = Math.Max(left, clip.X);
            right = Math.Min(right, clip.X + ancestor.Bounds.Width);
            top = Math.Max(top, clip.Y);
            bottom = Math.Min(bottom, clip.Y + ancestor.Bounds.Height);
        }
        return new(Math.Max(0, right - left), Math.Max(0, bottom - top));
    }
}
