using System.Collections.Immutable;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Presentation;

namespace BeetsMan.Desktop.Views;

/// <summary>Stages notification changes locally and reviews the exact overrides before resetting them.</summary>
/// <remarks>2026-11-26: Bind STB07 and SCR31/SCR34 to FR-SETTINGS-001#ac-precedence and ac-availability.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed class NotificationSettingsPanel
{
    private static readonly FlagDefinition[] Definitions =
    [
        new(NotificationPreferences.SyncCompleted, "SyncCompleted", "Sync completed", "Notify when a transfer finishes", 152),
        new(NotificationPreferences.PeerNeedsAttention, "PeerNeedsAttention", "Peer needs attention", "Notify when a share or folder fails", 182),
        new(NotificationPreferences.PlaybackErrors, "PlaybackErrors", "Playback errors", "Notify when an engine cannot play a track", 150)
    ];

    private readonly SettingsViewModel model;
    private readonly Dictionary<string, PreferenceValue> pending = new(StringComparer.Ordinal);
    private readonly FlagControls[] flags;
    private readonly StackPanel resetRows = DesktopTheme.StyleDataList(new StackPanel()).WithSpacing(gap: 12);
    internal TextBlock PageTitle { get; } = Heading("Notifications", 22);
    private readonly TextBlock resetTitle = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock resetStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button apply;
    private readonly Button reset;
    private readonly Button confirm;
    private readonly Button cancel;
    private PreferenceCategorySnapshot? accepted;
    private PreferenceResetPlan? displayedReset;

    /// <summary>Creates the Notifications pane and its scoped, explicitly confirmed reset dialog.</summary>
    /// <remarks>2026-11-27: Use the approved SCR34 review columns and compact modal for FR-SETTINGS-001#ac-precedence.</remarks>
    /// <remarks>2026-12-29: Keep notification toggles on the right for TR-SETTINGS-ARCH-001#ac-settings-right-control-layout.</remarks>
    internal NotificationSettingsPanel(SettingsViewModel model)
    {
        this.model = model;
        apply = LibraryView.IconButton("Apply notification settings", "SCR31.C01", SettingsView.CheckGlyph, null);
        reset = LibraryView.IconButton("Review reset of notification overrides", "SCR31.C02", SettingsView.ResetGlyph, null);
        confirm = LibraryView.IconButton("Reset reviewed notification overrides", "SCR34.C01", SettingsView.ResetGlyph, model.ConfirmResetCommand);
        cancel = LibraryView.IconButton("Cancel reset", "SCR34.C02", "M 1,2 L 2,1 L 7,6 L 12,1 L 13,2 L 8,7 L 13,12 L 12,13 L 7,8 L 2,13 L 1,12 L 6,7 Z", null);
        apply.Click += async (_, _) => await SaveAsync();
        cancel.Click += (_, _) => model.ResetPlan = null;
        AutomationProperties.SetAutomationId(resetRows, "Settings.Notifications.Reset.Rows");

        var table = new StackPanel().WithSpacing(gap: 12);
        flags = Definitions.Select(definition => AddFlag(table, definition)).ToArray();
        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { reset, apply } }.WithSpacing(gap: 8, margin: WorkspaceChrome.SettingsFooterMargin);
        Pane = new StackPanel { Children = { PageTitle, table, toolbar } }.WithSpacing(gap: 14);
        AutomationProperties.SetAutomationId(Pane, "Settings.Notifications.Pane");

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancel, confirm } }.WithSpacing(gap: 8);
        var headings = ResetRow("Override", "Local value", "After reset", isHeading: true);
        AutomationProperties.SetAutomationId(headings, "Settings.Notifications.Reset.Headers");
        var tableReview = new StackPanel { Children = { headings, resetRows } }.WithSpacing(gap: 8);
        var scroller = new ScrollViewer { Content = tableReview, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 220 };
        var dialog = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto,Auto"), Children = { Heading("Confirm Reset", 26), resetTitle, scroller, resetStatus, actions } }.WithSpacing(rowGap: 11);
        Grid.SetRow(resetTitle, 1);
        Grid.SetRow(scroller, 2);
        Grid.SetRow(resetStatus, 3);
        Grid.SetRow(actions, 4);
        ResetDialog = WorkspaceDialog.Frame(dialog, maxWidth: 612, centered: true);
        AutomationProperties.SetAutomationId(ResetDialog, "Settings.Notifications.Reset.Dialog");
        reset.Click += async (_, _) =>
        {
            await model.PreviewResetCommand.ExecuteAsync(NotificationPreferences.Category);
            Project();
            if (ResetDialog.IsVisible)
                cancel.Focus();
        };
        ResetDialog.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape && cancel.IsEnabled)
            {
                model.ResetPlan = null;
                args.Handled = true;
            }
        };
        Project();
    }

    /// <summary>Gets the editable category pane.</summary>
    internal Control Pane { get; }

    /// <summary>Gets the reset review surface for the Settings modal host.</summary>
    internal Border ResetDialog { get; }

    /// <summary>Shows the active values and sources, retaining staged input until a write is acknowledged.</summary>
    internal void Project()
    {
        var current = model.Category is { CategoryId: NotificationPreferences.Category } category ? category : null;
        if (current is not null)
        {
            if (accepted is not null && accepted.Revision != current.Revision)
                pending.Clear();
            accepted = current;
        }
        Pane.IsVisible = current is not null;
        foreach (var row in flags)
        {
            var preference = Read(current, row.Definition.Key);
            var value = pending.GetValueOrDefault(row.Definition.Key) ?? preference?.Value;
            row.Toggle.IsChecked = value is PreferenceValue.Flag { Value: true };
            row.Toggle.IsEnabled = preference is { CanEditLocal: true } && !model.IsWriting;
            row.Source.Text = SettingsView.DisplaySource(preference?.Source);
        }
        apply.IsEnabled = current is not null && pending.Count > 0 && !model.IsWriting;
        reset.IsEnabled = current?.Preferences.Any(preference => preference.Source == PreferenceSource.LocalOverride) == true && !model.IsWriting;
        var plan = current is not null && model.ResetPlan is { CategoryId: NotificationPreferences.Category } review ? review : null;
        if (displayedReset != plan)
            ProjectReset(plan);
        ResetDialog.IsVisible = current is not null && plan is not null;
        cancel.IsEnabled = !model.IsInteractionBlocked;
        confirm.IsEnabled = model.ConfirmResetCommand.CanExecute(null);
        var failure = model.Failure;
        resetStatus.Text = failure is null ? string.Empty : failure.Issues.FirstOrDefault()?.Code ?? failure.Code ?? "The reset could not be applied.";
    }

    /// <summary>Mounts a notification switch and its preference source inside a settings card.</summary>
    /// <remarks>2026-12-03: Preserve the historical switch target widths across card layouts for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    private FlagControls AddFlag(Panel panel, FlagDefinition item)
    {
        var id = $"Settings.Notifications.{item.Id}";
        var toggle = new ToggleSwitch
        {
            OnContent = "On",
            OffContent = "Off",
            MinWidth = item.MinimumTargetWidth,
            Background = Brushes.Transparent
        };
        var source = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(toggle, id);
        AutomationProperties.SetName(toggle, item.Name);
        AutomationProperties.SetAutomationId(source, id + ".Source");
        toggle.Click += (_, _) => Stage(item.Key);
        panel.Children.Add(WorkspaceChrome.SettingsPageCard(item.Name, id + ".Card", toggle,
            new TextBlock { Text = item.Description, TextWrapping = TextWrapping.Wrap }, source));
        return new(item, toggle, source);
    }

    private void Stage(string key)
    {
        if (Read(accepted, key) is not { CanEditLocal: true, Value: PreferenceValue.Flag initial } || model.IsWriting)
            return;
        var current = pending.GetValueOrDefault(key) as PreferenceValue.Flag ?? initial;
        var next = new PreferenceValue.Flag(!current.Value);
        if (next == initial)
            pending.Remove(key);
        else
            pending[key] = next;
        Project();
    }

    private async Task SaveAsync()
    {
        if (accepted is not { } current || model.IsWriting || pending.Count == 0)
            return;
        await model.ApplyNotificationsCommand.ExecuteAsync(new(NotificationPreferences.Category,
            pending.ToImmutableDictionary(StringComparer.Ordinal), current.Revision));
        Project();
    }

    /// <summary>Displays the exact reviewed local and inherited values as separate table cells.</summary>
    /// <remarks>2026-11-27: Compare the user-visible outcome and source in SCR34 for FR-SETTINGS-001#ac-precedence.</remarks>
    private void ProjectReset(PreferenceResetPlan? plan)
    {
        displayedReset = plan;
        resetRows.Children.Clear();
        if (plan is null)
            return;
        resetTitle.Text = $"{plan.Inherited.Length} local overrides will be cleared on this desktop.";
        var rows = plan.Inherited
            .Select(inherited => (Caption: Definitions.FirstOrDefault(definition => definition.Key == inherited.Key)?.Name ?? inherited.Key, Inherited: inherited))
            .OrderBy(row => row.Caption, StringComparer.Ordinal);
        foreach (var (caption, inherited) in rows)
        {
            var local = plan.Local.IsDefaultOrEmpty ? null : plan.Local.FirstOrDefault(item => item.Key == inherited.Key);
            resetRows.Children.Add(ResetRow(caption, FlagValue(local?.Value),
                $"{FlagValue(inherited.Value)} · {SettingsView.DisplaySource(inherited.Source)}"));
        }
    }

    /// <summary>Uses the same wrapping columns for the heading and every reset row.</summary>
    /// <remarks>2026-11-27: Keep all reviewed values readable when SCR34 is narrow for FR-SETTINGS-001#ac-precedence.</remarks>
    private static Grid ResetRow(string label, string current, string inherited, bool isHeading = false)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("4*,2*,4*"), MinHeight = 22 }.WithSpacing(columnGap: 12);
        AddCell(label, 0);
        AddCell(current, 1);
        AddCell(inherited, 2);
        return row;

        void AddCell(string text, int column)
        {
            var cell = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap,
                FontWeight = isHeading ? FontWeight.SemiBold : FontWeight.Normal };
            Grid.SetColumn(cell, column);
            row.Children.Add(cell);
        }
    }

    private static EffectivePreference? Read(PreferenceCategorySnapshot? category, string key) => category?.Preferences.FirstOrDefault(item => item.Key == key);
    private static string FlagValue(PreferenceValue? value) => value switch { PreferenceValue.Flag { Value: true } => "On", PreferenceValue.Flag => "Off", _ => "Unavailable" };
    private static TextBlock Heading(string text, int size) => new() { Text = text, FontSize = size, FontWeight = FontWeight.SemiBold };

    private sealed record FlagDefinition(string Key, string Id, string Name, string Description, double MinimumTargetWidth);
    private sealed record FlagControls(FlagDefinition Definition, ToggleSwitch Toggle, TextBlock Source);
}
