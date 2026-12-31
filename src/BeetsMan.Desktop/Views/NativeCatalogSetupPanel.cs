using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Views;

/// <summary>Shows reviewed native locations, the complete reference migration, and recoverable repair in Library Settings.</summary>
internal sealed class NativeCatalogSetupPanel
{
    private readonly SettingsViewModel model;
    private readonly TextBox configuration = Location("Configuration", "Beets configuration file");
    private readonly TextBox catalog = Location("Catalog", "Native beets catalog");
    private readonly TextBox music = Location("Music", "Music root");
    private readonly TextBlock explanation = Line("Status");
    private readonly TextBlock failure = Line("Failure");
    private readonly TextBlock reviewedPaths = Line("Selection.Paths");
    private readonly TextBlock repairPaths = Line("Repair.Paths");
    private readonly TextBlock migrationSummary = Line("Migration.Summary");
    private readonly TextBlock dialogFailure = Line("Review.Failure");
    private readonly StackPanel inputPanel;
    private readonly StackPanel selectionPanel;
    private readonly StackPanel repairPanel;
    private readonly StackPanel migrationPanel;
    private readonly StackPanel mappingPanel;
    private readonly Button preview;
    private readonly Button confirm;
    private readonly Button reload;
    private readonly Button retry;
    private readonly Button browseRepair;
    private readonly Button browseConfigurationRepair;
    private readonly TextBlock repairHeading = Heading("Open the verified catalog");
    private readonly Button browseRepairAgain;
    private readonly Button confirmRepair;
    private readonly Button cancelRepair;
    private readonly Button previewMigration;
    private readonly Button approve;
    private readonly Button inspectRows;
    private readonly Button cancelSelection;
    private readonly Button cancelMigration;
    private readonly Button open;
    private readonly DataGrid mappings = Named(new DataGrid
    {
        IsReadOnly = true, AutoGenerateColumns = false, CanUserResizeColumns = true, MaxHeight = 390, MinHeight = 120
    }, "Migration.Mappings");
    private NativeReferenceMigrationReview? displayedReview;
    private bool active;
    private Cursor? wait;

    /// <summary>Creates the native library setup card and its review surfaces.</summary>
    /// <remarks>2026-12-29: Use the Settings page card and trailing browse actions for TR-SETTINGS-ARCH-001#ac-settings-right-control-layout.</remarks>
    internal NativeCatalogSetupPanel(SettingsViewModel model, string musicRoot)
    {
        this.model = model;
        music.Text = musicRoot;
        preview = Action("Review locations", "Selection.Preview", model.PreviewNativeCatalogSelectionCommand);
        preview.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;
        confirm = Action("Open selected library", "Selection.Confirm", model.ConfirmNativeCatalogSelectionCommand);
        reload = Action("Retry setup read", "Reload", model.LoadNativeCatalogSetupCommand);
        retry = Action("Check native library", "Retry", model.CheckNativeCatalogSetupCommand);
        browseRepair = BrowseRepair("Browse for a catalog", "Repair.Browse", NativeCatalogRepairTarget.Catalog);
        browseConfigurationRepair = BrowseRepair("Choose configuration", "Repair.ChooseConfiguration", NativeCatalogRepairTarget.Configuration);
        browseRepairAgain = BrowseRepair("Browse again", "Repair.BrowseAgain");
        confirmRepair = Action("Open library", "Repair.Confirm", model.CommitNativeCatalogRepairCommand);
        cancelRepair = Action("Cancel", "Repair.Cancel", model.CancelNativeCatalogRepairCommand);
        previewMigration = Action("Review reference migration", "Migration.Preview", model.PreviewNativeCatalogMigrationCommand);
        approve = Action("Apply verified matches", "Migration.Approve", model.ApproveNativeCatalogMigrationCommand);
        inspectRows = Action("Review references", "Migration.Details", model.ReviewNativeCatalogMappingsCommand);
        cancelSelection = Action("Cancel", "Selection.Cancel", model.CancelNativeCatalogSelectionCommand);
        cancelMigration = Action("Cancel", "Migration.Cancel", model.CancelNativeCatalogMigrationCommand);
        var back = Action("Back", "Migration.Back", model.BackToNativeCatalogMigrationCommand);
        open = Action("Open library", "OpenLibrary", model.OpenNativeSetupLibraryCommand);

        inputPanel = Panel(Field("Configuration", configuration, BrowseFile("Choose configuration", "ChooseConfiguration", configuration)),
            Field("Native catalog", catalog, BrowseFile("Choose catalog", "ChooseCatalog", catalog)),
            Field("Music root", music, BrowseFolder()), preview);
        foreach (var input in new[] { configuration, catalog, music })
            input.TextChanged += (_, _) => UpdateLocations();
        var fields = Panel(explanation, inputPanel, failure, Row(reload, retry, browseRepair, browseConfigurationRepair, previewMigration, open));
        Card = WorkspaceChrome.SettingsPageCard("Native library setup", "Settings.Library.NativeSetup", actions: null, fields);

        selectionPanel = Panel(Heading("Review native library locations"), reviewedPaths, Row(cancelSelection, confirm));
        repairPanel = Panel(repairHeading, repairPaths, Row(cancelRepair, browseRepairAgain, confirmRepair));
        mappings.Columns.Add(Column("App reference", row => Source(row), 1.1));
        mappings.Columns.Add(Column("Native recording", row => Destination(row), 1));
        mappings.Columns.Add(Column("Decision", row => Decision(row.Disposition), .9));
        mappingPanel = Panel(mappings, Row(back, approve));
        migrationPanel = Panel(Heading("Review app reference migration"), migrationSummary, Row(cancelMigration, inspectRows), mappingPanel);
        Review = Named(WorkspaceDialog.Frame(new ScrollViewer { Content = Panel(selectionPanel, repairPanel, migrationPanel, dialogFailure) }, maxWidth: 850, centered: true),
            "Review.Dialog");
        Card.AttachedToVisualTree += (_, _) => { model.PropertyChanged += Changed; Project(); };
        Card.DetachedFromVisualTree += (_, _) => { model.PropertyChanged -= Changed; SetWait(false); };
        UpdateLocations();
        Project();
    }

