using System.Collections.Immutable;
using System.ComponentModel;
using System.Windows.Input;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Views;

/// <summary>Displays acknowledged desktop preferences and an isolated preview for theme changes.</summary>
/// <remarks>2026-11-26: Bind STB07 and the local restart switch for FR-SETTINGS-001#ac-precedence and FR-PLAYER-001#ac-resume-playback-after-restart.</remarks>
/// <remarks>2026-11-26: Host the SCR22 and SCR23 Plugins route for FR-PLUGINS-001#ac-manage.</remarks>
/// <remarks>2026-11-27: Distinguish the draft, local override, and shared theme in STB07 for FR-SETTINGS-001#ac-precedence.</remarks>
/// <remarks>2026-11-27: Stage and apply the three desktop spacing choices for FR-SETTINGS-001#ac-ui-whitespace.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
/// <remarks>2026-11-28: Keep failed saves visible outside the scroll column and explain Appearance retry for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
internal sealed class SettingsView : UserControl
{
    internal const string CheckGlyph = "M 1,6 L 5,10 L 12,2 L 14,4 L 5,13 L 0,8 Z";
    internal const string ResetGlyph = "M 7,0 L 1,5 L 7,9 V 6 H 10 C 15,6 15,13 10,13 H 5 V 15 H 10 C 18,15 18,4 10,4 H 7 Z";
    private static readonly AppearanceOption[] Themes = [new(SharedLibraryDefaults.FollowSystem, "Follow system"), new(SharedLibraryDefaults.Dark, "Dark")];
    private static readonly AppearanceOption[] Densities =
    [new(AppearancePreferences.Minimal, "Minimal"), new(AppearancePreferences.Normal, "Normal"), new(AppearancePreferences.Spacious, "Spacious")];
    private readonly SettingsViewModel model;
    private readonly ShellViewModel shell;
    private readonly ToggleSwitch resume = new() { OnContent = "On", OffContent = "Off" };
    private readonly TextBlock resumeSource = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ToggleSwitch processingBypass = new() { OnContent = "On", OffContent = "Off" };
    private readonly TextBlock processingStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock playbackDescription = new() { Text = "This desktop only", TextWrapping = TextWrapping.Wrap };
    private readonly ComboBox theme = new() { ItemsSource = Themes, MinWidth = 190 };
    private readonly ComboBox whitespace = new() { ItemsSource = Densities, MinWidth = 190 };
    private readonly TextBlock themeSource = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock whitespaceStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock appliedTheme = new();
    private readonly TextBlock previewTheme = new();
    private readonly ThemeVariantScope preview = new();
    private readonly TextBlock feedback = new() { TextWrapping = TextWrapping.Wrap };
    private readonly NotificationSettingsPanel notifications;
    private readonly CliPlaybackPanel? engines;
    private readonly DiagnosticsView? diagnostics;
    private readonly PluginsView? plugins;
    private readonly ShortcutsView? shortcuts;
    private readonly LibrarySettingsPanel? library;
    private readonly StackPanel playbackPane;
    private readonly StackPanel appearancePane;
    private readonly Grid settingsLayout;
    private readonly TextBlock pageHeading = Heading("Settings", 29);
    private readonly Dictionary<string, Button> categoryButtons = new(StringComparer.Ordinal);
    private readonly ToggleButton? categoryToggle;
    private readonly ScrollViewer? categoryList;
    private string? selectedCategory;
    private readonly Button applyTheme;
    private readonly Button inheritTheme;
    private readonly Button applyWhitespace;
    private readonly Button reviewAppearanceReset;
    private readonly Button cancelAppearanceReset;
    private readonly Border appearanceResetDialog;
    private readonly TextBlock appearanceResetChanges = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock appearanceResetStatus = new() { TextWrapping = TextWrapping.Wrap };
    private Cursor? wait;
    private bool projecting;

    private readonly NativePlaybackSettingsPanel nativePlayback;

    internal Control? CategoryNavigation { get; }

