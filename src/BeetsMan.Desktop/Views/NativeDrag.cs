using System.Collections.Immutable;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace BeetsMan.Desktop.Views;

/// <summary>Starts native Avalonia drags from the original pointer press after it moves beyond the drag threshold.</summary>
/// <remarks>2026-11-26: Share gesture initiation between STB03 and STB10 for FR-LIBRARY-001#ac-browse and FR-FILESYNC-001#ac-playlist-drop.</remarks>
internal static class NativeDrag
{
    /// <summary>Moves a single occurrence relative to another entry or appends it to the visible order.</summary>
    /// <remarks>2026-11-26: Use the same insertion rules for STB03 playlist drafts and STB04 queues.</remarks>
    internal static ImmutableArray<Guid> MoveEntry(IEnumerable<Guid> orderedIds, Guid moved, Guid? anchor, bool before)
    {
        var proposed = orderedIds.ToList();
        if (!proposed.Remove(moved))
            return [];
        if (anchor is { } target)
        {
            var index = proposed.IndexOf(target);
            if (index < 0)
                return [];
            proposed.Insert(before ? index : index + 1, moved);
        }
        else
        {
            proposed.Add(moved);
        }
        return proposed.SequenceEqual(orderedIds) ? [] : [.. proposed];
    }

    /// <summary>Captures the source on press and allocates transfer data only if the pointer starts a drag.</summary>
    internal static void Attach(Control control, Func<PointerPressedEventArgs, Func<DataTransfer>?> capture, DragDropEffects effects)
    {
        PointerPressedEventArgs? start = null;
        Func<DataTransfer>? payload = null;
        Point origin = default;
        control.AddHandler(InputElement.PointerPressedEvent, (_, args) =>
        {
            if (!args.GetCurrentPoint(control).Properties.IsLeftButtonPressed)
                return;
            start = args;
            payload = capture(args);
            origin = args.GetPosition(control);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        control.AddHandler(InputElement.PointerReleasedEvent, (_, args) =>
        {
            if (args.Pointer == start?.Pointer)
            {
                start = null;
                payload = null;
            }
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        control.AddHandler(InputElement.PointerMovedEvent, async (_, args) =>
        {
            if (start is not { } press || payload is not { } create || args.Pointer != press.Pointer ||
                !args.GetCurrentPoint(control).Properties.IsLeftButtonPressed)
                return;
            var distance = args.GetPosition(control) - origin;
            if (Math.Abs(distance.X) < 5 && Math.Abs(distance.Y) < 5)
                return;
            start = null;
            payload = null;
            args.Handled = true;
            args.Pointer.Capture(null);
            await DragDrop.DoDragDropAsync(press, create(), effects);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
    }
}
