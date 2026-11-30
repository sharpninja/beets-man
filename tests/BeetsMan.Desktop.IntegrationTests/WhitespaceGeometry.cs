using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Tests;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Measures the laid-out and visible hit area of an attached UI control.</summary>
/// <remarks>2026-11-28: Use ancestor clipping for the headless observations of TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
internal static class WhitespaceGeometry
{
    internal static WhitespaceAssertions.TargetBounds Observe(Control control, Visual viewport)
    {
        var size = control.Bounds.Size;
        if (!control.IsEffectivelyVisible || control.TranslatePoint(default, viewport) is not { } origin)
            return new(size.Width, size.Height, 0, 0);
        var visible = new Rect(origin, size).Intersect(new Rect(viewport.Bounds.Size));
        foreach (var ancestor in control.GetVisualAncestors().TakeWhile(ancestor => ancestor != viewport))
        {
            if (ancestor.ClipToBounds && ancestor.TranslatePoint(default, viewport) is { } clipOrigin)
                visible = visible.Intersect(new Rect(clipOrigin, ancestor.Bounds.Size));
        }
        return new(size.Width, size.Height, visible.Width, visible.Height, control.IsFocused);
    }
}
