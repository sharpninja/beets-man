using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using BeetsMan.Desktop.Application.Library;

namespace BeetsMan.Desktop.Views;

/// <summary>Opens one saved playlist on click and starts a copy gesture from the same identity.</summary>
/// <remarks>2026-11-26: Supply the saved playlist drag source in STB10 for FR-FILESYNC-001#ac-playlist-drop.</remarks>
internal sealed class SavedPlaylistButton : Button
{
    protected override Type StyleKeyOverride => typeof(Button);
    private readonly PlaylistVersion playlist;

    /// <summary>Binds the label to the displayed saved playlist version.</summary>
    /// <remarks>2026-11-27: Permit dragging only actionable versions for FR-FILESYNC-001#ac-playlist-drop.</remarks>
    internal SavedPlaylistButton(PlaylistVersion playlist, string name)
    {
        this.playlist = playlist;
        Content = new TextBlock { Text = name, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis };
        HorizontalAlignment = HorizontalAlignment.Stretch;
        AutomationProperties.SetName(this, name);
        AutomationProperties.SetAutomationId(this, $"Library.SavedPlaylist.{playlist.PlaylistId:N}");
        NativeDrag.Attach(this, _ => IsEffectivelyEnabled ? CreatePayload : null, DragDropEffects.Copy);
    }

    /// <summary>Creates the same in-process payload used by the native pointer gesture.</summary>
    internal DataTransfer CreatePayload() => PlaylistDrag.Create(playlist.PlaylistId);
}
