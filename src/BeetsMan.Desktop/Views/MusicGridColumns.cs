using System.Globalization;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace BeetsMan.Desktop.Views;

/// <summary>Measures visible headings and fits a divider to the complete loaded grid source.</summary>
/// <remarks>2026-11-27: Share font-relative minimums, width limits, and divider fitting for FR-LIBRARY-003#ac-fit-and-wrap.</remarks>
/// <remarks>2026-11-27: Recalculate font-relative column widths when header padding changes for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed class MusicGridColumnLayout<TRow>
{
    // Match the Avalonia DataGrid header's native resize region in device-independent units.
    private const double DividerRegion = 5;
    private readonly DataGrid grid;
    private readonly Dictionary<DataGridColumn, ColumnSettings> settings = [];
    private readonly Dictionary<DataGridColumn, HeaderMeasurement> measuredHeaders = [];
    private readonly ConditionalWeakTable<DataGridColumnHeader, DataGridColumnHeader> spacedHeaders = new();
    private DataGridColumnHeadersPresenter? headers;

    /// <summary>Attaches minimum-width updates and the double-click divider gesture to a grid.</summary>
    /// <remarks>2026-11-27: Keep ordinary header clicks and drag sizing on Avalonia's existing paths for FR-LIBRARY-003#ac-fit-and-wrap.</remarks>
    internal MusicGridColumnLayout(DataGrid grid)
    {
        this.grid = grid;
        grid.TemplateApplied += (_, args) => headers = args.NameScope.Find("PART_ColumnHeadersPresenter") as DataGridColumnHeadersPresenter;
        grid.LayoutUpdated += (_, _) => UpdateMinimums();
        grid.AddHandler(InputElement.PointerPressedEvent, FitDivider, RoutingStrategies.Tunnel);
    }

    /// <summary>Registers the displayed text and any minimum needed by the cell template.</summary>
    /// <remarks>2026-11-27: Measure offscreen rows and keep all five Rating stars reachable for FR-LIBRARY-003#ac-fit-and-wrap and ac-track-rating.</remarks>
    internal void Add(DataGridColumn column, Func<TRow, string>? text = null, double textEms = 0, double templateWidth = 0) =>
        settings.Add(column, new(text, textEms, templateWidth));

    /// <summary>Forgets measurements when Library replaces the category's columns.</summary>
    /// <remarks>2026-11-27: Scope sizing to the current visible category for FR-LIBRARY-003#ac-fit-and-wrap.</remarks>
    internal void Clear()
    {
        settings.Clear();
        measuredHeaders.Clear();
    }

    /// <summary>Applies each column's effective heading font, whitespace, and cell minimum.</summary>
    /// <remarks>2026-11-27: Apply the same minimum-width rule to Library and both Queue layouts for FR-LIBRARY-003#ac-fit-and-wrap.</remarks>
    private void UpdateMinimums()
    {
        if (headers is null)
            return;

        foreach (var header in headers.Children.OfType<DataGridColumnHeader>())
        {
            if (header.Content is not string title || FindColumn(header) is not { } column || !settings.TryGetValue(column, out var options))
                continue;

            _ = spacedHeaders.GetValue(header, static item => item.WithSpacing(padding: item.Padding));
            var measurement = MeasureHeader(header, title, Maximum(column));
            if (measuredHeaders.TryGetValue(column, out var previous) && previous == measurement)
                continue;

            measuredHeaders[column] = measurement;
            var readingWidth = options.TextEms * measurement.FontSize + measurement.Padding;
            var minimum = Math.Max(Math.Max(measurement.Width, readingWidth), options.TemplateWidth);
            column.MinWidth = Math.Min(measurement.Maximum, Math.Ceiling(minimum));
        }
    }

    /// <summary>Consumes the second left press at a divider and leaves header bodies and row gestures alone.</summary>
    /// <remarks>2026-11-27: Choose the same column on either side of the divider for FR-LIBRARY-003#ac-fit-and-wrap.</remarks>
    private void FitDivider(object? sender, PointerPressedEventArgs args)
    {
        if (args.ClickCount != 2 || (args.Source as Visual)?.FindAncestorOfType<DataGridColumnHeader>(includeSelf: true) is not { } header ||
            !args.GetCurrentPoint(header).Properties.IsLeftButtonPressed || FindColumn(header) is not { } hit)
            return;

        var x = args.GetPosition(header).X;
        DataGridColumn? column = null;
        if (header.Bounds.Width - x <= DividerRegion)
            column = hit;
        else if (x <= DividerRegion)
            column = grid.Columns.Where(candidate => candidate.IsVisible && candidate.DisplayIndex < hit.DisplayIndex)
                .MaxBy(candidate => candidate.DisplayIndex);
        if (column is null || !grid.CanUserResizeColumns || !column.CanUserResize || !settings.TryGetValue(column, out var options))
            return;

        args.Handled = true;
        FitColumn(column, options);
    }

    /// <summary>Fits one column and retains the actual widths of its neighboring columns.</summary>
    /// <remarks>2026-11-27: Use loaded data for virtualized rows and preserve neighboring widths for FR-LIBRARY-003#ac-fit-and-wrap.</remarks>
    private void FitColumn(DataGridColumn column, ColumnSettings options)
    {
        var maximum = Maximum(column);
        var minimum = Math.Min(column.MinWidth, maximum);
        var width = Math.Max(minimum, options.TemplateWidth);
        if (options.Text is { } getText && grid.ItemsSource is { } items)
        {
            var textCells = grid.GetVisualDescendants().OfType<TextBlock>().Where(text => text.Tag is WrappingMusicColumn).ToArray();
            var sample = textCells.FirstOrDefault(text => ReferenceEquals(text.Tag, column)) ?? textCells.FirstOrDefault();
            var cell = sample?.FindAncestorOfType<DataGridCell>();
            var padding = sample is null ? 0 : Horizontal(sample.Margin) + Horizontal(sample.Padding);
            if (cell is not null)
                padding += Horizontal(cell.Padding) + Horizontal(cell.BorderThickness);
            if (grid.GridLinesVisibility is DataGridGridLinesVisibility.Vertical or DataGridGridLinesVisibility.All)
                padding += 1;
            var face = new Typeface(sample?.FontFamily ?? grid.FontFamily, sample?.FontStyle ?? grid.FontStyle,
                sample?.FontWeight ?? grid.FontWeight, sample?.FontStretch ?? grid.FontStretch);
            var size = sample?.FontSize ?? grid.FontSize;
            var direction = sample?.FlowDirection ?? grid.FlowDirection;
            foreach (var row in items.OfType<TRow>())
                width = Math.Max(width, TextWidth(getText(row), face, size, direction) + padding);
        }
        var fitted = Math.Clamp(Math.Ceiling(width), minimum, maximum);
        if (Math.Abs(fitted - column.ActualWidth) < 0.5)
            return;

        // Star sizing redistributes spare width. Preserve the current neighbors when fitting one explicit pixel width.
        var neighbors = grid.Columns.Where(other => other != column && other.IsVisible && other.Width.IsStar)
            .Select(other => (Column: other, Width: other.ActualWidth)).ToArray();
        foreach (var (neighbor, actualWidth) in neighbors)
            neighbor.Width = new(actualWidth);
        column.Width = new(fitted);
    }

    /// <summary>Finds the column that supplied the displayed header.</summary>
    private DataGridColumn? FindColumn(DataGridColumnHeader header) => grid.Columns.FirstOrDefault(column => Equals(column.Header, header.Content));

    /// <summary>Uses the column-specific maximum when present, or the owning grid's default.</summary>
    private double Maximum(DataGridColumn column) => double.IsFinite(column.MaxWidth) ? column.MaxWidth : grid.MaxColumnWidth;

    /// <summary>Reads the effective heading style and reserved indicator space.</summary>
    private static HeaderMeasurement MeasureHeader(DataGridColumnHeader header, string title, double maximum)
    {
        var sortSpace = header.TryFindResource("DataGridSortIconMinWidth", out var resource) && resource is double width ? width : 0;
        var padding = Horizontal(header.Padding) + Horizontal(header.BorderThickness);
        var face = new Typeface(header.FontFamily, header.FontStyle, header.FontWeight, header.FontStretch);
        return new(title, face, header.FontSize, header.FlowDirection, padding, sortSpace, maximum);
    }

    /// <summary>Measures an unwrapped displayed value using the active UI culture.</summary>
    private static double TextWidth(string text, Typeface face, double fontSize, FlowDirection direction) =>
        new FormattedText(text, CultureInfo.CurrentUICulture, direction, face, fontSize, Brushes.Transparent).WidthIncludingTrailingWhitespace;

    private static double Horizontal(Thickness value) => value.Left + value.Right;

    private sealed record ColumnSettings(Func<TRow, string>? Text, double TextEms, double TemplateWidth);

    private readonly record struct HeaderMeasurement(string Title, Typeface Font, double FontSize, FlowDirection Direction, double Padding,
        double SortSpace, double Maximum)
    {
        internal double Width => TextWidth(Title, Font, FontSize, Direction) + Padding + SortSpace + FontSize / 3;
    }
}

/// <summary>Wraps a standard themed DataGrid text cell without changing its binding or sort path.</summary>
/// <remarks>2026-11-27: Make Library and Queue cells use available space and grow the row for FR-LIBRARY-003#ac-fit-and-wrap.</remarks>
/// <remarks>2026-11-27: Use effective grid text insets for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed class WrappingMusicColumn : DataGridTextColumn
{
    /// <inheritdoc />
    protected override Control GenerateElement(DataGridCell cell, object dataItem)
    {
        var text = (TextBlock)base.GenerateElement(cell, dataItem);
        text.TextWrapping = TextWrapping.Wrap;
        text.TextTrimming = TextTrimming.None;
        text.Tag = this;
        text.Loaded += BindCellSpacing;
        return text;
    }

    private static void BindCellSpacing(object? sender, RoutedEventArgs args)
    {
        if (sender is TextBlock text)
        {
            text.Loaded -= BindCellSpacing;
            text.WithSpacing(margin: text.Margin, padding: text.Padding);
        }
    }
}
