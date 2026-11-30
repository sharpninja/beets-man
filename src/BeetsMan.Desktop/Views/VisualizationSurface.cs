using System.Collections.Immutable;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using BeetsMan.Desktop.Application.Extensions;

namespace BeetsMan.Desktop.Views;

/// <summary>Draws current playback telemetry as a spectrum or waveform.</summary>
/// <remarks>2026-11-26: Render the delivered FR-PLUGINS-001#ac-visualize frame for SCR17 and SCR18 without generating replacement values.</remarks>
/// <remarks>2026-11-27: Reuse the existing plot at compact size in SCR12 for FR-PLAYER-001#ac-transport.</remarks>
internal sealed class VisualizationSurface(bool compact = false) : Control
{
    private static readonly IBrush Background = new ImmutableSolidColorBrush(Color.FromRgb(17, 37, 30));
    private static readonly IBrush Spectrum = new ImmutableSolidColorBrush(Color.FromRgb(86, 182, 130));
    private static readonly IPen Waveform = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(127, 216, 167)), 2);
    private VisualizationState? state;

    /// <summary>Gets the levels from the current accepted frame.</summary>
    internal ImmutableArray<float> Levels => state?.Frame?.Values ?? [];

    /// <summary>Updates the rendered frame, clearing it when the source reports detachment.</summary>
    internal void Project(VisualizationState? incoming)
    {
        state = incoming is { Supported: true, DetachedReason: null } ? incoming : null;
        InvalidateVisual();
    }

    /// <inheritdoc />
    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        context.FillRectangle(Background, bounds);
        var levels = Levels;
        var padding = compact ? new Thickness(8) : new Thickness(18, 58, 18, 14);
        if (levels.IsDefaultOrEmpty || bounds.Width <= padding.Left + padding.Right || bounds.Height <= padding.Top + padding.Bottom)
            return;
        var plot = bounds.Deflate(padding);
        if (state?.Choice == VisualizationChoice.Waveform && levels.Length > 1)
        {
            var step = plot.Width / (levels.Length - 1);
            for (var index = 1; index < levels.Length; index++)
                context.DrawLine(Waveform, At(index - 1), At(index));
            return;

            Point At(int index) => new(plot.X + index * step, plot.Y + (1 - Math.Clamp(levels[index], -1, 1)) * plot.Height / 2);
        }

        var width = plot.Width / levels.Length;
        for (var index = 0; index < levels.Length; index++)
        {
            var height = Math.Clamp(levels[index], 0, 1) * plot.Height;
            if (height > 0)
                context.FillRectangle(Spectrum, new Rect(plot.X + index * width, plot.Bottom - height, width * 0.86, height));
        }
    }
}
