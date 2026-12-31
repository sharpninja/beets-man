using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;

namespace BeetsMan.Desktop.Views;

/// <summary>Displays the local binding table, key capture, and operating-system registration state.</summary>
/// <remarks>2026-11-26: Bind SCR32, SCR33 and STB17 to FR-SETTINGS-001#ac-shortcuts.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed class ShortcutsView : UserControl
{
    private const string KeyGlyph = "M 7,1 A 5,5 0 1 0 9,10 L 12,10 V 13 H 14 V 11 H 16 V 8 H 10 A 5,5 0 0 0 7,1 Z M 5,4 A 1.5,1.5 0 1 1 5,7 A 1.5,1.5 0 0 1 5,4";
    private static readonly ScopeOption[] Scopes =
    [
        new(ShortcutScopes.All, "All scopes"), new(ShortcutScopes.Player, "Player"),
        new(ShortcutScopes.Library, "Library"), new(ShortcutScopes.Dialog, "Active dialog")
    ];
    private static readonly ShortcutRow[] Rows =
    [
        new(ShortcutCatalog.PlayPause, ShortcutScopes.Player, "Play or pause", "Player.PlayPause"),
        new(ShortcutCatalog.OpenLibrary, ShortcutScopes.Player, "Open Library", "Player.OpenLibrary"),
        new(ShortcutCatalog.SearchLibrary, ShortcutScopes.Library, "Focus search", "Library.Search"),
        new(ShortcutCatalog.CloseDialog, ShortcutScopes.Dialog, "Close dialog", "Dialog.Close"),
        new(ShortcutCatalog.ToggleAutoFade, ShortcutScopes.Player, "Toggle auto-fade", "Player.ToggleAutoFade"),
        new(ShortcutCatalog.SkipNext, ShortcutScopes.Player, "Next track", "Player.Next"),
        new(ShortcutCatalog.SkipPrevious, ShortcutScopes.Player, "Previous track", "Player.Previous"),
        new(ShortcutCatalog.Stop, ShortcutScopes.Player, "Stop", "Player.Stop"),
        new(ShortcutCatalog.SearchLibrary, ShortcutScopes.Player, "Search library", "Player.Search")
    ];
    private readonly ShortcutsViewModel model;
    private readonly ShellViewModel shell;
    private readonly ComboBox scope = Named(new ComboBox { ItemsSource = Scopes, SelectedIndex = 0, MinWidth = 150 }, "Shortcuts.Scope");
    private readonly ToggleSwitch system = Named(new ToggleSwitch { OnContent = "On", OffContent = "Off" }, "Shortcuts.SystemPlaybackKeys");
    internal TextBlock PageTitle { get; } = Heading("Shortcuts", 22);
    private readonly TextBlock systemStatus = Named(Message(), "Shortcuts.SystemStatus");
    private readonly TextBlock systemBindingStatus = Message();
    private readonly TextBlock systemGesture = Message();
    private readonly TextBlock feedback = Message();
    private readonly TextBlock capturePrompt = Message();
    private readonly TextBlock capturedValue = Message();
    private readonly TextBlock proposed = Message();
    private readonly TextBlock conflictSummary = Named(Message(), "Shortcuts.Conflict.Summary");
    private readonly TextBox capture = Named(new TextBox { IsReadOnly = true }, "Shortcuts.Capture");
    private readonly Button saveCapture;
    private readonly Button reset;
    private readonly Button cancel;
    private readonly Button chooseAnother;
    private readonly StackPanel capturePane;
    private readonly Control systemRow;
    private readonly List<BindingRow> bindingRows = [];
    private ShortcutRow? selected;
    private Cursor? wait;
    private bool active;
    private bool reopening;

    /// <summary>Builds the approved controls and binds them to the scoped shortcut and shell owners.</summary>
    /// <remarks>2026-12-29: Keep shortcut filters and system keys aligned on the right for TR-SETTINGS-ARCH-001#ac-settings-right-control-layout.</remarks>
    internal ShortcutsView(ShortcutsViewModel model, ShellViewModel shell)
    {
        this.model = model;
        this.shell = shell;
        AutomationProperties.SetAutomationId(this, "Shortcuts.Workspace");
        AutomationProperties.SetName(scope, "Shortcut scope");
        AutomationProperties.SetName(system, "System playback keys");
        AutomationProperties.SetName(capture, "Listening for a shortcut");
        saveCapture = Named(new Button { Content = "Save" }, "Shortcuts.Capture.Save");
        saveCapture.Click += async (_, _) => await SaveCaptureAsync();
        var cancelCapture = Named(new Button { Content = "Cancel", Command = model.CancelCaptureCommand }, "Shortcuts.Capture.Cancel");
        reset = LibraryView.IconButton("Reset shortcut defaults", "SCR32.C02", SettingsView.ResetGlyph, model.ResetBindingsCommand);
        cancel = LibraryView.IconButton("Cancel", "SCR33.C02", CliPlaybackPanel.CloseGlyph, shell.CancelDialogCommand);
        chooseAnother = LibraryView.IconButton("Choose another", "SCR33.C01", KeyGlyph, null);
        chooseAnother.Click += async (_, _) => await ReopenCaptureAsync();
        ConflictDialog = Named(WorkspaceDialog.Frame(new StackPanel
        {
            Children =
            {
                Heading("Shortcut Conflict", 23), proposed, Heading("Gesture already assigned", 15), conflictSummary,
                Message("Current binding remains active until a replacement is confirmed."),
                Actions(cancel, chooseAnother)
            }
        }.WithSpacing(gap: 14), maxWidth: 570, centered: true), "Shortcuts.Conflict");
        ConflictDialog.IsVisible = false;
        var table = DesktopTheme.StyleDataList(new StackPanel()).WithSpacing(gap: 2);
        foreach (var item in Rows)
        {
            var id = "Shortcuts." + item.Id;
            var gesture = Named(Message(), id + ".Gesture");
            var status = Message();
            var button = Named(new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = Cells(Message(item.Label), gesture, Message(ScopeLabel(item.Scope)), status)
            }, id);
            AutomationProperties.SetName(button, item.Label + " in " + ScopeLabel(item.Scope));
            button.Click += (_, _) =>
            {
                selected = item;
                model.CancelCaptureCommand.Execute(null);
                Project();
            };
            var assign = Named(new Button { Content = "Assign", IsVisible = false, Command = model.BeginCaptureCommand,
                CommandParameter = item.Target, VerticalAlignment = VerticalAlignment.Center }, id + ".Assign");
            AutomationProperties.SetName(assign, "Assign " + item.Label);
            Grid.SetColumn(assign, 1);
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { button, assign } }.WithSpacing(columnGap: 8);
            bindingRows.Add(new(item, row, button, assign, gesture, status));
            table.Children.Add(row);
        }
        systemRow = Cells(Message("Play or pause"), systemGesture, Message("System"), systemBindingStatus);
        table.Children.Add(systemRow);
        var actions = new WrapPanel { Children = { scope, reset } }.WithSpacing(itemGap: 8, lineGap: 6);
        var toolbar = WorkspaceChrome.SettingsPageCard("Shortcut bindings", "Shortcuts.BindingsCard", actions);
        capturePane = new StackPanel
        {
            IsVisible = false, Children = { Heading("Listening for a shortcut", 14), capturePrompt, capture, capturedValue,
                Actions(cancelCapture, saveCapture) }
        }.WithSpacing(gap: 5);
        Content = new StackPanel
        {
            Children =
            {
                PageTitle, toolbar,
                Cells(Heading("Command", 13), Heading("Gesture", 13), Heading("Scope", 13), Heading("Status", 13)),
                new ScrollViewer { Content = table, MaxHeight = 295, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto },
                WorkspaceChrome.SettingsPageCard("System playback keys", "Shortcuts.SystemPlaybackKeysCard", system,
                    Message("In-app gestures remain available."), systemStatus),
                capturePane, feedback
            }
        }.WithSpacing(gap: 12);
        scope.SelectionChanged += (_, _) =>
        {
            if (active && scope.SelectedItem is ScopeOption current)
            {
                selected = null;
                model.CancelCaptureCommand.Execute(null);
                Project();
                model.LoadBindingsCommand.Execute(current.Id);
            }
        };
        system.Click += async (_, _) => await ChangeSystemKeysAsync();
        AddHandler(KeyDownEvent, (_, args) => CaptureKey(args), RoutingStrategies.Tunnel, handledEventsToo: true);
        AttachedToVisualTree += (_, _) =>
        {
            model.PropertyChanged += ModelChanged;
            shell.PropertyChanged += ShellChanged;
            Project();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            model.PropertyChanged -= ModelChanged;
            shell.PropertyChanged -= ShellChanged;
            ProjectWait(false);
        };
        IsVisible = false;
        Project();
    }

    /// <summary>Gets the shell-owned SCR33 overlay in the Settings dialog host.</summary>
    internal Border ConflictDialog { get; }

    /// <summary>Starts a fresh scoped read on entry and discards transient capture when leaving Settings.</summary>
    internal void SetActive(bool visible)
    {
        if (active == visible)
            return;
        active = IsVisible = visible;
        if (active && scope.SelectedItem is ScopeOption current)
            model.LoadBindingsCommand.Execute(current.Id);
        else
        {
            if (CurrentConflict is { } overlay && shell.CancelDialogCommand.CanExecute(overlay.OverlayId))
                shell.CancelDialogCommand.Execute(overlay.OverlayId);
            model.CancelCaptureCommand.Execute(null);
        }
        Project();
    }

    private OverlayState? CurrentConflict => shell.State is { Overlays.IsDefaultOrEmpty: false } current &&
        current.Overlays[^1] is { Intent: OverlayIntent.ShortcutConflict } overlay && overlay.OwnerId == model.Scope.OwnerId
            ? overlay : null;

    /// <summary>Consumes captured gestures while keeping the capture controls reachable by Tab.</summary>
    private void CaptureKey(KeyEventArgs args)
    {
        if (!capturePane.IsVisible || args.Key == Key.Tab && args.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift ||
            args.Source is Button && args.KeyModifiers == KeyModifiers.None && args.Key is Key.Enter or Key.Space)
            return;
        args.Handled = true;
        if (ShortcutKeys.FromEvent(args) is not { } gesture || !model.CaptureGestureCommand.CanExecute(gesture))
            return;
        model.CaptureGestureCommand.Execute(gesture);
    }

    private async Task SaveCaptureAsync()
    {
        if (!active || !model.SaveCapturedCommand.CanExecute(null))
            return;
        await model.SaveCapturedCommand.ExecuteAsync(null);
        if (active && model.WinningBinding is not null && CurrentConflict is null)
            await shell.OpenOverlayAsync(model.Scope.OwnerId, new OverlayIntent.ShortcutConflict(), CancellationToken.None);
    }

    /// <summary>Closes the owning conflict and refreshes the same row before collecting its replacement.</summary>
    private async Task ReopenCaptureAsync()
    {
        if (model.CaptureTarget is not { } target || CurrentConflict is not { } opened || !shell.CanClose(opened.OverlayId))
            return;
        reopening = true;
        try
        {
            await shell.CloseDialogCommand.ExecuteAsync(opened.OverlayId);
            if (CurrentConflict is null && active)
                await model.BeginCaptureCommand.ExecuteAsync(target);
        }
        finally { reopening = false; }
    }

    /// <summary>Requests an explicit opt-in and projects the actual registration while the platform resolves it.</summary>
    private async Task ChangeSystemKeysAsync()
    {
        if (model.State is not { } state || model.IsWriting)
            return;
        var enable = !state.GlobalPlaybackKeysEnabled;
        Project();
        await model.SetSystemPlaybackKeysCommand.ExecuteAsync(new SystemShortcutSelection(enable,
            enable ? ShortcutCatalog.DefaultSystemBindings : [], state.SystemRevision));
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs args) => Project();

    private void ShellChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(ShellViewModel.State))
            return;
        if (ConflictDialog.IsVisible && CurrentConflict is null && !reopening)
            model.CancelCaptureCommand.Execute(null);
        Project();
    }

    /// <summary>Projects accepted gestures and keeps local capture and system registration feedback independent.</summary>
    private void Project()
    {
        var state = model.State;
        var scopeId = (scope.SelectedItem as ScopeOption)?.Id ?? ShortcutScopes.All;
        var loaded = state?.Scope == scopeId;
        foreach (var row in bindingRows)
        {
            row.Control.IsVisible = scopeId == ShortcutScopes.All || row.Row.Scope == scopeId;
            row.Button.IsEnabled = loaded && !model.IsWriting;
            var binding = state?.Bindings.FirstOrDefault(item => item.ActionId == row.Row.Action && item.Scope == row.Row.Scope);
            row.Gesture.Text = binding?.Gesture ?? "Unassigned";
            row.Status.Text = binding is null ? null : "Assigned";
            row.Button.Classes.Set("accent", selected == row.Row);
            row.Assign.IsVisible = selected == row.Row;
            row.Assign.IsEnabled = loaded && !model.IsWriting;
            AutomationProperties.SetAutomationId(row.Assign, row.Assign.IsVisible ? "SCR32.C01" : $"Shortcuts.{row.Row.Id}.Assign");
        }
        reset.IsEnabled = loaded && !model.IsWriting;
        scope.IsEnabled = !model.IsWriting;
        system.IsEnabled = loaded && !model.IsWriting;
        system.IsChecked = state?.GlobalPlaybackKeysEnabled == true;
        systemRow.IsVisible = scopeId == ShortcutScopes.All;
        var actualSystem = state is { RegisteredSystemBindings.IsDefaultOrEmpty: false }
            ? state.RegisteredSystemBindings.FirstOrDefault(item => item.ActionId == ShortcutCatalog.PlayPause) : null;
        systemGesture.Text = actualSystem?.SystemTriggerDescription ?? "Media Play/Pause";
        var problem = model.Failure;
        systemStatus.Text = problem?.Code switch
        {
            "system-playback-shortcut-denied" => "The operating system denied registration.",
            "system-playback-shortcuts-unavailable" => "System playback key registration is unavailable.",
            _ => string.Empty
        };
        systemStatus.IsVisible = !string.IsNullOrEmpty(systemStatus.Text);
        systemBindingStatus.Text = actualSystem is not null ? "Registered" :
            problem?.Code == "system-playback-shortcut-denied" ? "Registration denied" : "Off";
        feedback.Text = model.WinningBinding is null && !systemStatus.IsVisible && problem is not null
            ? problem.Code ?? problem.Issues.FirstOrDefault()?.Code : null;
        feedback.IsVisible = !string.IsNullOrEmpty(feedback.Text);

        var openingCapture = !capturePane.IsVisible;
        capturePane.IsVisible = active && model.CaptureTarget is not null && model.PendingAssignment is null;
        capture.IsVisible = capturePane.IsVisible;
        saveCapture.IsEnabled = model.CaptureDraft is not null && !model.IsWriting;
        capturedValue.Text = model.CaptureDraft?.Binding.Gesture;
        capturedValue.IsVisible = !string.IsNullOrEmpty(capturedValue.Text);
        if (capturePane.IsVisible && model.CaptureTarget is { } target)
        {
            capturePrompt.Text = "Press a key combination for " + Label(target.ActionId) + ".";
            capture.PlaceholderText = "Press a key combination";
            if (openingCapture)
                Dispatcher.UIThread.Post(() => { if (capture.IsEffectivelyVisible) capture.Focus(); }, DispatcherPriority.Input);
        }

        var showingConflict = active && CurrentConflict is not null && model.WinningBinding is not null;
        var openingConflict = showingConflict && !ConflictDialog.IsVisible;
        ConflictDialog.IsVisible = showingConflict;
        if (showingConflict && model.WinningBinding is { } winner && model.PendingAssignment is { } pending)
        {
            proposed.Text = $"Assign {pending.Binding.Gesture} to {Label(pending.Binding.ActionId)} in {ScopeLabel(pending.Binding.Scope)}.";
            conflictSummary.Text = $"{winner.Gesture} is assigned to {Label(winner.ActionId)} in this context.";
            cancel.CommandParameter = CurrentConflict!.OverlayId;
            if (openingConflict)
                Dispatcher.UIThread.Post(() => { if (ConflictDialog.IsEffectivelyVisible) cancel.Focus(); }, DispatcherPriority.Input);
        }
        ProjectWait(active && model.IsInteractionBlocked);
    }

    private void ProjectWait(bool blocked)
    {
        if (blocked)
            Cursor = wait ??= new Cursor(StandardCursorType.Wait);
        else if (wait is { } cursor)
        {
            ClearValue(CursorProperty);
            cursor.Dispose();
            wait = null;
        }
    }

    private static string Label(string action) => Rows.FirstOrDefault(item => item.Action == action)?.Label ?? action;
    private static string ScopeLabel(string scopeId) => Scopes.First(option => option.Id == scopeId).Label;
    private static TextBlock Message(string? text = null) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
    private static TextBlock Heading(string text, int size) => new() { Text = text, FontSize = size, FontWeight = FontWeight.SemiBold };
    private static T Named<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }
    private static StackPanel Actions(params Control[] controls)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom }.WithSpacing(gap: 8);
        row.Children.AddRange(controls);
        return row;
    }
    private static Grid Cells(params Control[] cells)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("2*,1.15*,1*,1.15*") }.WithSpacing(columnGap: 8);
        for (var index = 0; index < cells.Length; index++)
        {
            Grid.SetColumn(cells[index], index);
            grid.Children.Add(cells[index]);
        }
        return grid;
    }

    private sealed record ScopeOption(string Id, string Label)
    {
        public override string ToString() => Label;
    }
    private sealed record ShortcutRow(string Action, string Scope, string Label, string Id)
    {
        internal ShortcutTarget Target => new(Action, Scope);
    }
    private sealed record BindingRow(ShortcutRow Row, Control Control, Button Button, Button Assign, TextBlock Gesture, TextBlock Status);
}