    internal Border Card { get; }
    internal Border Review { get; }

    internal void SetActive(bool value)
    {
        if (active == value)
            return;
        active = value;
        if (value && model.NativeCatalogSetupAvailable && model.LoadNativeCatalogSetupCommand.CanExecute(null))
            model.LoadNativeCatalogSetupCommand.Execute(null);
        Project();
    }

    private void Changed(object? sender, System.ComponentModel.PropertyChangedEventArgs args) => Project();

    private void UpdateLocations() =>
        preview.CommandParameter = new NativeLibraryLocations(configuration.Text ?? "", catalog.Text ?? "", music.Text ?? "");

    private void Project()
    {
        var binding = model.NativeSetupBinding;
        var activation = model.NativeSetupActivation;
        var selection = model.NativeSelectionReview;
        var repair = model.NativeRepairReview;
        var migration = model.NativeMigrationReview;
        var receipt = model.NativeMigrationReceipt;
        var error = model.Failure is { } current && IsSetupAction(current.RequestType)
            ? current.Issues.FirstOrDefault()?.Code ?? current.Code : model.NativeRepairFailureCode;
        Card.IsVisible = active && model.NativeCatalogSetupAvailable;
        inputPanel.IsVisible = model.NativeSetupOwnerLoaded && binding is null;
        inputPanel.IsEnabled = !model.IsInteractionBlocked;
        reload.IsVisible = !model.NativeSetupOwnerLoaded && error is not null;
        retry.IsVisible = model.NativeSetupUsesLocalOwner && migration is null && repair is null;
        retry.Content = error is null ? "Check native library" : "Retry selected library";
        browseRepair.IsVisible = model.NativeRepairTarget == NativeCatalogRepairTarget.Catalog && repair is null;
        browseConfigurationRepair.IsVisible = model.NativeRepairTarget == NativeCatalogRepairTarget.Configuration && repair is null;
        browseRepair.IsEnabled = browseRepairAgain.IsEnabled = browseConfigurationRepair.IsEnabled = !model.IsInteractionBlocked;
        previewMigration.IsVisible = activation?.RequiresMigration == true && migration is null;
        open.IsVisible = activation?.Active == true;
        explanation.Text = binding is { } owner
            ? $"Selected catalog · {owner.CatalogPath}\nConfiguration · {owner.ConfigPath}\nMusic root · {owner.MusicRoot}"
            : "Choose an existing native beets catalog for this desktop.";
        if (receipt is not null && activation?.Active == true)
            explanation.Text += $"\n{receipt.Moved + receipt.Reused} verified references; {receipt.Retained} unresolved references retained.";
        else if (activation?.RequiresMigration == true)
            explanation.Text += "\nThe previous profile remains active while you review the app references.";
        else if (model.NativeRepairTarget == NativeCatalogRepairTarget.Configuration)
            explanation.Text += "\nChoose a valid beets configuration for this library. Your existing catalog and audio are untouched.";
        else if (model.NativeRepairTarget == NativeCatalogRepairTarget.Catalog)
            explanation.Text += "\nThe selected catalog is unavailable. Locate another copy of the same library.";
        failure.Text = Explain(error);
        failure.IsVisible = error is not null;
        confirm.CommandParameter = selection;
        confirmRepair.CommandParameter = repair;
        approve.CommandParameter = migration;
        cancelSelection.IsEnabled = cancelMigration.IsEnabled = !model.IsInteractionBlocked;

        var wasVisible = Review.IsVisible;
        Review.IsVisible = Card.IsVisible && (selection is not null || repair is not null || migration is not null);
        selectionPanel.IsVisible = selection is not null;
        repairPanel.IsVisible = repair is not null;
        migrationPanel.IsVisible = migration is not null;
        if (selection is { } candidate)
            reviewedPaths.Text = $"Configuration · {candidate.Locations.ConfigurationPath}\nNative catalog · {candidate.Locations.CatalogPath}\nMusic root · {candidate.Locations.MusicRoot}";
        if (repair is { } relocation)
        {
            var configurationRepair = relocation.Target == NativeCatalogRepairTarget.Configuration;
            repairHeading.Text = configurationRepair ? "Repair library configuration" : "Open the verified catalog";
            browseRepairAgain.Content = configurationRepair ? "Choose configuration" : "Browse again";
            repairPaths.Text = configurationRepair
                ? $"Previous configuration · {relocation.Current.ConfigPath}\nVerified configuration · {relocation.Locations.ConfigurationPath}\n" +
                    $"Catalog · {relocation.Locations.CatalogPath}\nMusic root · {relocation.Locations.MusicRoot}"
                : $"Configuration · {relocation.Locations.ConfigurationPath}\nPrevious catalog · {relocation.Current.CatalogPath}\n" +
                    $"Verified catalog · {relocation.Locations.CatalogPath}\nMusic root · {relocation.Locations.MusicRoot}\n" +
                    $"{relocation.VerifiedItems} verified tracks · {relocation.VerifiedAlbums} verified albums";
        }
        if (migration is { } proposal)
        {
            var verified = proposal.Entries.Count(entry => entry.CanApply);
            migrationSummary.Text = $"Native catalog · {binding?.CatalogPath}\n{verified} verified matches; {proposal.Entries.Length - verified} retained in the previous profile.";
            inspectRows.Content = $"Review all {proposal.Entries.Length} references";
            approve.Content = $"Apply {verified} verified matches";
            inspectRows.IsVisible = cancelMigration.IsVisible = !model.NativeMigrationDetailsVisible;
            mappingPanel.IsVisible = model.NativeMigrationDetailsVisible;
        }
        if (!ReferenceEquals(displayedReview, migration))
        {
            displayedReview = migration;
            mappings.ItemsSource = migration?.Entries;
        }
        dialogFailure.Text = Explain(error);
        dialogFailure.IsVisible = error is not null;
        if (Review.IsVisible && !wasVisible)
            (selection is not null ? cancelSelection : repair is not null ? cancelRepair : cancelMigration).Focus();
        SetWait(Card.IsVisible && model.IsInteractionBlocked);
    }

