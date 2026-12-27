using BeetsMan.Desktop.Application.Playback;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BeetsMan.Desktop.Presentation;

public sealed partial class SettingsViewModel
{
    [ObservableProperty] private NativePlaybackSettingsSnapshot? nativePlaybackSettings;

    /// <summary>Loads the current private playback settings for the visible Settings category.</summary>
    /// <remarks>2026-12-27: Open the exact local settings for FR-PLAYBACKPROFILE-001#ac-loudness and ac-genre-eq.</remarks>
    [RelayCommand]
    private Task OpenNativePlaybackSettingsAsync(CancellationToken token) =>
        ReadAsync(new GetNativePlaybackSettings(), "native-playback-settings", result => NativePlaybackSettings = result, token);

    /// <summary>Applies the caller's original and updated local policy snapshots.</summary>
    /// <remarks>2026-12-27: Retain the previous applied values and surface stale writes for TR-PLAYBACKPROFILE-ARCH-001#ac-contract.</remarks>
    [RelayCommand]
    private Task ApplyNativePlaybackSettingsAsync(SaveNativePlaybackSettings? edit, CancellationToken token) =>
        edit is null ? Task.CompletedTask : WriteAsync(edit, result => NativePlaybackSettings = result, token);
}
