using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Extensions;
using BeetsMan.Desktop.Application.Playback;

namespace BeetsMan.Desktop.Bootstrap;

/// <summary>Supplies the single workspace's video dependencies to its native chooser.</summary>
/// <remarks>2026-12-29: Keep video lookup, preferences and shared audio in their existing owners for FR-MUSICVIDEO-001.</remarks>
/// <remarks>2026-12-29: Store the browser profile with the selected Beets Man data for FR-MUSICVIDEO-001#ac-single-source-fallback.</remarks>
internal sealed record DesktopVideoServices(IRequestDispatcher Dispatcher, Guid Origin, PluginWorkerSupervisor Workers,
    IVideoPreferenceStore Preferences, PlaybackSessionHandlers Playback, string BrowserProfileDirectory);
