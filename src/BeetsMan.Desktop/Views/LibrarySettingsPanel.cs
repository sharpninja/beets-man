using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;

namespace BeetsMan.Desktop.Views;

/// <summary>Shows local storage, the acknowledged host import defaults, and host setup.</summary>
/// <remarks>2026-11-26: Bind SCR29 and SCR35 for FR-CONFIG-001#ac-defaults and FR-BEETS-001#ac-open.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed class LibrarySettingsPanel
{
    private const string BehaviorKey = "behavior";
    private static readonly ImportBehavior[] Behaviors =
    [
        new("keep-tags", "Keep existing tags"),
        new("review-suggested-matches", "Review suggested matches")
    ];
    private readonly SettingsViewModel settings;
    private readonly MetadataSourcesSettingsPanel metadataSources;
    private readonly NativeImportSettingsPanel nativeImports;
    private readonly NativeCatalogSetupPanel nativeSetup;
    private readonly ShellViewModel shell;
    private readonly HostLibraryViewModel? host;
    private readonly TextBlock import = Named(new TextBlock { TextWrapping = TextWrapping.Wrap }, "Settings.Library.ImportBehavior");
    private readonly TextBlock hostConfiguration = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock setupStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock role = new();
    private readonly RadioButton existingOption = new() { Content = "Open existing library", GroupName = "HostLibrarySetup" };
    internal TextBlock PageTitle { get; } = Heading("Library settings", 22);
    private readonly RadioButton initializeOption = new() { Content = "Initialize a library", GroupName = "HostLibrarySetup" };
    private readonly TextBox configPath = ReadOnly("HostLibrary.Setup.ConfigurationPath");
    private readonly TextBox musicRoot = ReadOnly("HostLibrary.Setup.MusicRoot");
    private readonly TextBox catalogPath = ReadOnly("HostLibrary.Setup.Catalog");
    private readonly ComboBox behavior = Named(new ComboBox { ItemsSource = Behaviors, MinWidth = 220 }, "Settings.Library.BehaviorChoice");
    private readonly Button view;
    private readonly Button edit;
    private readonly Button save;
    private readonly Button cancelEdit;
    private readonly Button open;
    private readonly Button initialize;
    private readonly Button close;
    private readonly Border editor;
    private HostLibraryConfiguration? editBaseline;
    private bool loadingSummary;
    private bool loadingSetup;
    private bool setupReady;
    private Cursor? wait;

    /// <summary>Creates the panel using the active workspace's effective paths and optional host owner.</summary>
    internal LibrarySettingsPanel(SettingsViewModel settings, ShellViewModel shell, BootstrapSettings storage, bool hasHost,
        Action? openDiscLookup = null, Action? openGuidedImport = null, Action? openTrackLookup = null, Action? backToMediaSources = null)
    {
        this.settings = settings;
        this.shell = shell;
        host = hasHost ? settings.ImportDefaultsEditor : null;
        var local = new StackPanel
        {
            Children =
            {
                Heading("Storage on this desktop", 15),
                PathCard("Local Music Root", "Settings.Library.MusicRoot", storage.MusicRoot),
                PathCard("Catalog cache", "Settings.Library.Catalog", storage.DatabasePath),
                new TextBlock { Text = "Path changes apply after restart.", TextWrapping = TextWrapping.Wrap }
            }
        }.WithSpacing(gap: 8);
        view = Action("View configuration", "SCR29.C01", "F0 M 2,1 H 11 L 15,5 V 16 H 2 Z M 4,5 H 9 V 7 H 4 Z M 4,9 H 13 V 11 H 4 Z M 4,12 H 11 V 14 H 4 Z", ShowSetupAsync);
        edit = Action("Edit import defaults", "SCR29.C02", "M 2,10 L 11,1 L 15,5 L 6,14 L 1,15 Z", EditAsync);
        save = Action("Save import defaults", "Settings.Library.SaveImportDefaults", SettingsView.CheckGlyph, SaveAsync);
        cancelEdit = Action("Cancel edit", "Settings.Library.CancelImportDefaults", SettingsView.ResetGlyph, () =>
        {
            editBaseline = null;
            Project();
            return Task.CompletedTask;
        });
        AutomationProperties.SetName(behavior, "Import behavior");
        var editorActions = new WrapPanel { Children = { behavior, cancelEdit, save } }.WithSpacing(itemGap: 8, lineGap: 6);
        behavior.SelectionChanged += (_, _) => Project();
        editor = WorkspaceChrome.SettingCard("Edit import behavior", "Settings.Library.ImportDefaultsEditor", editorActions);
        var hostImport = new StackPanel
        {
            Children =
            {
                Heading("Host import", 15),
                status,
                WorkspaceChrome.SettingCard("Import behavior", "Settings.Library.ImportBehaviorCard", edit, import),
                editor,
                WorkspaceChrome.SettingCard("Host beets configuration", "Settings.Library.HostConfigurationCard", view, hostConfiguration)
            }
        }.WithSpacing(gap: 8);
        nativeImports = new NativeImportSettingsPanel(settings);
        nativeSetup = new NativeCatalogSetupPanel(settings, storage.MusicRoot);
        metadataSources = new(settings, shell, openDiscLookup, openGuidedImport, openTrackLookup, backToMediaSources);
        Pane = Named(new StackPanel
        {
            IsVisible = false,
            Children = { PageTitle, metadataSources.Card, local, nativeSetup.Card, nativeImports.Card, hostImport }
        }.WithSpacing(gap: 14),
            "Settings.Library.Pane");

        open = Action("Open library", "SCR35.C01", SettingsView.CheckGlyph, OpenExistingAsync);
        initialize = Action("Initialize library", "SCR35.C02", "M 6,1 H 9 V 6 H 14 V 9 H 9 V 14 H 6 V 9 H 1 V 6 H 6 Z", InitializeAsync);
        close = Action("Close setup", "HostLibrary.Setup.Close", "M 2,0 L 8,6 L 14,0 L 16,2 L 10,8 L 16,14 L 14,16 L 8,10 L 2,16 L 0,14 L 6,8 L 0,2 Z", CloseAsync);
        var setup = new StackPanel { Children = { Heading("Library Setup", 26), existingOption,
            Field("Host configuration path", configPath), initializeOption, Fields(Field("Host music directory", musicRoot), Field("Host catalog", catalogPath)),
            role, setupStatus, Actions(close, initialize, open) } }.WithSpacing(gap: 12);
        Setup = Named(WorkspaceDialog.Frame(new ScrollViewer { Content = setup }, maxWidth: 730, centered: true), "HostLibrary.Setup");
        Setup.IsVisible = false;
        Pane.AttachedToVisualTree += (_, _) =>
        {
            if (host is not null)
                host.PropertyChanged += HostChanged;
            Project();
        };
        Pane.DetachedFromVisualTree += (_, _) =>
        {
            if (host is not null)
                host.PropertyChanged -= HostChanged;
            ProjectWait(false);
        };
        Project();
    }

    /// <summary>Gets the Settings category panel.</summary>
    internal StackPanel Pane { get; }

    /// <summary>Gets the window-owned setup review.</summary>
    internal Border Setup { get; }
    internal Border NativeImportReview => nativeImports.Review;
    internal Border NativeSetupReview => nativeSetup.Review;

    /// <summary>Projects the current route and refreshes the summary on entry.</summary>
    internal void SetActive(bool active)
    {
        metadataSources.SetActive(active);
        nativeImports.SetActive(active);
        nativeSetup.SetActive(active);
        if (Pane.IsVisible != active)
        {
            Pane.IsVisible = active;
            editBaseline = null;
            if (active && CurrentOverlay() is null && !loadingSummary)
                _ = RefreshSummaryAsync();
        }
        Project();
    }

    /// <summary>Reads the host profile without writing anything or activating host controls locally.</summary>
    private async Task RefreshSummaryAsync()
    {
        if (host is null)
            return;
        loadingSummary = true;
        Project();
        try { await host.OpenConfigurationCommand.ExecuteAsync(null); }
        finally
        {
            loadingSummary = false;
            Project();
        }
    }

    /// <summary>Reviews both host snapshots in the same shell-owned SCR35 overlay.</summary>
    private async Task ShowSetupAsync()
    {
        if (host is null || CurrentOverlay() is not null || loadingSetup)
            return;
        editBaseline = null;
        setupReady = false;
        loadingSetup = true;
        try
        {
            await shell.OpenOverlayAsync(host.Scope.OwnerId, new OverlayIntent.HostLibrarySetup(), CancellationToken.None);
            if (CurrentOverlay() is not { } overlay || !Pane.IsEffectivelyVisible)
                return;
            await host.OpenLibraryCommand.ExecuteAsync(null);
            if (host.Failure is not null || CurrentOverlay()?.OverlayId != overlay.OverlayId)
                return;
            await host.OpenConfigurationCommand.ExecuteAsync(null);
            setupReady = host.Failure is null && CurrentOverlay()?.OverlayId == overlay.OverlayId;
        }
        finally
        {
            loadingSetup = false;
            Project();
            if (Setup.IsEffectivelyVisible)
                (open.IsEnabled ? open : initialize.IsEnabled ? initialize : close).Focus();
        }
    }

    /// <summary>Rechecks the existing catalog while the same review remains open, then returns to the Library.</summary>
    private async Task OpenExistingAsync()
    {
        if (host is null || !open.IsEnabled || CurrentOverlay() is not { } overlay)
            return;
        loadingSetup = true;
        Project();
        try
        {
            await host.OpenLibraryCommand.ExecuteAsync(null);
            if (host.Failure is null && host.Library is { IsInitialized: true, IsOnline: true })
                await EnterLibraryAsync(overlay);
        }
        finally
        {
            loadingSetup = false;
            Project();
        }
    }

    /// <summary>Submits only the displayed provisioned profile at the matching host revision.</summary>
    private async Task InitializeAsync()
    {
        if (host is null || !initialize.IsEnabled || CurrentOverlay() is not { } overlay || host.Configuration is not { } profile)
            return;
        await host.InitializeLibraryCommand.ExecuteAsync(profile.Settings);
        if (host.Failure is null && host.Library is { IsInitialized: true, IsOnline: true })
            await EnterLibraryAsync(overlay);
        Project();
    }

    private async Task EnterLibraryAsync(OverlayState overlay)
    {
        if (shell.State?.Route.Workspace != Workspace.LibrarySettings || CurrentOverlay()?.OverlayId != overlay.OverlayId)
            return;
        await shell.CloseDialogCommand.ExecuteAsync(overlay.OverlayId);
        if (shell.Failure is null)
            await shell.NavigateCommand.ExecuteAsync(new(Workspace.Library));
    }

    private Task CloseAsync() => CurrentOverlay() is { } current ? shell.CancelDialogCommand.ExecuteAsync(current.OverlayId) : Task.CompletedTask;

    /// <summary>Stages the currently acknowledged setting after refreshing its host revision.</summary>
    private async Task EditAsync()
    {
        if (host is null || !edit.IsEnabled)
            return;
        await settings.EditImportDefaultsCommand.ExecuteAsync(null);
        if (!Pane.IsEffectivelyVisible || host.Failure is not null || host.Configuration is not { CanEdit: true } profile)
            return;
        behavior.SelectedItem = CurrentBehavior(profile);
        editBaseline = profile;
        Project();
        behavior.Focus();
    }

    /// <summary>Saves the input while preserving every other field of the reviewed host profile.</summary>
    private async Task SaveAsync()
    {
        if (host is null || !save.IsEnabled || editBaseline is not { } baseline || behavior.SelectedItem is not ImportBehavior choice)
            return;
        await host.ApplyConfigurationCommand.ExecuteAsync(baseline.Settings with { ImportDefaults = baseline.Settings.ImportDefaults.SetItem(BehaviorKey, choice.Value) });
        if (host.Failure is null && host.Configuration?.Revision > baseline.Revision)
            editBaseline = null;
        Project();
    }

    private void Project()
    {
        var configured = host?.Configuration;
        var library = host?.Library;
        var working = host?.IsWriting == true;
        var overlay = CurrentOverlay();
        Setup.IsVisible = Pane.IsVisible && overlay is not null;
        import.Text = CurrentBehavior(configured)?.Label ?? string.Empty;
        hostConfiguration.Text = configured?.Settings.ConfigurationPath ?? string.Empty;
        var failed = host?.Failure;
        var failure = failed?.Issues.FirstOrDefault()?.Code ?? failed?.Code;
        status.Text = host is null ? "No host connection is configured." : loadingSummary ? "Loading host configuration…" : failure ?? string.Empty;
        status.IsVisible = status.Text.Length > 0;
        view.IsEnabled = host is not null && !loadingSummary && !working;
        edit.IsEnabled = !working && !loadingSummary && configured is { CanEdit: true };
        editor.IsVisible = editBaseline is not null;
        behavior.IsEnabled = !working;
        cancelEdit.IsEnabled = !working;
        save.IsEnabled = !working && editBaseline is not null && editBaseline == configured && behavior.SelectedItem is ImportBehavior selected &&
            selected != CurrentBehavior(configured);

        configPath.Text = setupReady ? configured?.Settings.ConfigurationPath : null;
        musicRoot.Text = setupReady ? configured?.Settings.SourceMusicRoot : null;
        catalogPath.Text = setupReady ? configured?.Settings.CatalogPath : null;
        role.Text = !setupReady || library is not { IsOnline: true } ? string.Empty :
            library.CanEdit ? "Connected as Library operator" : "Connected with read-only access";
        var sameRevision = library?.Revision == configured?.Revision;
        setupStatus.Text = loadingSetup ? "Checking host library…" : failure ??
            (setupReady && !sameRevision ? "Host configuration changed. Reopen setup to review it." : string.Empty);
        setupStatus.IsVisible = setupStatus.Text.Length > 0;
        var ready = setupReady && !loadingSetup && !working && library is { IsOnline: true } && sameRevision;
        existingOption.IsEnabled = open.IsEnabled = ready && library?.IsInitialized == true;
        initializeOption.IsEnabled = initialize.IsEnabled = ready && library is { IsInitialized: false, CanEdit: true } && configured is { CanEdit: true };
        existingOption.IsChecked = library?.IsInitialized == true;
        initializeOption.IsChecked = !existingOption.IsChecked;
        close.IsEnabled = !working;
        ProjectWait(Pane.IsEffectivelyVisible && (loadingSetup || host?.IsInteractionBlocked == true));
    }

    private void ProjectWait(bool blocked)
    {
        if (blocked)
        {
            wait ??= new Cursor(StandardCursorType.Wait);
            Pane.Cursor = Setup.Cursor = wait;
        }
        else if (wait is { } cursor)
        {
            Pane.ClearValue(InputElement.CursorProperty);
            Setup.ClearValue(InputElement.CursorProperty);
            cursor.Dispose();
            wait = null;
        }
    }

    private OverlayState? CurrentOverlay() => shell.State is { Overlays.IsDefaultOrEmpty: false } current &&
        current.Overlays[^1] is { Intent: OverlayIntent.HostLibrarySetup } overlay && overlay.OwnerId == host?.Scope.OwnerId ? overlay : null;
    private void HostChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args) => Project();
    private static ImportBehavior? CurrentBehavior(HostLibraryConfiguration? current) =>
        Behaviors.FirstOrDefault(item => item.Value == current?.Settings.ImportDefaults.GetValueOrDefault(BehaviorKey));
    private static TextBlock Heading(string title, int size) => new() { Text = title, FontSize = size, FontWeight = FontWeight.SemiBold };
    private static TextBox ReadOnly(string id, string? text = null) => Named(new TextBox { Text = text, IsReadOnly = true }, id);
    private static StackPanel Field(string label, Control control) => new StackPanel() { Children = { Heading(label, 14), control } }.WithSpacing(gap: 4);
    private static Border PathCard(string title, string id, string path)
    {
        var field = ReadOnly(id, path);
        field.Width = 320;
        field.TextWrapping = TextWrapping.Wrap;
        AutomationProperties.SetName(field, title);
        return WorkspaceChrome.SettingCard(title, id + "Card", field);
    }

    private static StackPanel Actions(params Control[] controls)
    {
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right }.WithSpacing(gap: 8);
        actions.Children.AddRange(controls);
        return actions;
    }

    private static Grid Fields(Control left, Control right)
    {
        var fields = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), Children = { left, right } }.WithSpacing(columnGap: 14);
        Grid.SetColumn(right, 1);
        return fields;
    }

    private static Button Action(string label, string id, string glyph, Func<Task> run)
    {
        var button = LibraryView.IconButton(label, id, glyph, null);
        button.Click += async (_, _) => await run();
        return button;
    }

    private static T Named<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }

    private sealed record ImportBehavior(string Value, string Label)
    {
        public override string ToString() => Label;
    }
}