    /// <summary>Connects the window route and approved categories to their existing Toolkit command owner.</summary>
    /// <remarks>2026-11-26: Host the engine catalog and review in the same Playback category for FR-CLI-001#ac-profiles and ac-switch.</remarks>
    /// <remarks>2026-11-26: Host SCR32 and the shell-owned SCR33 overlay for FR-SETTINGS-001#ac-shortcuts.</remarks>
    /// <remarks>2026-11-26: Compose SCR29 and its SCR35 overlay for FR-BEETS-001#ac-open.</remarks>
    /// <remarks>2026-12-29: Keep the Playback card controls aligned at compact widths for TR-SETTINGS-ARCH-001#ac-settings-right-control-layout.</remarks>
    internal SettingsView(SettingsViewModel model, ShellViewModel shell, CliPlaybackViewModel? cli = null, PlaybackViewModel? player = null,
        Func<Guid, CatalogRow?>? findTrack = null, DiagnosticsViewModel? diagnostics = null, PluginsView? plugins = null,
        ShortcutsViewModel? shortcuts = null, BootstrapSettings? storage = null, bool hasHost = false, bool sharedNavigation = false,
        Action? openDiscLookup = null, Action? openGuidedImport = null, Action? openTrackLookup = null, Action? backToMediaSources = null)
    {
        this.model = model;
        this.shell = shell;
        this.plugins = plugins;
        AutomationProperties.SetAutomationId(this, "Settings.Workspace");
        AutomationProperties.SetAutomationId(resume, "Settings.Playback.Resume");
        AutomationProperties.SetName(resume, "Resume playback after restart");
        AutomationProperties.SetAutomationId(resumeSource, "Settings.Playback.ResumeSource");
        AutomationProperties.SetAutomationId(processingBypass, "Settings.Playback.OutputProcessing.Bypass");
        AutomationProperties.SetName(processingBypass, "Request system audio processing bypass");
        AutomationProperties.SetAutomationId(processingStatus, "Settings.Playback.OutputProcessing.Status");
        AutomationProperties.SetAutomationId(playbackDescription, "Settings.Playback.ResumeScope");
        AutomationProperties.SetAutomationId(theme, "Settings.Appearance.Theme");
        AutomationProperties.SetName(theme, "Theme");
        AutomationProperties.SetAutomationId(whitespace, "Settings.Appearance.Whitespace");
        AutomationProperties.SetName(whitespace, "UI whitespace");
        AutomationProperties.SetAutomationId(themeSource, "Settings.Appearance.Source");
        AutomationProperties.SetAutomationId(appliedTheme, "Settings.Appearance.Effective");
        AutomationProperties.SetAutomationId(previewTheme, "Settings.Appearance.Preview");
        AutomationProperties.SetAutomationId(feedback, "Settings.Status");
        AutomationProperties.SetAutomationId(pageHeading, "Settings.Heading");

        var back = new Button { Content = "Library", Command = shell.NavigateCommand, CommandParameter = new WorkspaceRoute(Workspace.Library) };
        AutomationProperties.SetAutomationId(back, "Settings.Back");
        var categories = new List<Button>();
        if (storage is not null)
        {
            library = new LibrarySettingsPanel(model, shell, storage, hasHost, openDiscLookup, openGuidedImport, openTrackLookup, backToMediaSources);
            categories.Add(RouteButton("Library", Workspace.LibrarySettings));
        }
        categories.Add(CategoryButton("Playback", PlaybackPreferences.Category));
        categories.Add(CategoryButton("Appearance", AppearancePreferences.Category));
        categories.Add(CategoryButton("Notifications", NotificationPreferences.Category));
        if (shortcuts is not null)
        {
            this.shortcuts = new ShortcutsView(shortcuts, shell);
            categories.Add(RouteButton("Shortcuts", Workspace.Shortcuts));
        }
        if (plugins is not null)
            categories.Add(RouteButton("Plugins", Workspace.Extensions));
        if (diagnostics is not null)
        {
            this.diagnostics = new DiagnosticsView(diagnostics) { IsVisible = false };
            categories.Add(RouteButton("Diagnostics", Workspace.Diagnostics));
        }
        if (sharedNavigation)
        {
            var links = new StackPanel().WithSpacing(gap: 3);
            links.Children.AddRange(categories);
            var toggle = new ToggleButton { Content = "Settings categories", IsVisible = false, HorizontalAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetAutomationId(toggle, "Settings.Categories");
            var list = new ScrollViewer
            {
                Content = links, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            toggle.PropertyChanged += (_, args) =>
            {
                if (args.Property == ToggleButton.IsCheckedProperty)
                    list.IsVisible = !toggle.IsVisible || toggle.IsChecked == true;
            };
            var navigation = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), Children = { toggle, list } }
                .WithSpacing(margin: new Thickness(0, 6, 0, 0), rowGap: 6);
            Grid.SetRow(list, 1);
            AutomationProperties.SetAutomationId(navigation, "Settings.Navigation");
            AutomationProperties.SetName(navigation, "Settings categories");
            categoryToggle = toggle;
            categoryList = list;
            CategoryNavigation = navigation;
        }
        var resumeCard = WorkspaceChrome.SettingsPageCard("Resume playback after restart", "Settings.Playback.ResumeCard",
            resume, playbackDescription, resumeSource);
        var refreshOutput = new Button { Content = "Check audio output" };
        AutomationProperties.SetAutomationId(refreshOutput, "Settings.Playback.OutputProcessing.Refresh");
        refreshOutput.Click += async (_, _) => await model.ReadOutputProcessingCommand.ExecuteAsync(null);
        var processingCard = WorkspaceChrome.SettingsPageCard("System audio processing", "Settings.Playback.OutputProcessing",
            processingBypass, processingStatus, refreshOutput);
        nativePlayback = new(model);
        playbackPane = new StackPanel { Children = { resumeCard, processingCard, nativePlayback.Pane } }.WithSpacing(gap: 10);
        if (cli is not null && player is not null)
        {
            engines = new CliPlaybackPanel(cli, player, findTrack ?? (_ => null));
            playbackPane.Children.Add(engines);
        }
        applyTheme = LibraryView.IconButton("Apply theme", "SCR28.C01", CheckGlyph, model.ApplyAppearanceCommand);
        inheritTheme = LibraryView.IconButton("Inherit theme", "SCR28.C02", ResetGlyph, model.InheritAppearanceCommand);
        applyWhitespace = LibraryView.IconButton("Apply UI whitespace", "Settings.Appearance.ApplyWhitespace", CheckGlyph, model.ApplyWhitespaceCommand);
        reviewAppearanceReset = LibraryView.IconButton("Review Appearance reset", "Settings.Appearance.ReviewReset", ResetGlyph,
            model.PreviewResetCommand);
        reviewAppearanceReset.CommandParameter = AppearancePreferences.Category;
        cancelAppearanceReset = LibraryView.IconButton("Cancel reset", "Settings.Appearance.CancelReset",
            "M 1,2 L 2,1 L 7,6 L 12,1 L 13,2 L 8,7 L 13,12 L 12,13 L 7,8 L 2,13 L 1,12 L 6,7 Z", null);
        appearanceResetDialog = CreateAppearanceResetDialog();
        appearancePane = Appearance();
        notifications = new NotificationSettingsPanel(model);
        var body = new StackPanel { MaxWidth = 1080, Children =
            { pageHeading, playbackPane, appearancePane, notifications.Pane } }.WithSpacing(gap: 16);
        if (!sharedNavigation)
        {
            var categoryButtons = new WrapPanel().WithSpacing(itemGap: 10, lineGap: 6);
            categoryButtons.Children.AddRange(categories);
            body.Children.Insert(0, categoryButtons);
        }
        if (library is not null)
            body.Children.Add(library.Pane);
        if (this.diagnostics is not null)
            body.Children.Add(this.diagnostics);
        if (plugins is not null)
            body.Children.Add(plugins);
        if (this.shortcuts is not null)
            body.Children.Add(this.shortcuts);
        settingsLayout = new Grid { RowDefinitions = new RowDefinitions("Auto,*") }.WithSpacing(rowGap: 14, margin: new Thickness(22));
        var toolbar = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Children = { back, feedback } }
            .WithSpacing(columnGap: 12);
        feedback.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(feedback, 1);
        settingsLayout.Children.Add(toolbar);
        var scroll = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetRow(scroll, 1);
        settingsLayout.Children.Add(scroll);
        var dialogs = new List<Control> { notifications.ResetDialog, appearanceResetDialog };
        if (engines is not null)
        {
            dialogs.Add(engines.Editor);
            dialogs.Add(engines.Review);
        }
        if (plugins is not null)
            dialogs.Add(plugins.TrustDialog);
        if (this.shortcuts is not null)
            dialogs.Add(this.shortcuts.ConflictDialog);
        if (library is not null)
        {
            dialogs.Add(library.Setup);
            dialogs.Add(library.NativeImportReview);
            dialogs.Add(library.NativeSetupReview);
        }
        Content = WorkspaceDialog.Attach(settingsLayout, [.. dialogs]);