    private Button BrowseRepair(string label, string id, NativeCatalogRepairTarget? required = null)
    {
        var button = Named(new Button { Content = label }, id);
        button.Click += async (_, _) =>
        {
            if (model.NativeRepairTarget is not { } target || required is { } kind && kind != target ||
                model.NativeSetupBinding is not { } owner)
                return;
            var prior = model.NativeRepairReview;
            var selected = await ChooseFileAsync(target == NativeCatalogRepairTarget.Configuration ? "Choose configuration" : "Locate your beets catalog");
            if (!active || !Card.IsVisible || model.NativeSetupBinding != owner || model.NativeRepairReview != prior ||
                model.NativeRepairTarget != target || selected is not { } path)
                return;
            if (prior is not null && model.CancelNativeCatalogRepairCommand.CanExecute(null))
                await model.CancelNativeCatalogRepairCommand.ExecuteAsync(null);
            var previewRepair = target == NativeCatalogRepairTarget.Configuration
                ? model.PreviewNativeConfigurationRepairCommand : model.PreviewNativeCatalogRepairCommand;
            if (active && Card.IsVisible && model.NativeSetupBinding == owner && model.NativeRepairTarget == target &&
                previewRepair.CanExecute(path))
                await previewRepair.ExecuteAsync(path);
        };
        return WorkspaceChrome.WithDarkPressedContrast(button);
    }

