using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Tests;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Measures the laid-out and visible hit area of an attached UI control.</summary>
/// <remarks>2026-11-28: Use ancestor clipping for the headless observations of TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
internal static class WhitespaceGeometry
{
    /// <summary>Counts input hits along both control centerlines using the attached visual tree.</summary>
    /// <remarks>2026-12-03: Distinguish interactive targets from reserved layout for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    internal static (int Horizontal, int Vertical) ObserveCenterlineHits(Control control, Window window)
    {
        if (!control.IsEffectivelyEnabled || control.TranslatePoint(default, window) is not { } origin)
            return (0, 0);
        var bounds = new Rect(origin, control.Bounds.Size);
        bool Hits(Point point) => window.InputHitTest(point) is Visual hit
            && (ReferenceEquals(control, hit) || hit.GetVisualAncestors().Contains(control));
        return (
            Enumerable.Range(0, (int)bounds.Width).Count(offset => Hits(new Point(bounds.X + offset + 0.5, bounds.Center.Y))),
            Enumerable.Range(0, (int)bounds.Height).Count(offset => Hits(new Point(bounds.Center.X, bounds.Y + offset + 0.5)))
        );
    }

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
