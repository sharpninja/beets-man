using Avalonia.Input;
using BeetsMan.Desktop.Application.Configuration;

namespace BeetsMan.Desktop.Views;

/// <summary>Converts Avalonia key events to the application's canonical shortcut grammar.</summary>
/// <remarks>2026-11-26: Keep the captured key and modifiers aligned with FR-SETTINGS-001#ac-shortcuts.</remarks>
internal static class ShortcutKeys
{
    /// <summary>Returns a canonical gesture when the event contains a supported non-modifier key.</summary>
    internal static string? FromEvent(KeyEventArgs input)
    {
        var key = input.Key switch
        {
            >= Key.D0 and <= Key.D9 => ((char)('0' + (int)input.Key - (int)Key.D0)).ToString(),
            >= Key.NumPad0 and <= Key.NumPad9 => ((char)('0' + (int)input.Key - (int)Key.NumPad0)).ToString(),
            Key.OemPlus or Key.Add => "Plus",
            Key.OemMinus or Key.Subtract => "Minus",
            Key.OemComma => "Comma",
            Key.OemPeriod or Key.Decimal => "Period",
            _ => input.Key.ToString()
        };
        var modifiers = input.KeyModifiers;
        var prefix = (modifiers.HasFlag(KeyModifiers.Control) ? "Ctrl+" : string.Empty) +
            (modifiers.HasFlag(KeyModifiers.Alt) ? "Alt+" : string.Empty) +
            (modifiers.HasFlag(KeyModifiers.Shift) ? "Shift+" : string.Empty) +
            (modifiers.HasFlag(KeyModifiers.Meta) ? "Meta+" : string.Empty);
        return ShortcutCatalog.NormalizeGesture(prefix + key);
    }
}
