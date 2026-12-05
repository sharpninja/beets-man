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
    internal static void Attach(Control control, Func<PointerPressedEventArgs, Func<DataTransfer>?> capture, DragDropEffects effects) =>
        AttachAsync(control, args => capture(args) is { } create ? _ => Task.FromResult<DataTransfer?>(create()) : null, effects);

    /// <summary>Waits for an authorized payload while the initiating gesture remains current.</summary>
    /// <remarks>2026-12-04: Resolve complete group drags without starting a stale native transfer for FR-MUSICGRID-001.</remarks>
    internal static void AttachAsync(Control control, Func<PointerPressedEventArgs, Func<CancellationToken, Task<DataTransfer?>>?> capture,
        DragDropEffects effects, Func<PointerPressedEventArgs, IDataTransfer, DragDropEffects, Task<DragDropEffects>>? transferToPlatform = null)
    {
        PointerPressedEventArgs? start = null;
        Func<CancellationToken, Task<DataTransfer?>>? payload = null;
        CancellationTokenSource? resolving = null;
        Point origin = default;
        control.AddHandler(InputElement.PointerPressedEvent, (_, args) =>
        {
            if (!args.GetCurrentPoint(control).Properties.IsLeftButtonPressed)
                return;
            resolving?.Cancel();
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
                resolving?.Cancel();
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
            payload = null;
            args.Handled = true;
            using var loading = new CancellationTokenSource();
            resolving = loading;
            try
            {
                args.Pointer.Capture(control);
                var transfer = await create(loading.Token);
                if (transfer is null || loading.IsCancellationRequested || !ReferenceEquals(start, press))
                {
                    (transfer as IDisposable)?.Dispose();
                    return;
                }
                start = null;
                args.Pointer.Capture(null);
                await (transferToPlatform ?? DragDrop.DoDragDropAsync)(press, transfer, effects);
            }
            catch (OperationCanceledException) when (loading.IsCancellationRequested) { }
            finally
            {
                if (ReferenceEquals(resolving, loading))
                {
                    resolving = null;
                    if (ReferenceEquals(args.Pointer.Captured, control))
                        args.Pointer.Capture(null);
                }
            }
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        control.DetachedFromVisualTree += (_, _) =>
        {
            start = null;
            payload = null;
            resolving?.Cancel();
        };
    }
}