    /// <summary>Creates a compact file-picker action with a field-specific accessible name.</summary>
    /// <remarks>2026-12-29: Preserve room for the path at compact widths for FR-SETTINGS-001#ac-settings-path-browse.</remarks>
    private Button BrowseFile(string label, string id, TextBox input)
    {
        var button = Named(new Button { Content = "Browse…" }, id);
        AutomationProperties.SetName(button, label);
        button.Click += async (_, _) =>
        {
            var selected = await ChooseFileAsync(label);
            if (active && Card.IsVisible && selected is { } path)
                input.Text = path;
        };
        return button;
    }

    private async Task<string?> ChooseFileAsync(string title)
    {
        var owner = TopLevel.GetTopLevel(Card);
        if (owner is DesktopWindow { NativeSetupFilePicker: { } choose })
            return await choose(title);
        if (owner?.StorageProvider is not { CanOpen: true } picker)
            return null;
        var files = await picker.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title, AllowMultiple = false });
        return files.Count == 1 ? files[0].TryGetLocalPath() : null;
    }

    /// <summary>Creates a compact folder-picker action for the music root.</summary>
    /// <remarks>2026-12-29: Preserve room for the path at compact widths for FR-SETTINGS-001#ac-settings-path-browse.</remarks>
    private Button BrowseFolder()
    {
        var button = Named(new Button { Content = "Browse…" }, "ChooseMusic");
        AutomationProperties.SetName(button, "Choose music root");
        button.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(Card)?.StorageProvider is not { CanPickFolder: true } picker)
                return;
            var result = await picker.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose music root", AllowMultiple = false });
            if (active && Card.IsVisible && result.Count == 1 && result[0].TryGetLocalPath() is { } path)
                music.Text = path;
        };
        return button;
    }

    private void SetWait(bool blocked)
    {
        if (blocked)
        {
            wait ??= new Cursor(StandardCursorType.Wait);
            Card.Cursor = Review.Cursor = wait;
        }
        else if (wait is { } cursor)
        {
            Card.ClearValue(InputElement.CursorProperty);
            Review.ClearValue(InputElement.CursorProperty);
            cursor.Dispose();
            wait = null;
        }
    }

    private static bool IsSetupAction(Type? action) =>
        action == typeof(GetNativeLibraryBinding) || action == typeof(PreviewNativeLibrarySelection) || action == typeof(SelectNativeLibrary) ||
        action == typeof(RefreshNativeLibraryCatalog) || action == typeof(PreviewNativeReferenceMigration) ||
        action == typeof(ApproveNativeReferenceMigration) || action == typeof(PreviewNativeCatalogRepair) ||
        action == typeof(PreviewNativeConfigurationRepair) || action == typeof(CommitNativeCatalogRepair) || action == typeof(CancelNativeCatalogRepair);

    private static string? Explain(string? code) => code switch
    {
        "native-config-include-unavailable" => "An included configuration file is unavailable. Check the configuration path or restore the missing include.",
        "native-catalog-unavailable" => "The native catalog is unavailable. Check the catalog location and retry.",
        "invalid-native-catalog-repair-path" => "Choose a different local beets catalog file.",
        "invalid-native-configuration-repair-path" => "Choose a different local beets configuration file.",
        "native-config-unavailable" or "native-config-invalid" or "native-effective-config-unavailable" =>
            "The selected beets configuration could not be opened. Choose a valid configuration for this library.",
        "native-config-include-invalid" or "native-config-include-cycle" => "An included beets configuration is invalid. Choose a valid configuration.",
        "native-config-catalog-does-not-match" or "native-music-root-does-not-match" =>
            "The selected configuration must use this library's catalog and music folder.",
        "native-configuration-repair-original-available" => "The original configuration is available again. Retry the selected library.",
        "native-configuration-repair-stale" => "The configuration changed during verification. Check the selected library again.",
        "invalid-native-catalog-repair-scope" => "The selected library changed. Reopen native library setup.",
        "native-catalog-repair-original-available" => "The original catalog is available again. Close this review and retry the original location.",
        "native-catalog-repair-identity-unverified" => "The catalog could not be verified as the same library. Browse for another copy.",
        "native-catalog-repair-stale" => "The library or catalog changed during review. Close this review and choose the catalog again.",
        "native-catalog-repair-owner-unavailable" => "The original library could not be verified. Check its configuration and try again.",
        "native-catalog-repair-capabilities-changed" => "The candidate catalog has different beets capabilities. Check the installed beets runtime.",
        "native-catalog-repair-candidate-already-bound" => "A different local library already uses this catalog.",
        "native-selection-settings-changed" => "The beets settings changed during review. Cancel and review the locations again.",
        "native-migration-review-stale" or "native-migration-evidence-changed" => "The reference review changed. Cancel and review the references again.",
        _ => code
    };

    private static string Source(NativeReferenceMigrationEntry row) =>
        $"{row.Source.Kind} · {row.Source.RelativePath ?? row.Source.ReferenceId.ToString("D")}" +
        (row.Source.Rating is { } stars ? $" · {stars} stars" : "");

    private static string Destination(NativeReferenceMigrationEntry row) => row.Item is { } item
        ? $"{row.Source.RelativePath} · Native item {item.NativeKey}" : "No verified native recording";

    private static string Decision(NativeReferenceMigrationDisposition disposition) => disposition switch
    {
        NativeReferenceMigrationDisposition.Move => "Migrate",
        NativeReferenceMigrationDisposition.ReuseRating => "Keep the matching rating",
        NativeReferenceMigrationDisposition.Ambiguous => "Leave unresolved · competing recordings",
        NativeReferenceMigrationDisposition.Missing => "Leave unresolved · missing recording",
        NativeReferenceMigrationDisposition.DifferentRoot => "Leave unresolved · different music root",
        NativeReferenceMigrationDisposition.RatingConflict => "Leave unresolved · different rating",
        NativeReferenceMigrationDisposition.PendingPlaylist => "Leave unresolved · pending playlist save",
        NativeReferenceMigrationDisposition.UnverifiedDraft => "Leave unresolved · unverified draft",
        NativeReferenceMigrationDisposition.UnverifiedAlbum => "Leave unresolved · unverified album",
        _ => "Leave unresolved · unverified recording"
    };

    private static DataGridTemplateColumn Column(string header, Func<NativeReferenceMigrationEntry, string> content, double width) =>
        new() { Header = header, Width = new(width, DataGridLengthUnitType.Star), MinWidth = 100, CanUserSort = false,
            CellTemplate = new FuncDataTemplate<NativeReferenceMigrationEntry>((item, _) => new TextBlock
                { Text = item is null ? null : content(item), TextWrapping = TextWrapping.Wrap }) };

    private static TextBox Location(string id, string title)
    {
        var box = Named(new TextBox { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch }, id);
        AutomationProperties.SetName(box, title);
        return box;
    }

    /// <summary>Places a stretching path editor and its browse action beneath the field label.</summary>
    /// <remarks>2026-12-29: Keep the picker beside the path for TR-SETTINGS-ARCH-001#ac-settings-field-controls.</remarks>
    private static StackPanel Field(string label, TextBox box, Button button)
    {
        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Children = { box, button }
        }.WithSpacing(columnGap: 8);
        Grid.SetColumn(button, 1);
        return Panel(new TextBlock { Text = label }, row);
    }
    private static StackPanel Panel(params Control[] children)
    {
        var panel = new StackPanel().WithSpacing(gap: 7);
        panel.Children.AddRange(children);
        return panel;
    }

    /// <summary>Groups the setup and review actions at the right edge of each line.</summary>
    /// <remarks>2026-12-29: Align actions for TR-SETTINGS-ARCH-001#ac-settings-right-control-layout.</remarks>
    private static WrapPanel Row(params Control[] controls)
    {
        var panel = new WrapPanel { ItemsAlignment = WrapPanelItemsAlignment.End }.WithSpacing(itemGap: 8, lineGap: 6);
        panel.Children.AddRange(controls);
        return panel;
    }

    private static TextBlock Heading(string title) => new() { Text = title, FontSize = 22, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
    private static TextBlock Line(string id) => Named(new TextBlock { TextWrapping = TextWrapping.Wrap }, id);
    private static Button Action(string title, string id, System.Windows.Input.ICommand command) =>
        WorkspaceChrome.WithDarkPressedContrast(Named(new Button { Content = title, Command = command }, id));

    private static T Named<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, "Settings.Library.NativeSetup." + id);
        return control;
    }
}
