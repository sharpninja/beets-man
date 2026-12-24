using System.Windows.Input;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Styling;

namespace BeetsMan.Desktop.Views;

internal static class WorkspaceChrome
{
    private const string BackdropBrush = "WorkspaceBackdropBrush";
    private const string SurfaceBrush = "WorkspaceSurfaceBrush";
    private const string OutlineBrush = "WorkspaceOutlineBrush";
    private const string SelectionBrush = "WorkspaceNavigationSelectionBrush";
    private const string IndicatorBrush = "WorkspaceNavigationIndicatorBrush";
    private const string NavigationClass = "workspace-navigation-item";
    private const string SelectedClass = "workspace-navigation-selected";

    internal static void Apply(Avalonia.Application app)
    {
        var resources = new ResourceDictionary();
        resources.ThemeDictionaries.Add(ThemeVariant.Light, Palette("#EEF1F9", "#FAFBFE", "#DCE1EB", "#DCE8FA", "#185ABD"));
        resources.ThemeDictionaries.Add(ThemeVariant.Dark, Palette("#1D2230", "#272D3B", "#485064", "#304668", "#9EC5FF"));
        app.Resources.MergedDictionaries.Add(resources);
        app.Styles.Add(new Style(selector => selector.OfType<Button>().Class(NavigationClass))
        {
            Setters =
            {
                new Setter(Button.BackgroundProperty, Brushes.Transparent),
                new Setter(Button.BorderThicknessProperty, new Thickness(3, 0, 0, 0)),
                new Setter(Button.BorderBrushProperty, Brushes.Transparent)
            }
        });
        app.Styles.Add(new Style(selector => selector.OfType<Button>().Class(NavigationClass).Class(SelectedClass))
        {
            Setters =
            {
                new Setter(Button.BackgroundProperty, new DynamicResourceExtension(SelectionBrush)),
                new Setter(Button.BorderBrushProperty, new DynamicResourceExtension(IndicatorBrush))
            }
        });
    }

    internal static void SetBackdrop(Panel workspace) =>
        workspace.Bind(Panel.BackgroundProperty, new DynamicResourceExtension(BackdropBrush));

    internal static Border Card(Control? content = null)
    {
        var card = new Border { Child = content, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1) };
        card.Bind(Border.BackgroundProperty, new DynamicResourceExtension(SurfaceBrush));
        card.Bind(Border.BorderBrushProperty, new DynamicResourceExtension(OutlineBrush));
        return card;
    }

    internal static Border SettingCard(string title, string automationId, Control actions, params Control[] details)
    {
        var description = new StackPanel { Children =
            { new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap } } }
            .WithSpacing(gap: 4);
        description.Children.AddRange(details);
        var row = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto"),
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Children = { description, actions }
        }.WithSpacing(columnGap: 12);
        actions.VerticalAlignment = VerticalAlignment.Center;
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(actions, 1);
        var stacked = false;
        row.SizeChanged += (_, args) =>
        {
            var narrow = args.NewSize.Width < 490;
            if (narrow == stacked)
                return;
            stacked = narrow;
            Grid.SetColumnSpan(description, stacked ? 2 : 1);
            Grid.SetRow(actions, stacked ? 1 : 0);
            Grid.SetColumn(actions, stacked ? 0 : 1);
            Grid.SetColumnSpan(actions, stacked ? 2 : 1);
            actions.HorizontalAlignment = stacked ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        };
        var card = Card(row).WithSpacing(padding: new Thickness(16, 12));
        AutomationProperties.SetAutomationId(card, automationId);
        return card;
    }

    internal static Button NavigationItem(string name, string id, ICommand? command, string? glyph = null)
    {
        var label = new TextBlock
        {
            Text = name, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center
        };
        var button = new Button
        {
            Content = glyph is null ? label : new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children = { new PathIcon { Data = Geometry.Parse(glyph), Width = 16, Height = 16 }, label }
            }.WithSpacing(gap: 10),
            Command = command,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            MinHeight = glyph is null ? 32 : 40
        }.WithSpacing(padding: new Thickness(10, 6));
        button.Classes.Add(NavigationClass);
        AutomationProperties.SetAutomationId(button, id);
        AutomationProperties.SetName(button, name);
        return WithDarkPressedContrast(button);
    }

    /// <summary>Applies the dark Fluent pressed-action colors without changing normal or hovered colors.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-startup-experience keeps the native setup and workspace actions above 4.5:1 in the pressed state.</remarks>
    internal static Button WithDarkPressedContrast(Button button)
    {
        var states = new ResourceDictionary();
        states.ThemeDictionaries.Add(ThemeVariant.Dark, new ResourceDictionary
        {
            ["ButtonBackgroundPressed"] = Brush("#35425A"),
            ["ButtonForegroundPressed"] = Brush("#F4F6FB")
        });
        button.Resources.MergedDictionaries.Add(states);
        return button;
    }

    internal static void Select(Button button, bool selected) => button.Classes.Set(SelectedClass, selected);

    private static ResourceDictionary Palette(string backdrop, string surface, string outline, string selection, string indicator) => new()
    {
        [BackdropBrush] = Brush(backdrop),
        [SurfaceBrush] = Brush(surface),
        [OutlineBrush] = Brush(outline),
        [SelectionBrush] = Brush(selection),
        [IndicatorBrush] = Brush(indicator)
    };

    private static IBrush Brush(string hex) => new SolidColorBrush(Color.Parse(hex));
}
