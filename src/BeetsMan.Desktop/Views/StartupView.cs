using System.ComponentModel;
using System.Windows.Input;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Presentation;
using static BeetsMan.Desktop.Views.DesktopTheme;

namespace BeetsMan.Desktop.Views;

/// <summary>Displays the local paths, first-run choices, and revision-scoped database confirmation.</summary>
/// <remarks>2026-11-26: Bind SCR01 and STB01 to FR-CONFIG-001#ac-defaults, ac-overrides and ac-repair, and show the blocking cursor for FR-DISPATCH-001#ac-wait-pointer.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed class StartupView : UserControl
{
    private static readonly IBrush Sidebar = Brush("#25324C");
    private static readonly IBrush Accent = Brush("#185ABD");
    private static readonly IBrush Light = Brush("#E2E9F7");
    private static readonly IBrush Outline = Brush("#DCE0E9");
    private static readonly IBrush InfoSurface = Brush("#E5EDFC");
    private static readonly IBrush ApprovalSurface = Brush("#FFF3D5");
    private static readonly IBrush ApprovalInk = Brush("#714D24");
    private static readonly IBrush ErrorSurface = Brush("#FDE9E7");
    private static readonly IBrush ErrorInk = Brush("#8E3431");
    private const string OpenConfigurationGlyph = "M 1,2 H 6 L 8,4 H 13 V 6 H 3 L 1,12 Z M 4,7 H 15 L 13,13 H 2 Z";
    private readonly BootstrapViewModel model;
    private readonly WaitCursorConverter cursorConverter = new();
    private readonly TextBlock sidebarTitle = Heading("First Run", 36, Brushes.White);
    private readonly TextBlock heading = Heading("Storage on this desktop", 29, SetupInk);
    private readonly TextBlock instructions = Paragraph("These locations are used when Beets Man first opens.", SetupMuted);
    private readonly TextBox settingsPath = PathField("Startup.SettingsPath", "Configuration file");
    private readonly TextBox databasePath = PathField("Startup.DatabasePath", "Local database");
    private readonly TextBox musicRoot = PathField("Startup.MusicRoot", "Music folder");
    private readonly TextBox repairPath = PathField("Startup.RepairSettingsPath", "Configuration file");
    private readonly CheckBox approval = new() { Content = "Create a local database at this path", Foreground = ApprovalInk };
    private readonly TextBlock feedback = Paragraph(string.Empty, ErrorInk);
    private readonly TextBlock repairFeedback = Paragraph(string.Empty, ErrorInk);
    private readonly TextBlock repairLocation = Paragraph(string.Empty, ErrorInk);
    private readonly TextBlock repairBusy = Paragraph("Opening the desktop catalog…", SetupMuted);
    private readonly WrapPanel setupActions;
    private readonly WrapPanel repairActions;
    private readonly Border repairDialog;
    private readonly Border blockedNotice;
    private readonly Border issueNotice;
    private readonly Border approvalNotice;
    private readonly Border catalogNotice;
    private readonly Button choose;
    private readonly Button useDefaults;
    private readonly Button goBack;
    private readonly Button apply;
    private readonly Button retry;
    private readonly Button openConfiguration;
    private readonly Button browseDatabase;
    private readonly Button browseDatabaseFolder;
    private readonly Button browseMusic;
    private readonly Func<string, bool, Task<string?>> pickLocalPath;
    private IDisposable? cursorBinding;
    private bool picking;
    private bool updating;

    /// <summary>Builds reusable path fields and binds the approved actions to the existing bootstrap owner.</summary>
    /// <remarks>2026-12-29: Expose storage pickers directly on First Run for FR-CONFIG-001#ac-initial-storage-folder-pickers.</remarks>
    /// <remarks>2026-12-29: Place the scroll track outside the First Run action edge for TR-CONFIG-ARCH-001#ac-initial-storage-folder-picker-routing.</remarks>
    /// <param name="model">Owns the local configuration draft and approval state.</param>
    /// <param name="pickLocalPath">Optional picker boundary for a mounted view test.</param>
    internal StartupView(BootstrapViewModel model, Func<string, bool, Task<string?>>? pickLocalPath = null)
    {
        this.model = model;
        this.pickLocalPath = pickLocalPath ?? PickLocalPathAsync;
        choose = Action("Choose locations", model.EditLocationsCommand, "SCR01.C02");
        useDefaults = Action("Use defaults", model.UseDefaultsCommand, "SCR01.C01", primary: true);
        goBack = Action("Back", model.BackToDefaultsCommand, "Startup.Back");
        apply = Action("Use these locations", model.ApplyLocationsCommand, "Startup.ApplyLocations", primary: true);
        retry = Action("Retry", model.RetryCommand, "SCR02.C01", primary: true, glyph: SettingsView.ResetGlyph);
        openConfiguration = Action("Open configuration", model.OpenConfigurationCommand, "SCR02.C02", glyph: OpenConfigurationGlyph);
        browseDatabase = Action("File…", null, "Startup.BrowseDatabase");
        browseDatabaseFolder = Action("Folder…", null, "Startup.BrowseDatabaseFolder");
        browseMusic = Action("Folder…", null, "Startup.BrowseMusic");
        AutomationProperties.SetName(browseDatabase, "Choose an existing local database file");
        AutomationProperties.SetName(browseDatabaseFolder, "Choose local database folder");
        AutomationProperties.SetName(browseMusic, "Choose music folder");
        settingsPath.IsReadOnly = repairPath.IsReadOnly = true;
        AutomationProperties.SetAutomationId(approval, "Startup.CreateDatabase");
        AutomationProperties.SetAutomationId(heading, "Startup.Heading");
        AutomationProperties.SetAutomationId(repairLocation, "Startup.RepairLocation");
        approval.IsCheckedChanged += ApprovalChanged;
        databasePath.TextChanged += LocationsChanged;
        musicRoot.TextChanged += LocationsChanged;
        browseDatabase.Click += async (_, _) => await PickLocationAsync(databasePath, "Choose local database", folder: false);
        browseDatabaseFolder.Click += async (_, _) =>
            await PickLocationAsync(databasePath, "Choose local database folder", folder: true, keepDatabaseName: true);
        browseMusic.Click += async (_, _) => await PickLocationAsync(musicRoot, "Choose music folder", folder: true);

        catalogNotice = Notice("A local catalog is required",
            Paragraph("The database lives on this computer. Music can be browsed from cache when its folder is unavailable.", Accent),
            InfoSurface, Accent);
        approvalNotice = Notice("A catalog does not exist at the selected path",
            new StackPanel
            {
                Children = { approval, Paragraph("The database must stay on this computer.", ApprovalInk) }
            }, ApprovalSurface, ApprovalInk);
        issueNotice = Notice("Configuration needs attention", feedback, ErrorSurface, ErrorInk);
        blockedNotice = Notice("Creating configuration",
            Paragraph("Applying the local configuration and opening the catalog…", Accent), InfoSurface, Accent);
        AutomationProperties.SetAutomationId(blockedNotice, "Startup.Working");

        setupActions = Actions(goBack, choose, retry, apply, useDefaults);
        var right = new StackPanel
        {
            Children =
            {
                new StackPanel { Children = { heading, instructions } }.WithSpacing(gap: 6),
                Field("Configuration file", settingsPath),
                Field("Local database", databasePath, browseDatabaseFolder, browseDatabase),
                Field("Music folder", musicRoot, browseMusic),
                catalogNotice, approvalNotice, issueNotice, blockedNotice
            }
        }.WithSpacing(gap: 18);
        AutomationProperties.SetAutomationId(right, "Startup.StorageForm");
        var left = new Border
        {
            Background = Sidebar,
            Child = new StackPanel
            {
                Children =
                {
                    Heading("Beets Man", 23, Brushes.White),
                    new StackPanel
                    {
                        Children = { sidebarTitle, Paragraph("Set up this desktop for a local music catalog and playback.", Light) }
                    }.WithSpacing(margin: new Thickness(0, 68, 0, 0), gap: 10)
                }
            }
        }.WithSpacing(padding: new Thickness(32, 32, 22, 24));
        AutomationProperties.SetAutomationId(left, "Startup.Sidebar");
        const double scrollGutter = 16;
        var scroll = ScrollContent(new Border { Child = right, Padding = new Thickness(0, 0, scrollGutter, 0) });
        scroll.Margin = new Thickness(0, 0, -scrollGutter, 0);
        var form = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto"),
            Children = { scroll, setupActions }
        }.WithSpacing(margin: new Thickness(42, 42, 48, 32), rowGap: 12);
        Grid.SetRow(setupActions, 1);
        var layout = new Grid { Background = SetupCanvas, ColumnDefinitions = new ColumnDefinitions("3*,7*"), Children = { left, form } };
        Grid.SetColumn(form, 1);

        repairActions = Actions(openConfiguration);
        var repairDetails = new StackPanel
        {
            Children =
            {
                Paragraph("Beets Man could not read its local configuration.", SetupMuted),
                Notice("Configuration needs attention",
                    new StackPanel { Children = { repairFeedback, repairLocation } }.WithSpacing(gap: 4), ErrorSurface, ErrorInk),
                Field("Configuration file", repairPath),
                repairBusy
            }
        }.WithSpacing(gap: 12);
        var repairScroll = ScrollContent(repairDetails);
        var dialogBody = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            Children = { Heading("Configuration Repair", 26, SetupInk), repairScroll, repairActions }
        }.WithSpacing(rowGap: 12);
        Grid.SetRow(repairScroll, 1);
        Grid.SetRow(repairActions, 2);
        repairDialog = WorkspaceDialog.Frame(dialogBody, maxWidth: 640, centered: true);
        repairDialog.Background = new ImmutableSolidColorBrush(Color.FromArgb(120, 31, 46, 72));
        repairDialog.IsVisible = false;
        AutomationProperties.SetAutomationId(repairDialog, "Startup.RepairDialog");
        AutomationProperties.SetName(repairDialog, "Configuration Repair");
        Content = new ThemeVariantScope
        {
            RequestedThemeVariant = ThemeVariant.Light,
            Child = WorkspaceDialog.Attach(layout, repairDialog)
        };
        AttachedToVisualTree += (_, _) =>
        {
            cursorBinding = Bind(CursorProperty, new Binding(nameof(BootstrapViewModel.IsInteractionBlocked))
            {
                Source = model, Converter = cursorConverter, Mode = BindingMode.OneWay
            });
            model.PropertyChanged += ModelChanged;
            Refresh();
            if (repairDialog.IsVisible)
                FocusRepair();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            model.PropertyChanged -= ModelChanged;
            cursorBinding?.Dispose();
            cursorBinding = null;
            cursorConverter.Dispose();
        };
        Refresh();
    }

    /// <summary>Updates the approved setup state without replacing text fields or clearing the active draft.</summary>
    /// <remarks>2026-11-26: Keep a proposal tied to its exact path for FR-CONFIG-001#ac-repair.</remarks>
    /// <remarks>2026-12-29: Allow first-run selection before entering the location draft for FR-CONFIG-001#ac-initial-storage-folder-pickers.</remarks>
    private void Refresh()
    {
        var state = model.State;
        var proposed = model.ProposedSettings;
        var editing = model.EditingLocations || state?.Status == BootstrapStatus.CreationApprovalRequired;
        var repair = state?.Status == BootstrapStatus.RepairRequired;
        var showRepair = repair && !editing;
        var blocked = model.IsInteractionBlocked;
        var proposal = state?.CreationProposal;
        var needsApproval = proposal is not null && string.Equals(proposal.DatabasePath, proposed?.DatabasePath, StringComparison.Ordinal);
        var issues = model.Failure?.Issues;
        if (issues is null || issues.Count == 0)
            issues = state is { Issues.IsDefaultOrEmpty: false } ? state.Issues : [];

        updating = true;
        try
        {
            var configured = state?.Status is BootstrapStatus.Ready or BootstrapStatus.RestartRequired;
            sidebarTitle.Text = configured ? "Configuration Repair" : "First Run";
            heading.Text = editing ? "Choose storage locations" : configured ? "Repair local configuration" : "Storage on this desktop";
            instructions.Text = editing ? "Review the paths before using the local configuration." :
                configured ? "Review the reported issue, then retry opening the desktop catalog." :
                "These locations are used when Beets Man first opens.";
            SetText(settingsPath, proposed?.SettingsPath);
            SetText(repairPath, proposed?.SettingsPath);
            SetText(databasePath, proposed?.DatabasePath);
            SetText(musicRoot, proposed?.MusicRoot);
            databasePath.IsReadOnly = musicRoot.IsReadOnly = !editing || blocked;
            browseDatabase.IsVisible = browseDatabaseFolder.IsVisible = browseMusic.IsVisible =
                editing || state?.Status == BootstrapStatus.FirstRun;
            browseDatabase.IsEnabled = browseDatabaseFolder.IsEnabled = browseMusic.IsEnabled = !blocked;
            catalogNotice.IsVisible = !editing;
            approvalNotice.IsVisible = needsApproval;
            approval.IsEnabled = !blocked;
            approval.IsChecked = needsApproval && model.DatabaseApproval == proposal;
            blockedNotice.IsVisible = blocked && !showRepair;
            repairBusy.IsVisible = blocked;
            feedback.Text = model.Failure?.Code is { } code ? IssueText(code) :
                repair && model.OpenedConfiguration is not null ? "Save changes to the configuration file, then choose Retry." :
                string.Join(Environment.NewLine, issues.Select(issue => IssueText(issue.Code)));
            repairFeedback.Text = feedback.Text;
            repairLocation.IsVisible = showRepair && state?.ParseLocation is not null;
            repairLocation.Text = state?.ParseLocation is { } issue
                ? FormattableString.CurrentCulture($"Line {issue.Line}, byte column {issue.ByteColumn}") : string.Empty;
            issueNotice.IsVisible = !showRepair && !string.IsNullOrEmpty(feedback.Text);
            choose.IsVisible = !editing && !repair && state is not null;
            openConfiguration.IsVisible = showRepair;
            useDefaults.IsVisible = !editing && state?.Status == BootstrapStatus.FirstRun;
            goBack.IsVisible = editing;
            apply.IsVisible = editing;
            retry.IsVisible = repair && !editing || model.Failure is not null && !editing;
            choose.IsEnabled = useDefaults.IsEnabled = goBack.IsEnabled = retry.IsEnabled = openConfiguration.IsEnabled = !blocked;
            apply.IsEnabled = !blocked && (!needsApproval || model.DatabaseApproval == proposal);
            if (repairDialog.IsVisible != showRepair)
            {
                (showRepair ? setupActions : repairActions).Children.Remove(retry);
                (showRepair ? repairActions : setupActions).Children.Add(retry);
                repairDialog.IsVisible = showRepair;
                if (showRepair)
                    FocusRepair();
            }
        }
        finally { updating = false; }
    }

    private void FocusRepair() => Dispatcher.UIThread.Post(() =>
    {
        if (repairDialog.IsEffectivelyVisible && retry.IsEffectivelyEnabled)
            retry.Focus();
    }, DispatcherPriority.Loaded);

    /// <summary>Maps edited controls back to the existing draft without copying approval to a different path.</summary>
    private void LocationsChanged(object? sender, TextChangedEventArgs args)
    {
        if (updating || model.ProposedSettings is not { } settings)
            return;
        var next = settings with { DatabasePath = databasePath.Text ?? string.Empty, MusicRoot = musicRoot.Text ?? string.Empty };
        if (!string.Equals(next.DatabasePath, settings.DatabasePath, StringComparison.Ordinal))
            model.DatabaseApproval = null;
        model.ProposedSettings = next;
    }

    /// <summary>Records consent to the exact proposal displayed in the approved first-run path.</summary>
    private void ApprovalChanged(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
    {
        if (!updating)
            model.DatabaseApproval = approval.IsChecked is true ? model.State?.CreationProposal : null;
    }

    /// <summary>Applies a successful picker selection to the current location draft.</summary>
    /// <remarks>2026-12-29: Keep first-run picks within the normal review and approval flow for TR-CONFIG-ARCH-001#ac-initial-storage-folder-picker-routing.</remarks>
    private async Task PickLocationAsync(TextBox field, string title, bool folder, bool keepDatabaseName = false)
    {
        var state = model.State;
        var editing = model.EditingLocations || state?.Status == BootstrapStatus.CreationApprovalRequired;
        if (picking || model.IsInteractionBlocked || (!editing && state?.Status != BootstrapStatus.FirstRun) ||
            model.ProposedSettings is not { } draft)
            return;

        picking = true;
        try
        {
            var path = await pickLocalPath(title, folder);
            if (string.IsNullOrEmpty(path) || model.IsInteractionBlocked || !IsEffectivelyVisible ||
                !ReferenceEquals(state, model.State) || draft != model.ProposedSettings)
                return;
            if (keepDatabaseName)
            {
                var fileName = Path.GetFileName(draft.DatabasePath);
                if (string.IsNullOrEmpty(fileName))
                    fileName = Path.GetFileName(state?.Proposed?.DatabasePath ?? state?.Effective?.DatabasePath);
                if (string.IsNullOrEmpty(fileName))
                    return;
                path = Path.Combine(path, fileName);
            }
            if (!editing)
            {
                await model.EditLocationsCommand.ExecuteAsync(null);
                if (!model.EditingLocations || model.IsInteractionBlocked || !IsEffectivelyVisible)
                    return;
            }
            field.Text = path;
        }
        finally { picking = false; }
    }

    /// <summary>Returns the local path chosen from the requested native picker.</summary>
    /// <remarks>2026-12-29: Route file and folder actions through the platform provider for TR-CONFIG-ARCH-001#ac-initial-storage-folder-picker-routing.</remarks>
    private async Task<string?> PickLocalPathAsync(string title, bool folder)
    {
        var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (folder && provider is { CanPickFolder: true })
        {
            var folders = await provider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
            return folders.FirstOrDefault()?.TryGetLocalPath();
        }
        if (!folder && provider is { CanOpen: true })
        {
            var files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title, AllowMultiple = false });
            return files.FirstOrDefault()?.TryGetLocalPath();
        }
        return null;
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs args) => Refresh();

    private static void SetText(TextBox field, string? value)
    {
        if (!string.Equals(field.Text, value, StringComparison.Ordinal))
            field.Text = value;
    }

    /// <summary>Turns a setup failure into a recovery instruction.</summary>
    /// <remarks>2026-11-26: Show activation and database errors for FR-CONFIG-001#ac-repair.</remarks>
    /// <remarks>2026-11-27: Offer startup recovery when a read fails for FR-SETTINGS-001#ac-ui-whitespace.</remarks>
    private static string IssueText(string code) => code switch
    {
        "invalid-database-path" => "Select an absolute database path outside the shared music folders.",
        "invalid-music-path" => "Enter the absolute path to the music folder.",
        "desktop-activation-failed" => "Beets Man could not finish startup. Choose Retry, or review the storage locations.",
        "desktop-database-unavailable" => "Beets Man could not open the local database. Check that it is accessible and close any other copy of Beets Man using it, then retry.",
        "desktop-appearance-unavailable" => "Beets Man could not read the local Appearance settings. Check the local database, then choose Retry.",
        "music-root-unavailable" => "The music folder is unavailable. You can still browse the cached catalog.",
        "malformed-configuration" => "Correct the JSON in appsettings.json, then choose Retry.",
        "configuration-file-not-found" => "The configuration file is missing. Choose Retry after restoring it.",
        "configuration-file-open-failed" => "The system could not open the configuration file. Open the displayed path in an editor, then choose Retry.",
        "configuration-access-denied" => "Check access to the local configuration file, then choose Retry.",
        "configuration-changed" => "The configuration changed. Reopen the locations to review the latest paths.",
        _ => $"Check the local settings and try again. ({code})"
    };

    private static IBrush Brush(string hex) => new ImmutableSolidColorBrush(Color.Parse(hex));
    private static TextBlock Heading(string text, double size, IBrush foreground) => new()
    {
        Text = text, FontSize = size, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap, Foreground = foreground
    };
    private static TextBlock Paragraph(string text, IBrush foreground) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, Foreground = foreground
    };
    private static TextBox PathField(string id, string label)
    {
        var input = new TextBox
        {
            Background = Brushes.White, Foreground = SetupInk, BorderBrush = Outline,
            CornerRadius = new CornerRadius(5), HorizontalAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetAutomationId(input, id);
        AutomationProperties.SetName(input, label);
        return input;
    }
    /// <summary>Reserves only the required picker widths and lets the path stretch.</summary>
    /// <remarks>2026-12-29: Align the first-run location actions for TR-CONFIG-ARCH-001#ac-initial-storage-folder-picker-routing.</remarks>
    private static StackPanel Field(string label, TextBox input, params Button[] pickers)
    {
        var panel = new StackPanel { Children = { Heading(label, 13, SetupMuted) } }.WithSpacing(gap: 6);
        if (pickers.Length == 0)
            panel.Children.Add(input);
        else
        {
            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions(pickers.Length == 1 ? "*,Auto" : "*,Auto,Auto"),
                Children = { input }
            }.WithSpacing(columnGap: 8);
            for (var index = 0; index < pickers.Length; ++index)
            {
                var picker = pickers[index];
                Grid.SetColumn(picker, index + 1);
                row.Children.Add(picker);
            }
            panel.Children.Add(row);
        }
        return panel;
    }

    /// <summary>Sets foreground and background pairs across the Fluent button interaction states.</summary>
    /// <remarks>2026-11-26: Keep setup actions legible in either OS theme for FR-STARTUP-001#ac-button-contrast.</remarks>
    private static Button Action(string label, ICommand? command, string automationId, bool primary = false, string? glyph = null)
    {
        var button = new Button
        {
            Content = glyph is null ? label : new PathIcon { Data = Geometry.Parse(glyph), Width = 16, Height = 16 },
            Command = command, Padding = new Thickness(16, 8), VerticalAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(5),
            BorderBrush = primary ? Accent : Outline,
            Background = primary ? Accent : Brushes.White, Foreground = primary ? Brushes.White : SetupInk
        };
        button.Resources["ButtonBackgroundPointerOver"] = primary ? Brush("#144D9F") : InfoSurface;
        button.Resources["ButtonForegroundPointerOver"] = button.Foreground;
        button.Resources["ButtonBackgroundPressed"] = primary ? Brush("#103B7D") : Light;
        button.Resources["ButtonForegroundPressed"] = button.Foreground;
        button.Resources["ButtonBackgroundDisabled"] = Light;
        button.Resources["ButtonForegroundDisabled"] = SetupMuted;
        AutomationProperties.SetAutomationId(button, automationId);
        AutomationProperties.SetName(button, label);
        if (glyph is not null)
            ToolTip.SetTip(button, label);
        return button;
    }

    private static ScrollViewer ScrollContent(Control content) => new()
    {
        Content = content, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
    };

    private static WrapPanel Actions(params Button[] buttons)
    {
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right }.WithSpacing(itemGap: 8, lineGap: 6);
        actions.Children.AddRange(buttons);
        return actions;
    }

    private static Border Notice(string title, Control message, IBrush surface, IBrush foreground) => new Border()
    {
        Background = surface, BorderBrush = foreground, BorderThickness = new Thickness(3, 0, 0, 0),
        CornerRadius = new CornerRadius(4), Child = new StackPanel { Children = { Heading(title, 15, foreground), message } }.WithSpacing(gap: 4)
    }.WithSpacing(padding: new Thickness(12, 9));
}
