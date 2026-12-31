using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;

namespace BeetsMan.Desktop.Views;

/// <summary>Displays the activated paths and a searchable log of redacted application events.</summary>
/// <remarks>2026-11-26: Bind SCR03, STB01 and STB11 to FR-CONFIG-001#ac-overrides and ac-logs without projecting raw messages.</remarks>
/// <remarks>2026-11-26: Sort and resize diagnostic columns for FR-CONFIG-001#ac-logs.</remarks>
/// <remarks>2026-11-27: Keep the settings reload caption visible at the default Event column width for FR-CONFIG-001#ac-logs and STB01.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed class DiagnosticsView : UserControl
{
    private const string All = "All categories";
    private const string FolderGlyph = "M 1,2 H 6 L 8,4 H 13 V 6 H 3 L 1,12 Z M 4,7 H 15 L 13,13 H 2 Z";
    private const string OlderGlyph = "M 2,4 L 7,9 L 12,4 L 14,6 L 7,13 L 0,6 Z";
    private readonly DiagnosticsViewModel model;
    private readonly ComboBox category = Named(new ComboBox { MinWidth = 145, MaxWidth = 190 }, "Diagnostics.Category");
    private readonly TextBox correlation = Named(new TextBox { PlaceholderText = "Search by correlation ID" }, "Diagnostics.Correlation");
    private readonly DataGrid events = Named(new DataGrid { AutoGenerateColumns = false, IsReadOnly = true, Height = 320,
        CanUserSortColumns = true, CanUserResizeColumns = true,
        GridLinesVisibility = DataGridGridLinesVisibility.Horizontal, SelectionMode = DataGridSelectionMode.Single }, "Diagnostics.Events");
    private readonly TextBlock musicRoot = Named(Text(), "Diagnostics.MusicRoot");
    private readonly TextBlock catalogPath = Named(Text(), "Diagnostics.Database");
    private readonly TextBlock configurationPath = Named(Text(), "Diagnostics.ConfigurationFile");
    private readonly TextBlock levels = Text();
    private readonly TextBlock detail = Named(Text(), "Diagnostics.EventDetails");
    private readonly TextBlock feedback = Named(Text(), "Diagnostics.Status");
    private readonly Button older;
    private readonly SortedSet<string> observedCategories = new(StringComparer.OrdinalIgnoreCase);
    private DiagnosticsPage? shown;
    private bool projecting;
    private bool displayed;

    /// <summary>Creates the diagnostics surface and its scope-local command bindings.</summary>
    /// <remarks>2026-12-29: Allocate remaining width to the filter and align the actions for TR-SETTINGS-ARCH-001#ac-settings-right-control-layout.</remarks>
    internal DiagnosticsView(DiagnosticsViewModel model)
    {
        this.model = model;
        AutomationProperties.SetName(category, "Category");
        AutomationProperties.SetName(correlation, "Search by correlation ID");
        var open = LibraryView.IconButton("Open log folder", "SCR03.C01", FolderGlyph, model.OpenLogFolderCommand);
        var clear = LibraryView.IconButton("Clear diagnostic filters", "SCR03.C02", SettingsView.ResetGlyph, null);
        clear.Click += async (_, _) =>
        {
            projecting = true;
            try
            {
                category.SelectedItem = All;
                correlation.Text = string.Empty;
            }
            finally { projecting = false; }
            await model.ClearFilterCommand.ExecuteAsync(null);
        };
        older = LibraryView.IconButton("Load older events", "Diagnostics.Older", OlderGlyph, model.LoadCommand);
        older.IsVisible = false;
        AddColumn("Time", nameof(DiagnosticEntry.OccurredAt), 87, entry => entry.OccurredAt.ToLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture));
        AddColumn("Level", nameof(DiagnosticEntry.Level), 95, entry => entry.Level);
        AddColumn("Category", nameof(DiagnosticEntry.Category), 135, entry => entry.Category);
        AddColumn("Event", nameof(DiagnosticEntry.Code), 168, EventName);
        AddColumn("Correlation", nameof(DiagnosticEntry.CorrelationId), 145, entry => entry.CorrelationId?.ToString());
        AddColumn("Plugin", nameof(DiagnosticEntry.PluginId), 105, entry => entry.PluginId is { } plugin ? $"{plugin} {entry.PluginVersion}".TrimEnd() : null);
        events.SelectionChanged += (_, _) => ProjectDetail();
        events.KeyDown += (_, args) =>
        {
            if (args.Key == Key.F5)
            {
                model.LoadCommand.Execute(null);
                args.Handled = true;
            }
        };

        var tools = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"),
            Children = { category, correlation, clear, open }
        }.WithSpacing(columnGap: 8);
        Grid.SetColumn(correlation, 1);
        Grid.SetColumn(clear, 2);
        Grid.SetColumn(open, 3);
        var eventCard = Named(WorkspaceChrome.Card(new StackPanel { Children =
            {
                Heading("Events", 16), tools, feedback, events, older, detail
            } }.WithSpacing(gap: 8)).WithSpacing(padding: new Thickness(12)), "Diagnostics.EventsCard");
        var configurationCard = Named(WorkspaceChrome.Card(new StackPanel { Children =
            {
                Heading("Active configuration", 16), Path("Configuration file", configurationPath),
                Path("Local database", catalogPath), Path("Local Music Root", musicRoot), levels
            } }.WithSpacing(gap: 8)).WithSpacing(padding: new Thickness(12)), "Diagnostics.ActiveConfigurationCard");
        Content = new StackPanel { Children = { PageTitle, eventCard, configurationCard } }.WithSpacing(gap: 10);
        category.SelectionChanged += (_, _) => ApplyFilter();
        correlation.TextChanged += (_, _) => ApplyFilter();
        AttachedToVisualTree += (_, _) => { model.PropertyChanged += ModelChanged; Project(); };
        DetachedFromVisualTree += (_, _) => model.PropertyChanged -= ModelChanged;
        Project();
    }

    /// <summary>Loads the current events and active configuration when the shell enters Diagnostics.</summary>
    internal void Show(bool visible)
    {
        IsVisible = visible;
        if (visible && !displayed)
        {
            model.LoadResolvedSettingsCommand.Execute(null);
            model.LoadCommand.Execute(null);
        }
        displayed = visible;
    }

    private void ApplyFilter()
    {
        if (projecting)
            return;
        var input = correlation.Text?.Trim();
        Guid? id = null;
        if (!string.IsNullOrEmpty(input))
        {
            if (!Guid.TryParse(input, out var parsed))
            {
                feedback.Text = "Enter a complete correlation ID.";
                feedback.IsVisible = true;
                return;
            }
            id = parsed;
        }
        var filter = model.Filter with { Category = category.SelectedItem as string is { } name && name != All ? name : null, CorrelationId = id };
        if (filter == model.Filter)
        {
            ProjectFeedback();
            return;
        }
        model.Filter = filter;
        model.LoadCommand.Execute(null);
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs args) => Project();

    private void Project()
    {
        if (!ReferenceEquals(shown, model.Page))
        {
            shown = model.Page;
            if (shown is { } page)
            {
                foreach (var item in page.Entries)
                    observedCategories.Add(item.Category);
                events.ItemsSource = page.Entries;
                older.CommandParameter = page.NextPage;
                older.IsVisible = page.NextPage is not null;
            }
        }
        projecting = true;
        try
        {
            if (category.ItemsSource is not string[] options || options.Length != observedCategories.Count + 1)
                category.ItemsSource = new[] { All }.Concat(observedCategories).ToArray();
            category.SelectedItem = model.Filter.Category ?? All;
        }
        finally { projecting = false; }
        var settings = model.ResolvedSettings;
        configurationPath.Text = settings?.SettingsPath;
        catalogPath.Text = settings?.DatabasePath;
        musicRoot.Text = settings?.MusicRoot;
        levels.Text = settings is null ? string.Empty :
            "Logging · " + string.Join(" · ", settings.LogLevels.OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
                .Select(item => $"{item.Key}: {item.Value}"));
        ProjectFeedback();
        ProjectDetail();
    }

    private void ProjectFeedback()
    {
        feedback.Text = model.Failure is { } failure
            ? FailureText(failure)
            : model.Page is { Entries.IsEmpty: true } ? "No events match these filters." : string.Empty;
        feedback.IsVisible = feedback.Text.Length > 0;
    }

    private void ProjectDetail()
    {
        if (events.SelectedItem is not DiagnosticEntry entry)
        {
            detail.Text = string.Empty;
            detail.IsVisible = false;
            return;
        }
        var lines = new List<string> { $"{EventName(entry)} · Event {entry.Code}" };
        if (entry.CorrelationId is { } correlationId)
            lines.Add($"Correlation {correlationId}");
        if (entry.Exception is { } error)
        {
            lines.Add($"{error.Type} ({error.HResult:X8})");
            lines.AddRange(error.Frames);
        }
        detail.Text = string.Join(Environment.NewLine, lines);
        detail.IsVisible = true;
    }

    private void AddColumn(string title, string sortPath, double width, Func<DiagnosticEntry, string?> value)
    {
        events.Columns.Add(new DataGridTemplateColumn
        {
            Header = title, SortMemberPath = sortPath, Width = new DataGridLength(width), MinWidth = 32,
            CellTemplate = new FuncDataTemplate<DiagnosticEntry>((entry, _) => new TextBlock
            {
                Text = entry is null ? null : value(entry), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
            }.WithSpacing(margin: new Thickness(7, 3)))
        });
    }

    private static Control Path(string label, TextBlock value) => new StackPanel { Children = { Heading(label, 13), value } }.WithSpacing(gap: 3);

    private static string EventName(DiagnosticEntry entry) =>
        (int.TryParse(entry.Code, NumberStyles.None, CultureInfo.InvariantCulture, out var code) ? code : 0) switch
    {
        DesktopDiagnosticEvents.SettingsResolved => "Settings resolved",
        DesktopDiagnosticEvents.CatalogOpened => "Cache opened",
        DesktopDiagnosticEvents.SettingsReloaded => "Settings reloaded",
        _ => entry.Code
    };

    private static string FailureText(PresentationFailure failure) => (failure.Issues.FirstOrDefault()?.Code ?? failure.Code) switch
    {
        "log-folder-open-failed" => "The log folder could not be opened.",
        "log-folder-unconfigured" => "No log folder is configured for this desktop.",
        "invalid-diagnostics-page" => "The event page expired. Clear the filters and try again.",
        _ => "Diagnostics could not complete the action."
    };

    private static T Named<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }

    private static TextBlock Text() => new() { TextWrapping = TextWrapping.Wrap };
    internal TextBlock PageTitle { get; } = Heading("Diagnostics", 22);

    private static TextBlock Heading(string label, int size) => new() { Text = label, FontSize = size, FontWeight = FontWeight.SemiBold };
}
