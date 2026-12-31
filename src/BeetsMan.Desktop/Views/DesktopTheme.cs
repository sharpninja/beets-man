using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace BeetsMan.Desktop.Views;

/// <summary>Provides the shared native control and Details grid styles.</summary>
/// <remarks>2026-11-26: Use the same Avalonia styles for FR-CONFIG-001#ac-defaults and FR-LIBRARY-001#ac-browse in the app and screen verification.</remarks>
internal static class DesktopTheme
{
    private const string RowSurface = "BeetsRowSurface";
    private const string AlternateRowSurface = "BeetsAlternateRowSurface";
    private const string DataList = "beets-data-list";
    private const string NormalRow = "beets-normal-row";
    private const string AlternateRow = "beets-alternate-row";
    private const string DataListHeading = "beets-data-list-heading";
    internal static readonly IBrush SetupCanvas = new ImmutableSolidColorBrush(Color.Parse("#F4F6FB"));
    internal static readonly IBrush SetupInk = new ImmutableSolidColorBrush(Color.Parse("#20212A"));
    internal static readonly IBrush SetupMuted = new ImmutableSolidColorBrush(Color.Parse("#545762"));

    static DesktopTheme() => Visual.IsVisibleProperty.Changed.AddClassHandler<Control>((row, _) =>
    {
        if (row.Parent is Panel list && list.Classes.Contains(DataList))
            UpdateDataListRows(list);
    });

    /// <summary>Loads shared control styles using the platform theme until a local choice is read.</summary>
    /// <remarks>2026-11-26: Use the actual system theme for the STB07 inherited value under FR-SETTINGS-001#ac-precedence.</remarks>
    /// <remarks>2026-11-27: Initialize the shared whitespace resources for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
    internal static void Apply(Avalonia.Application application)
    {
        application.RequestedThemeVariant = ThemeVariant.Default;
        DesktopSpacing.Initialize(application);
        application.Styles.Add(new FluentTheme());
        application.Styles.Add(new StyleInclude(new Uri("avares://BeetsMan.Desktop/"))
        {
            Source = new Uri("avares://Avalonia.Controls.DataGrid/Themes/Fluent.xaml")
        });
        WorkspaceChrome.Apply(application);
        ApplyDataRowStyles(application);
    }

    /// <summary>Marks an explicitly rendered collection so each of its visible data rows gets a themed surface.</summary>
    /// <remarks>2026-12-29: Match custom rows to grid and list rows for TR-DESKTOPSTYLE-ARCH-001#ac-visible-row-order.</remarks>
    internal static T StyleDataList<T>(T list) where T : Panel
    {
        list.Classes.Add(DataList);
        list.Children.CollectionChanged += (_, _) => UpdateDataListRows(list);
        UpdateDataListRows(list);
        return list;
    }

    /// <summary>Excludes a fixed list heading from data row indexing.</summary>
    /// <remarks>2026-12-29: Keep the first actual entry at the normal surface under TR-DESKTOPSTYLE-ARCH-001#ac-visible-row-order.</remarks>
    internal static T StyleDataListHeading<T>(T heading) where T : Control
    {
        heading.Classes.Add(DataListHeading);
        return heading;
    }

    /// <summary>Adds a non-interactive row surface to a manually rendered grid.</summary>
    /// <remarks>2026-12-29: Use the shared brush pair for the record delivery table under TR-DESKTOPSTYLE-ARCH-001#ac-theme-row-surfaces.</remarks>
    internal static void AddGridRowSurface(Grid grid, int row, int visibleIndex)
    {
        var surface = new Border { IsHitTestVisible = false };
        surface.Bind(Border.BackgroundProperty, new DynamicResourceExtension(visibleIndex % 2 == 0 ? RowSurface : AlternateRowSurface));
        Grid.SetRow(surface, row);
        Grid.SetColumnSpan(surface, grid.ColumnDefinitions.Count);
        grid.Children.Add(surface);
    }

    /// <summary>Reindexes custom rows when filtering or moving entries changes their displayed order.</summary>
    /// <remarks>2026-12-29: Recompute visible parity for TR-DESKTOPSTYLE-ARCH-001#ac-visible-row-order.</remarks>
    private static void UpdateDataListRows(Panel list)
    {
        var index = 0;
        foreach (var row in list.Children)
        {
            var visible = row.IsVisible && !row.Classes.Contains(DataListHeading);
            var alternate = index % 2 != 0;
            row.Classes.Set(NormalRow, visible && !alternate);
            row.Classes.Set(AlternateRow, visible && alternate);
            if (visible)
                index++;
        }
    }

    /// <summary>Provides alternating data surfaces through the active theme and the item container order.</summary>
    /// <remarks>2026-12-29: Share the light and dark surfaces for TR-DESKTOPSTYLE-ARCH-001#ac-theme-row-surfaces.</remarks>
    private static void ApplyDataRowStyles(Avalonia.Application application)
    {
        var resources = new ResourceDictionary();
        resources.ThemeDictionaries.Add(ThemeVariant.Light, Surfaces("#FAFBFE", "#EEF2F9"));
        resources.ThemeDictionaries.Add(ThemeVariant.Dark, Surfaces("#272D3B", "#31394A"));
        application.Resources.MergedDictionaries.Add(resources);
        AddRows(selector => selector.Is<DataGridRow>(), DataGridRow.BackgroundProperty);
        AddRows(selector => selector.Is<ListBoxItem>(), ListBoxItem.BackgroundProperty);
        AddRows(selector => selector.Is<TreeViewItem>(), TreeViewItem.BackgroundProperty);
        AddRows(selector => selector.Is<ComboBoxItem>(), ComboBoxItem.BackgroundProperty);
        AddCustomRows(selector => selector.Is<Panel>(), Panel.BackgroundProperty);
        AddCustomRows(selector => selector.Is<Border>(), Border.BackgroundProperty);
        AddCustomRows(selector => selector.Is<Button>(), Button.BackgroundProperty);
        AddCustomRows(selector => selector.Is<TextBlock>(), TextBlock.BackgroundProperty);

        static ResourceDictionary Surfaces(string normal, string alternate) => new()
        {
            [RowSurface] = new ImmutableSolidColorBrush(Color.Parse(normal)),
            [AlternateRowSurface] = new ImmutableSolidColorBrush(Color.Parse(alternate))
        };

        void AddRows(Func<Selector?, Selector> rows, AvaloniaProperty property)
        {
            AddStyle(selector => rows(selector).NthChild(2, 1), property, RowSurface);
            AddStyle(selector => rows(selector).NthChild(2, 0), property, AlternateRowSurface);
        }

        void AddCustomRows(Func<Selector?, Selector> rows, AvaloniaProperty property)
        {
            AddStyle(selector => rows(selector.Is<Panel>().Class(DataList).Child()).Class(NormalRow), property, RowSurface);
            AddStyle(selector => rows(selector.Is<Panel>().Class(DataList).Child()).Class(AlternateRow), property, AlternateRowSurface);
        }

        void AddStyle(Func<Selector?, Selector> rows, AvaloniaProperty property, string resource)
        {
            application.Styles.Add(new Style(selector => rows(selector).Not(row => row.Class(":selected"))
                .Not(row => row.Class(":pointerover")).Not(row => row.Class(":pressed")).Not(row => row.Class(":disabled"))
                .Not(row => row.Class("accent")))
            {
                Setters = { new Setter(property, new DynamicResourceExtension(resource)) }
            });
        }
    }
}
