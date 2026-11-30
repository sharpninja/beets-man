using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace BeetsMan.Desktop.Views;

/// <summary>Projects an analog player control and sends either committed or live user changes.</summary>
/// <remarks>2026-11-26: Project acknowledged master gain and guard unsupported playback for FR-PLAYER-001#ac-transport.</remarks>
/// <remarks>2026-11-26: Let the mixer crossfader take over automatic fade as it moves for FR-PLAYER-001#ac-fade.</remarks>
/// <remarks>2026-11-26: Hold the live gain preview while the audio engine acknowledges the change for FR-PLAYER-001#ac-transport.</remarks>
internal sealed class PlaybackValueSlider(Func<double, Task> submit, bool live = false) : Slider
{
    private bool projecting;
    private bool dragging;
    private int pending;
    private double accepted;
    private double startValue;
    private IPointer? pointer;

    protected override Type StyleKeyOverride => typeof(Slider);

    /// <summary>Creates a slider that retains its local preview until the pointer is released.</summary>
    internal void Connect()
    {
        ValueChanged += async (_, _) =>
        {
            if (!projecting && (!dragging || live))
                await CommitAsync();
        };
        AddHandler(PointerPressedEvent, (_, args) =>
        {
            if (pointer is null && args.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                Begin();
                if (dragging)
                    pointer = args.Pointer;
            }
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, async (_, args) =>
        {
            if (pointer == args.Pointer)
                await EndAsync();
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerCaptureLostEvent, (_, args) =>
        {
            if (pointer == args.Pointer && (pointer.Captured is not Visual target || target != this && !this.IsVisualAncestorOf(target)))
                Cancel();
        }, handledEventsToo: true);
        DetachedFromVisualTree += (_, _) => Cancel();
    }

    /// <summary>Projects the last accepted value without issuing an edit.</summary>
    internal void Project(double value, bool enabled)
    {
        accepted = Math.Clamp(value, Minimum, Maximum);
        IsEnabled = enabled;
        if (!enabled)
            Cancel();
        else if (!dragging && pending == 0)
            Restore();
    }

    /// <summary>Captures the starting value of a user gesture.</summary>
    internal void Begin()
    {
        if (!IsEnabled || dragging)
            return;
        startValue = Value;
        dragging = true;
    }

    /// <summary>Sends a single changed value when the user finishes the gesture.</summary>
    internal async Task EndAsync()
    {
        var changed = !live && dragging && Value != startValue;
        dragging = false;
        pointer = null;
        if (changed)
            await CommitAsync();
        else if (pending == 0)
            Restore();
    }

    private async Task CommitAsync()
    {
        if (!IsEnabled || !live && Value == accepted)
            return;
        pending++;
        try { await submit(Value); }
        finally
        {
            pending--;
            if (!dragging && pending == 0)
                Restore();
        }
    }

    private void Cancel()
    {
        dragging = false;
        pointer = null;
        Restore();
    }

    private void Restore()
    {
        projecting = true;
        try { Value = accepted; }
        finally { projecting = false; }
    }
}