        resume.Click += async (_, _) => await ChangeResumeAsync();
        processingBypass.Click += async (_, _) => await ChangePlaybackFlagAsync(PlaybackPreferences.SystemProcessingBypass);
        theme.SelectionChanged += (_, _) =>
        {
            if (!projecting && theme.SelectedItem is AppearanceOption option && EffectiveText(model.EffectiveAppearance) != option.Value)
                model.StageAppearanceCommand.Execute(option.Value);
            else if (!projecting && model.AppearanceDraft is not null)
                model.AppearanceDraft = null;
        };
        whitespace.SelectionChanged += (_, _) =>
        {
            if (!projecting && whitespace.SelectedItem is AppearanceOption option)
                model.StageWhitespaceCommand.Execute(option.Value);
        };
        AttachedToVisualTree += (_, _) =>
        {
            model.PropertyChanged += SettingsChanged;
            shell.PropertyChanged += ShellChanged;
            Project();
            ApplyWindowTheme();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            model.PropertyChanged -= SettingsChanged;
            shell.PropertyChanged -= ShellChanged;
            library?.SetActive(false);
            ProjectWait(false);
        };
        PropertyChanged += (_, args) =>
        {
            if (args.Property == IsVisibleProperty)
            {
                if (CategoryNavigation is { } navigation)
                    navigation.IsVisible = IsVisible;
                if (!IsVisible && categoryToggle is not null)
                    categoryToggle.IsChecked = false;
                Project();
            }
        };
        Project();
    }

    internal void SetCompactCategories(bool compact)
    {
        if (categoryToggle is not { } toggle || categoryList is not { } list || toggle.IsVisible == compact)
            return;
        var focusWasInCategories = list.IsKeyboardFocusWithin;
        toggle.IsVisible = compact;
        toggle.IsChecked = false;
        list.IsVisible = !compact;
        if (compact && focusWasInCategories)
            toggle.Focus();
    }

    /// <summary>Keeps the shared navigation outside the input scope of an open Settings dialog.</summary>
    internal void BindNavigationAvailability(Control navigation)
    {
        void Update() => navigation.IsEnabled = !IsVisible || settingsLayout.IsEnabled;
        settingsLayout.PropertyChanged += (_, args) =>
        {
            if (args.Property == IsEnabledProperty)
                Update();
        };
        PropertyChanged += (_, args) =>
        {
            if (args.Property == IsVisibleProperty)
                Update();
        };
        Update();
    }

    /// <summary>Saves one desktop-local playback flag at the visible category revision.</summary>
    /// <remarks>2026-12-27: Do not use the saved flag as proof of app-stream bypass for FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
    private Task ChangeResumeAsync() => ChangePlaybackFlagAsync(PlaybackPreferences.ResumeAfterRestart);

    private async Task ChangePlaybackFlagAsync(string key)
    {
        var category = model.Category;
        var current = CurrentPlaybackFlag(category, key);
        Project();
        if (model.IsWriting || category is null || current is not { CanEditLocal: true, Value: PreferenceValue.Flag flag })
            return;
        await model.ApplyLocalDefaultsCommand.ExecuteAsync(new(category.CategoryId,
            ImmutableDictionary<string, PreferenceValue>.Empty.Add(current.Key, new PreferenceValue.Flag(!flag.Value)), category.Revision));
        Project();
    }

    private Control AppearancePreview()
    {
        var sample = new Border { MinWidth = 190, CornerRadius = new CornerRadius(6), Child = previewTheme }
            .WithSpacing(padding: new Thickness(12, 8));
        void StylePreview() => sample.Background = sample.ActualThemeVariant == ThemeVariant.Dark
            ? new SolidColorBrush(Color.FromRgb(39, 41, 42)) : Brushes.WhiteSmoke;
        sample.ActualThemeVariantChanged += (_, _) => StylePreview();
        StylePreview();
        preview.Child = sample;
        return preview;
    }

    /// <summary>Creates the Appearance cards and wraps their right-aligned actions when necessary.</summary>
    /// <remarks>2026-12-29: Keep theme and spacing actions trailing for TR-SETTINGS-ARCH-001#ac-settings-right-control-layout.</remarks>
    private StackPanel Appearance()
    {
        var applied = new StackPanel { Orientation = Orientation.Horizontal,
            Children = { new TextBlock { Text = "Applied theme" }, appliedTheme } }.WithSpacing(gap: 6);
        var themeActions = new WrapPanel { Children = { theme, applyTheme, inheritTheme } }
            .WithSpacing(itemGap: 6, lineGap: 6);
        var whitespaceActions = new WrapPanel { Children = { whitespace, applyWhitespace } }
            .WithSpacing(itemGap: 8, lineGap: 6);
        return new StackPanel { Children =
            {
                Heading("Personalization", 15),
                WorkspaceChrome.SettingsPageCard("Theme", "Settings.Appearance.ThemeCard", themeActions, themeSource, applied),
                WorkspaceChrome.SettingsPageCard("UI whitespace", "Settings.Appearance.WhitespaceCard", whitespaceActions, whitespaceStatus),
                WorkspaceChrome.SettingsPageCard("Theme preview", "Settings.Appearance.PreviewCard", AppearancePreview()),
                WorkspaceChrome.SettingsPageCard("Review Appearance reset", "Settings.Appearance.ResetCard", reviewAppearanceReset)
            } }.WithSpacing(gap: 10);
    }

    /// <summary>Confirms the exact Appearance values that will be restored, including whitespace.</summary>
    /// <remarks>2026-11-27: Route the reviewed reset through the existing revision-checked command for FR-SETTINGS-001#ac-ui-whitespace.</remarks>
    private Border CreateAppearanceResetDialog()
    {
        var confirm = LibraryView.IconButton("Reset reviewed Appearance overrides", "Settings.Appearance.ConfirmReset", ResetGlyph, model.ConfirmResetCommand);
        cancelAppearanceReset.Click += (_, _) => model.ResetPlan = null;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancelAppearanceReset, confirm } }.WithSpacing(gap: 8);
        var dialog = WorkspaceDialog.Frame(new StackPanel { Children =
            { Heading("Confirm Appearance reset", 26), appearanceResetChanges, appearanceResetStatus, actions } }.WithSpacing(gap: 12), 550, centered: true);
        AutomationProperties.SetAutomationId(dialog, "Settings.Appearance.ResetDialog");
        dialog.IsVisible = false;
        dialog.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape && cancelAppearanceReset.IsEnabled)
            {
                model.ResetPlan = null;
                args.Handled = true;
            }
        };
        return dialog;
    }

    /// <summary>Shows the reviewed replacements and keeps reset feedback in the active dialog.</summary>
    private void ProjectAppearanceReset(bool showingAppearance)
    {
        reviewAppearanceReset.IsEnabled = showingAppearance && !model.IsWriting &&
            model.Category?.Preferences.Any(item => item.Source == PreferenceSource.LocalOverride) == true;
        if (!showingAppearance || model.ResetPlan is not { CategoryId: AppearancePreferences.Category } plan)
        {
            appearanceResetDialog.IsVisible = false;
            return;
        }

        appearanceResetChanges.Text = string.Join(Environment.NewLine, plan.Inherited.Select(item =>
        {
            var current = plan.Local.FirstOrDefault(local => local.Key == item.Key);
            var isTheme = item.Key == AppearancePreferences.Theme;
            var choices = isTheme ? Themes : Densities;
            string Display(EffectivePreference? preference) => choices.FirstOrDefault(option => option.Value ==
                (preference?.Value as PreferenceValue.Text)?.Value)?.Label ?? "Unavailable";
            return $"{(isTheme ? "Theme" : "UI whitespace")} · {Display(current)} → {Display(item)}";
        }));
        cancelAppearanceReset.IsEnabled = !model.IsInteractionBlocked;
        appearanceResetStatus.Text = model.Failure?.Code;
        if (!appearanceResetDialog.IsVisible)
        {
            appearanceResetDialog.IsVisible = true;
            cancelAppearanceReset.Focus();
        }
    }

    /// <summary>Shows accepted values and keeps the draft confined to the preview pane.</summary>
    /// <remarks>2026-11-26: Scope the active shortcut pane to its Settings route for FR-SETTINGS-001#ac-shortcuts.</remarks>
    /// <remarks>2026-11-27: Project the accepted shared value beside a local override and identify unapplied drafts for FR-SETTINGS-001#ac-precedence.</remarks>
    private void Project()
    {
        var category = model.Category;
        var showingDiagnostics = diagnostics is not null && shell.State?.Route.Workspace == Workspace.Diagnostics;
        var showingPlugins = plugins is not null && shell.State?.Route.Workspace == Workspace.Extensions;
        var showingShortcuts = shortcuts is not null && shell.State?.Route.Workspace == Workspace.Shortcuts;
        var showingLibrary = library is not null && shell.State?.Route.Workspace == Workspace.LibrarySettings;
        var showingPreferences = !showingDiagnostics && !showingPlugins && !showingShortcuts && !showingLibrary;
        playbackPane.IsVisible = showingPreferences && category?.CategoryId == PlaybackPreferences.Category;
        nativePlayback.SetVisible(IsEffectivelyVisible && playbackPane.IsVisible);
        engines?.SetCategory(category, IsEffectivelyVisible && playbackPane.IsVisible && TopLevel.GetTopLevel(this) is not null);
        appearancePane.IsVisible = showingPreferences && category?.CategoryId == AppearancePreferences.Category;
        diagnostics?.Show(showingDiagnostics && IsEffectivelyVisible && TopLevel.GetTopLevel(this) is not null);
        plugins?.SetActive(showingPlugins && IsEffectivelyVisible && TopLevel.GetTopLevel(this) is not null);
        shortcuts?.SetActive(showingShortcuts && IsEffectivelyVisible && TopLevel.GetTopLevel(this) is not null);
        library?.SetActive(showingLibrary && IsEffectivelyVisible && TopLevel.GetTopLevel(this) is not null);
        var resumeValue = CurrentResume(category);
        resume.IsChecked = resumeValue?.Value is PreferenceValue.Flag { Value: true };
        resume.IsEnabled = resumeValue is { CanEditLocal: true } && !model.IsWriting;
        resumeSource.Text = DisplaySource(resumeValue?.Source);
        var bypass = CurrentPlaybackFlag(category, PlaybackPreferences.SystemProcessingBypass);
        processingBypass.IsChecked = bypass?.Value is PreferenceValue.Flag { Value: true };
        processingBypass.IsEnabled = !model.IsWriting && bypass is { CanEditLocal: true } &&
            (processingBypass.IsChecked == true || model.OutputProcessing?.Endpoint?.SupportsBypass == true);
        processingStatus.Text = model.OutputProcessing switch
        {
            { State: PlaybackOutputProcessingState.Active, Endpoint: { } output } => $"Bypass active for Beets Man on {output.DisplayName}.",
            { State: PlaybackOutputProcessingState.Requested, VerificationFailed: true } => "The active output could not verify bypass.",
            { State: PlaybackOutputProcessingState.Requested } => "Bypass requested. Waiting for verification.",
            { State: PlaybackOutputProcessingState.Disabled } => "System processing enabled. App-stream bypass available.",
            { Endpoint: { } output } => $"App-stream bypass unavailable on {output.DisplayName}.",
            not null => "No active output has verified app-stream bypass.",
            _ => "Check the active audio output for bypass capability."
        };

        var current = model.EffectiveAppearance;
        var choice = model.AppearanceDraft?.Value as PreferenceValue.Text;
        var effective = Lookup(EffectiveText(current));
        var proposed = choice is null ? effective : Lookup(choice.Value);
        projecting = true;
        try
        {
            theme.SelectedItem = proposed;
            var whitespaceValue = model.WhitespaceDraft?.Value ?? model.EffectiveWhitespace?.Value;
            whitespace.SelectedItem = Densities.FirstOrDefault(item => item.Value == (whitespaceValue as PreferenceValue.Text)?.Value) ?? Densities[1];
        }
        finally { projecting = false; }
        theme.IsEnabled = current is { CanEditLocal: true } && !model.IsWriting;
        whitespace.IsEnabled = model.EffectiveWhitespace is { CanEditLocal: true } && !model.IsWriting;
        var source = DisplaySource(current?.Source);
        if (choice is not null && source.Length > 0)
            source = $"Draft · {source} currently applied";
        else if (current is { Source: PreferenceSource.LocalOverride, SharedDefault: PreferenceValue.Text shared })
            source = $"{source} · Shared default is {Lookup(shared.Value).Label}";
        themeSource.Text = source;
        appliedTheme.Text = effective.Label;
        var acceptedDensity = Densities.FirstOrDefault(option => option.Value == EffectiveText(model.EffectiveWhitespace)) ?? Densities[1];
        whitespaceStatus.Text = model.WhitespaceDraft?.Value is PreferenceValue.Text draftDensity &&
            Densities.FirstOrDefault(option => option.Value == draftDensity.Value) is { } proposedDensity
            ? $"{acceptedDensity.Label} is applied. Apply to use {proposedDensity.Label}."
            : $"{acceptedDensity.Label} is applied on this desktop.";
        previewTheme.Text = proposed.Label;
        preview.RequestedThemeVariant = proposed.Value == SharedLibraryDefaults.Dark ? ThemeVariant.Dark : Avalonia.Application.Current?.ActualThemeVariant ?? ThemeVariant.Light;
        applyTheme.IsEnabled = choice is not null && !model.IsWriting;
        inheritTheme.IsEnabled = current is { CanEditLocal: true, Source: PreferenceSource.LocalOverride } && !model.IsWriting;
        var failure = model.Failure;
        feedback.Text = failure switch
        {
            null => string.Empty,
            { Code: "stale-local-preferences" } when category?.CategoryId == AppearancePreferences.Category =>
                "Appearance settings changed. Review them, then select Apply again.",
            _ => failure.Issues.FirstOrDefault()?.Code ?? failure.Code ?? "The setting could not be saved."
        };
        ProjectAppearanceReset(appearancePane.IsVisible);
        notifications.Project();
        if (!showingPreferences)
            notifications.Pane.IsVisible = false;
        ProjectCategory(shell.State?.Route.Workspace switch
        {
            Workspace.Diagnostics when showingDiagnostics => "Diagnostics",
            Workspace.Extensions when showingPlugins => "Plugins",
            Workspace.Shortcuts when showingShortcuts => "Shortcuts",
            Workspace.LibrarySettings when showingLibrary => "Library",
            _ => category?.CategoryId switch
            {
                AppearancePreferences.Category => "Appearance",
                PlaybackPreferences.Category => "Playback",
                NotificationPreferences.Category => "Notifications",
                _ => null
            }
        }, focus: !showingPreferences);
        feedback.IsVisible = showingPreferences && feedback.Text.Length > 0;
        ProjectWait(model.IsWriting && TopLevel.GetTopLevel(this) is not null);
    }

    /// <summary>Applies only a returned preference to the window. Follow system uses the platform theme.</summary>
    private void ApplyWindowTheme()
    {
        var accepted = model.EffectiveAppearance ?? (model.Preference?.Key == AppearancePreferences.Theme ? model.Preference : null);
        if (accepted?.Value is PreferenceValue.Text text && TopLevel.GetTopLevel(this) is { } host)
            host.RequestedThemeVariant = text.Value == SharedLibraryDefaults.Dark ? ThemeVariant.Dark : ThemeVariant.Default;
    }

    private void SettingsChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(SettingsViewModel.Preference) || args.PropertyName == nameof(SettingsViewModel.Category) && model.EffectiveAppearance is not null)
            ApplyWindowTheme();
        Project();
    }

    private void ShellChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ShellViewModel.State))
            Project();
    }

    private void ProjectWait(bool blocked)
    {
        if (blocked)
        {
            wait ??= new Cursor(StandardCursorType.Wait);
            Cursor = wait;
        }
        else if (wait is { } cursor)
        {
            ClearValue(CursorProperty);
            cursor.Dispose();
            wait = null;
        }
    }

    /// <summary>Opens a preference category after leaving any dedicated Settings route.</summary>
    /// <remarks>2026-11-26: Preserve normal Settings navigation from SCR32 under FR-SETTINGS-001#ac-shortcuts.</remarks>
    private Button CategoryButton(string label, string id)
    {
        var button = AddCategoryButton(label, null);
        button.Click += async (_, _) =>
        {
            if (shell.State?.Route.Workspace is Workspace.Diagnostics or Workspace.Extensions or Workspace.Shortcuts or Workspace.LibrarySettings)
                await shell.NavigateCommand.ExecuteAsync(new(Workspace.Settings));
            if (shell.State?.Route.Workspace is not (Workspace.Diagnostics or Workspace.Extensions or Workspace.Shortcuts or Workspace.LibrarySettings))
                await model.OpenCategoryCommand.ExecuteAsync(id);
            if (selectedCategory == label)
                FocusSelectedCategory();
        };
        return button;
    }

    private Button RouteButton(string label, Workspace route)
    {
        var button = AddCategoryButton(label, shell.NavigateCommand);
        button.CommandParameter = new WorkspaceRoute(route);
        button.Click += (_, _) =>
        {
            if (selectedCategory == label)
                FocusSelectedCategory();
        };
        return button;
    }

    private Button AddCategoryButton(string label, ICommand? command)
    {
        var button = WorkspaceChrome.NavigationItem(label, "Settings." + label, command);
        categoryButtons.Add(label, button);
        return button;
    }

    private TextBlock SelectedHeading() => (selectedCategory switch
    {
        "Library" => library?.PageTitle,
        "Notifications" => notifications.PageTitle,
        "Shortcuts" => shortcuts?.PageTitle,
        "Plugins" => plugins?.PageTitle,
        "Diagnostics" => diagnostics?.PageTitle,
        _ => null
    }) ?? pageHeading;

    private void ProjectCategory(string? category, bool focus)
    {
        if (selectedCategory == category)
            return;
        selectedCategory = category;
        foreach (var (label, button) in categoryButtons)
        {
            var selected = label == category;
            WorkspaceChrome.Select(button, selected);
            AutomationProperties.SetItemStatus(button, selected ? "Selected" : string.Empty);
        }
        pageHeading.Text = category ?? "Settings";
        pageHeading.IsVisible = ReferenceEquals(SelectedHeading(), pageHeading);
        if (focus)
            FocusSelectedCategory();
    }

    private void FocusSelectedCategory()
    {
        if (categoryToggle is null || !IsEffectivelyVisible)
            return;
        categoryToggle.IsChecked = false;
        var title = SelectedHeading();
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsEffectivelyVisible || !settingsLayout.IsEnabled || !ReferenceEquals(title, SelectedHeading()))
                return;
            title.Focusable = true;
            title.IsTabStop = false;
            title.Focus();
        }, DispatcherPriority.Loaded);
    }

    private static EffectivePreference? CurrentResume(PreferenceCategorySnapshot? current) =>
        CurrentPlaybackFlag(current, PlaybackPreferences.ResumeAfterRestart);

    private static EffectivePreference? CurrentPlaybackFlag(PreferenceCategorySnapshot? current, string key) =>
        current?.CategoryId == PlaybackPreferences.Category ? current.Preferences.FirstOrDefault(item => item.Key == key) : null;
    private static string? EffectiveText(EffectivePreference? preference) => (preference?.Value as PreferenceValue.Text)?.Value;
    private static AppearanceOption Lookup(string? value) => Themes.FirstOrDefault(option => option.Value == value) ?? Themes[0];
    private static TextBlock Heading(string text, int size) => new() { Text = text, FontSize = size, FontWeight = FontWeight.SemiBold };
    internal static string DisplaySource(PreferenceSource? source) => source switch
    {
        PreferenceSource.LocalOverride => "Local override", PreferenceSource.HostDefault => "Shared default",
        PreferenceSource.BuiltIn => "Built-in default", _ => string.Empty
    };

    private sealed record AppearanceOption(string Value, string Label)
    {
        public override string ToString() => Label;
    }
}
