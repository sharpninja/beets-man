using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Application.Extensions;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;

namespace BeetsMan.Desktop.Views;

/// <summary>Displays installed packages and opens an inert review before granting local trust.</summary>
/// <remarks>2026-11-26: Bind SCR22 and SCR23 for FR-PLUGINS-001#ac-manage and FR-DISPATCH-001#ac-wait-pointer.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed class PluginsView : StackPanel
{
    private const string ShieldGlyph = "M 7,0 L 13,3 V 7 Q 13,11 7,14 Q 1,11 1,7 V 3 Z";
    private const string PowerGlyph = "M 6,0 H 8 V 7 H 6 Z M 4,2 L 5,4 A 4.5,4.5 0 1 0 9,4 L 10,2 A 6.5,6.5 0 1 1 4,2 Z";
    private readonly ExtensionsViewModel model;
    private readonly Func<Control, Task<Guid?>>? pickPackage;
    private readonly StackPanel rows = DesktopTheme.StyleDataList(new StackPanel()).WithSpacing(gap: 3);
    internal TextBlock PageTitle { get; } = Text("Plugins", 24);
    private readonly Dictionary<PluginVersion, (Button Button, TextBlock Name, TextBlock Trust, TextBlock Worker, TextBlock Declarations)> versions = [];
    private readonly TextBlock identity = Named(Text(null, 19), "Plugins.Selected.Identity");
    private readonly TextBlock trust = Named(Text(null), "Plugins.Selected.Trust");
    private readonly TextBlock worker = Named(Text(null), "Plugins.Selected.Worker");
    private readonly TextBlock feedback = Text(null);
    private readonly TextBlock reviewName = Text(null, 19);
    private readonly TextBlock reviewIdentity = Named(Text(null), "Plugins.Trust.Identity");
    private readonly TextBlock reviewProtocol = Named(Text(null), "Plugins.Trust.Protocol");
    private readonly TextBlock reviewContributions = Named(Text(null), "Plugins.Trust.Contributions");
    private readonly TextBlock reviewScope = Named(Text(null), "Plugins.Trust.Scope");
    private readonly TextBlock reviewFeedback = Text(null);
    private readonly Button install;
    private readonly Button review;
    private readonly Button enable;
    private readonly Button diagnostics;
    private readonly Button approve;
    private readonly Button cancel;
    private PluginVersion? selected;
    private string? pickerIssue;
    private bool selecting;
    private Cursor? wait;

    /// <summary>Creates the Settings tab with the platform picker and the existing Toolkit commands.</summary>
    /// <remarks>2026-11-26: Add the exact-version SCR24 access for FR-PLUGINS-001#ac-recovery.</remarks>
    /// <remarks>2026-11-30: Keep both trust actions visible at compact sizes for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    /// <remarks>2026-12-29: Keep package actions aligned on the right for TR-SETTINGS-ARCH-001#ac-settings-right-control-layout.</remarks>
    internal PluginsView(ExtensionsViewModel model, Func<Control, Task<Guid?>>? pickPackage, Func<Guid>? selectBundledVideo = null)
    {
        this.model = model;
        this.pickPackage = pickPackage;
        this.WithSpacing(gap: 12);
        IsVisible = false;
        AutomationProperties.SetAutomationId(this, "Plugins.Workspace");
        install = LibraryView.IconButton("Install package", "SCR22.C01",
            "M 6,0 H 8 V 7 L 11,4 L 13,5 L 7,11 L 1,5 L 3,4 L 6,7 Z M 1,11 H 3 V 12 H 11 V 11 H 13 V 14 H 1 Z", null);
        install.Click += async (_, _) => await PickAndInstallAsync(pickPackage);
        review = LibraryView.IconButton("Review local trust", "Plugins.ReviewTrust", ShieldGlyph, model.ReviewTrustCommand);
        enable = LibraryView.IconButton("Enable selected version", "SCR22.C02", PowerGlyph, model.EnableCommand);
        diagnostics = LibraryView.IconButton("Open plugin diagnostics", "Plugins.Selected.Diagnostics", PluginDiagnosticsReview.Glyph,
            model.InspectDiagnosticsCommand);
        approve = LibraryView.IconButton("Trust locally", "SCR23.C01", ShieldGlyph, model.TrustLocallyCommand);
        cancel = LibraryView.IconButton("Cancel trust review", "SCR23.C02", CliPlaybackPanel.CloseGlyph, model.CancelTrustReviewCommand);
        Children.Add(PageTitle);
        if (selectBundledVideo is null)
            Children.Add(WorkspaceChrome.SettingsPageCard("Installed packages", "Plugins.InstallCard", install));
        else
        {
            var bundled = Named(new Button { Content = "Install YouTube extension" }, "Plugins.InstallYouTube");
            bundled.Click += async (_, _) => await PickAndInstallAsync(_ => Task.FromResult<Guid?>(selectBundledVideo()));
            var installActions = new WrapPanel { Children = { install, bundled } }.WithSpacing(itemGap: 8, lineGap: 6);
            Children.Add(WorkspaceChrome.SettingsPageCard("Installed packages", "Plugins.InstallCard", installActions));
        }
        Children.Add(Columns(Text("Package"), Text("Version"), Text("Trust"), Text("Worker"), Text("Contribution")));
        Children.Add(rows);
        var packageActions = new WrapPanel { Children = { review, enable, diagnostics } }.WithSpacing(itemGap: 8, lineGap: 6);
        Children.Add(WorkspaceChrome.SettingsPageCard("Selected package", "Plugins.Selected.Card", packageActions, identity, trust, worker));
        Children.Add(feedback);
        var reviewActions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancel, approve } }.WithSpacing(gap: 8);
        var reviewDetails = new StackPanel
        {
            Children =
            {
                reviewName, reviewIdentity, Text("Host protocol"), reviewProtocol,
                Text("Declared contributions"), reviewContributions, Text("Runs with your permissions"), reviewScope, reviewFeedback
            }
        }.WithSpacing(gap: 10);
        var reviewScroll = new ScrollViewer { Content = reviewDetails };
        var reviewLayout = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto"), Children = { Text("Plugin Trust", 24), reviewScroll, reviewActions }
        }.WithSpacing(rowGap: 10);
        Grid.SetRow(reviewScroll, 1);
        Grid.SetRow(reviewActions, 2);
        TrustDialog = Named(WorkspaceDialog.Frame(reviewLayout, maxWidth: 630, centered: true), "Plugins.TrustReview");
        TrustDialog.IsVisible = false;
        AttachedToVisualTree += (_, _) => { model.PropertyChanged += ModelChanged; Project(); };
        DetachedFromVisualTree += (_, _) =>
        {
            model.PropertyChanged -= ModelChanged;
            Cursor = TrustDialog.Cursor = null;
            wait?.Dispose();
            wait = null;
        };
    }

    /// <summary>Gets the trust modal for the Settings overlay host.</summary>
    internal Border TrustDialog { get; }

    /// <summary>Starts the local registry read only when this Settings tab opens.</summary>
    internal void SetActive(bool active)
    {
        if (IsVisible == active)
            return;
        IsVisible = active;
        if (active)
            model.LoadCommand.Execute(null);
        else
        {
            model.LoadCommand.Cancel();
            model.CancelTrustReviewCommand.Execute(null);
        }
        Project();
    }

    /// <summary>Acquires a local ZIP selection from Avalonia and hands its opaque token to package intake.</summary>
    /// <remarks>2026-11-26: Use the same immutable intake for SCR22.C01 and FR-PLUGINS-001#ac-manage.</remarks>
    internal static async Task<Guid?> ChoosePackageAsync(Control owner, LocalPluginPackages packages)
    {
        if (TopLevel.GetTopLevel(owner)?.StorageProvider is not { CanOpen: true } provider)
            return null;
        var selection = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose extension package",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Extension packages") { Patterns = ["*.zip"] }]
        });
        if (selection.FirstOrDefault() is not { } file)
            return null;
        using (file)
        {
            return file.TryGetLocalPath() is { } path ? packages.SelectPackage(path) :
                throw new IOException("The selected extension archive is not available as a local file.");
        }
    }

    private async Task PickAndInstallAsync(Func<Control, Task<Guid?>>? choose)
    {
        if (selecting || model.IsWriting || choose is null)
            return;
        selecting = true;
        pickerIssue = null;
        Project();
        try
        {
            if (await choose(this) is not { } token || !IsEffectivelyVisible)
                return;
            var before = model.State?.Plugins.Select(VersionOf).ToHashSet() ?? [];
            await model.InstallCommand.ExecuteAsync(token);
            if (model.State?.Plugins.FirstOrDefault(item => !before.Contains(VersionOf(item))) is { } added)
                selected = VersionOf(added);
        }
        catch (Exception error) when (DesktopFaults.IsRecoverable(error))
        {
            model.ReportPackageSelectionFailure(error);
            pickerIssue = "Could not open the selected extension package.";
        }
        finally
        {
            selecting = false;
            if (TopLevel.GetTopLevel(this) is not null)
                Project();
        }
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs args) => Project();

    /// <summary>Shows declared data before trust and separates it from the current worker's running state.</summary>
    private void Project()
    {
        var items = model.State?.Plugins ?? [];
        if (selected is null || !items.Any(item => VersionOf(item) == selected))
            selected = items.FirstOrDefault() is { } first ? VersionOf(first) : null;
        var item = items.FirstOrDefault(info => VersionOf(info) == selected);
        var blocked = model.IsWriting || selecting;
        ProjectRows(items, blocked);
        identity.Text = item is null ? "No extensions installed" : $"{PackageName(item.PluginId, item.VerifiedPackage)} · {item.Version}";
        trust.Text = item is null ? null : TrustText(item);
        worker.Text = item is null ? null : WorkerText(item);
        install.IsEnabled = pickPackage is not null && !blocked;
        review.CommandParameter = selected;
        review.IsVisible = item is { Trust: PluginTrust.Untrusted };
        review.IsEnabled = !blocked && model.ReviewTrustCommand.CanExecute(selected);
        enable.CommandParameter = selected;
        var enablement = item?.Enabled == true ? model.DisableCommand : model.EnableCommand;
        enable.Command = enablement;
        var operation = item?.Enabled == true ? "Disable selected version" : "Enable selected version";
        ToolTip.SetTip(enable, operation);
        AutomationProperties.SetName(enable, operation);
        enable.IsEnabled = !blocked && enablement.CanExecute(selected);
        diagnostics.CommandParameter = selected;
        diagnostics.IsVisible = item is not null;
        diagnostics.IsEnabled = !blocked;
        var issue = model.Failure?.Issues.FirstOrDefault()?.Code ?? model.Failure?.Code;
        feedback.Text = pickerIssue ?? issue;
        ProjectReview(issue);
    }

    private void ProjectRows(IEnumerable<PluginInfo> items, bool blocked)
    {
        var current = items.Select(VersionOf).ToHashSet();
        foreach (var removed in versions.Keys.Where(key => !current.Contains(key)).ToArray())
        {
            rows.Children.Remove(versions[removed].Button);
            versions.Remove(removed);
        }
        foreach (var item in items)
        {
            var version = VersionOf(item);
            if (!versions.TryGetValue(version, out var row))
            {
                var name = Text(null);
                var policy = Text(null);
                var status = Text(null);
                var declarations = Text(null);
                var button = new Button { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Content = Columns(name, Text(item.Version), policy, status, declarations) };
                AutomationProperties.SetAutomationId(button, $"Plugins.Package.{version.PluginId}.{version.Version}");
                button.Click += (_, _) => { selected = version; Project(); };
                row = (button, name, policy, status, declarations);
                versions.Add(version, row);
                rows.Children.Add(button);
            }
            row.Name.Text = PackageName(item.PluginId, item.VerifiedPackage);
            row.Trust.Text = TrustText(item);
            row.Worker.Text = WorkerText(item);
            row.Declarations.Text = DescribeContributions(item.VerifiedPackage);
            row.Button.IsEnabled = !blocked;
            row.Button.FontWeight = version == selected ? FontWeight.SemiBold : FontWeight.Normal;
        }
    }

    private void ProjectReview(string? issue)
    {
        var package = model.TrustReview;
        TrustDialog.IsVisible = IsVisible && package is not null;
        Cursor = IsVisible && model.IsInteractionBlocked ? wait ??= new(StandardCursorType.Wait) : null;
        TrustDialog.Cursor = TrustDialog.IsVisible ? Cursor : null;
        if (package is null)
            return;
        reviewName.Text = PackageName(package.PluginId, package);
        reviewIdentity.Text = $"{package.PluginId} · Version {package.Version}";
        reviewProtocol.Text = package.Compatible ? $"Compatible · v{PluginPackage.HostProtocol}" :
            $"Incompatible · Package v{package.MinimumProtocol}–v{package.MaximumProtocol}";
        reviewContributions.Text = DescribeContributions(package);
        reviewScope.Text = $"Trust applies to version {package.Version} on this desktop. Review a new version before enabling it.";
        reviewFeedback.Text = issue;
        var version = new PluginVersion(package.PluginId, package.Version);
        approve.CommandParameter = version;
        approve.IsEnabled = model.TrustLocallyCommand.CanExecute(version);
        cancel.IsEnabled = !model.IsWriting;
    }

    private static PluginVersion VersionOf(PluginInfo item) => new(item.PluginId, item.Version);
    private static string PackageName(string id, PluginPackage? package) => package is { Contributions.IsDefaultOrEmpty: false }
        ? package.Contributions.FirstOrDefault(contribution => contribution.Panel is not null)?.Panel?.Title ?? id : id;
    private static string DescribeContributions(PluginPackage? package) => package is { Contributions.IsDefaultOrEmpty: false }
        ? string.Join(", ", package.Contributions.Select(contribution => contribution.Panel is { } panel
            ? $"{panel.Title} extension panel" : $"{contribution.ContributionId} ({contribution.Kind})")) : "None declared";
    private static string TrustText(PluginInfo item) => item.Trust == PluginTrust.Local ? "Trusted" : "Awaiting local trust";
    private static string WorkerText(PluginInfo item) => item switch
    {
        { Enabled: false } => "Disabled",
        { Worker: PluginWorkerStatus.Ready } => "Running",
        _ => item.Worker.ToString()
    };

    private static Grid Columns(params TextBlock[] cells)
    {
        var grid = new Grid { ColumnDefinitions = new("2*,*,1.3*,*,2*") }.WithSpacing(columnGap: 8);
        for (var index = 0; index < cells.Length; index++)
        {
            Grid.SetColumn(cells[index], index);
            grid.Children.Add(cells[index]);
        }
        return grid;
    }

    private static TextBlock Text(string? text, int size = 14) => new() { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap };
    private static T Named<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }
}
