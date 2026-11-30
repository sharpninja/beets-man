using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using BeetsMan.Desktop.Application.Configuration;

namespace BeetsMan.Desktop.Views;

/// <summary>Provides live resources for explicitly authored app margins, padding, and gaps.</summary>
/// <remarks>2026-11-27: Preserve Normal measurements and share the accepted layout for FR-SETTINGS-001#ac-ui-whitespace and TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal static class DesktopSpacing
{
    private static readonly ConditionalWeakTable<Avalonia.Application, SpacingResources> Applications = new();

    /// <summary>Registers a spacing resource dictionary with the application's theme styles.</summary>
    internal static void Initialize(Avalonia.Application app) => _ = Applications.GetValue(app, static owner => new(owner));

    /// <summary>Applies the accepted density to all consumers within the current application.</summary>
    internal static void Apply(string? value)
    {
        if (Avalonia.Application.Current is { } app && Applications.TryGetValue(app, out var resources))
            resources.Apply(value switch
            {
                AppearancePreferences.Minimal => 0.75,
                AppearancePreferences.Spacious => 1.25,
                _ => 1
            });
    }

    /// <summary>Binds layout properties to the shared resources using their original Normal measurements.</summary>
    internal static T WithSpacing<T>(this T control, double? gap = null, Thickness? margin = null, Thickness? padding = null,
        double? rowGap = null, double? columnGap = null, double? itemGap = null, double? lineGap = null) where T : Control
    {
        if (gap is { } normalGap && control is StackPanel stack)
            Bind(stack, StackPanel.SpacingProperty, normalGap);
        if (margin is { } normalMargin)
            Bind(control, Layoutable.MarginProperty, normalMargin);
        if (padding is { } normalPadding)
        {
            switch (control)
            {
                case Border border: Bind(border, Border.PaddingProperty, normalPadding); break;
                case TextBlock text: Bind(text, TextBlock.PaddingProperty, normalPadding); break;
                case TemplatedControl templated: Bind(templated, TemplatedControl.PaddingProperty, normalPadding); break;
            }
        }
        if (control is Grid grid)
        {
            if (rowGap is { } row)
                Bind(grid, Grid.RowSpacingProperty, row);
            if (columnGap is { } column)
                Bind(grid, Grid.ColumnSpacingProperty, column);
        }
        if (control is WrapPanel wrap)
        {
            if (itemGap is { } item)
                Bind(wrap, WrapPanel.ItemSpacingProperty, item);
            if (lineGap is { } line)
                Bind(wrap, WrapPanel.LineSpacingProperty, line);
        }
        return control;
    }

    private static void Bind<T>(Control control, StyledProperty<T> property, T baseline) where T : struct
    {
        if (Avalonia.Application.Current is not { } app || !Applications.TryGetValue(app, out var resources))
        {
            control.SetValue(property, baseline);
            return;
        }

        control.SetValue(property, baseline, BindingPriority.Style);
        control.Bind(property, new DynamicResourceExtension(resources.GetKey(property, baseline)));
    }

    private sealed record SpacingKey(AvaloniaProperty Property, object Baseline)
    {
        internal object Scale(double factor) => Baseline is Thickness inset
            ? new Thickness(inset.Left * factor, inset.Top * factor, inset.Right * factor, inset.Bottom * factor)
            : (double)Baseline * factor;
    }

    private sealed class SpacingResources
    {
        private readonly ResourceDictionary dictionary = new();
        private readonly HashSet<SpacingKey> keys = [];
        private double factor = 1;

        internal SpacingResources(Avalonia.Application app) => app.Resources.MergedDictionaries.Add(dictionary);

        internal SpacingKey GetKey<T>(StyledProperty<T> property, T baseline) where T : struct
        {
            var key = new SpacingKey(property, baseline);
            if (keys.Add(key))
                dictionary.Add(key, key.Scale(factor));
            return key;
        }

        internal void Apply(double acceptedFactor)
        {
            if (factor == acceptedFactor)
                return;
            factor = acceptedFactor;
            dictionary.SetItems(keys.Select(key => new KeyValuePair<object, object?>(key, key.Scale(acceptedFactor))));
        }
    }
}
