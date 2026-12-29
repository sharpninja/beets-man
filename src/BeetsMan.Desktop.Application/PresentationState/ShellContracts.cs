using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Application.PresentationState;

/// <summary>Selects the desktop workspace.</summary>
/// <remarks>2026-11-24: Materialize documented contracts for FR-PLAYER-001#ac-modes, FR-FILESYNC-001#ac-arrival, and FR-DISPATCH-001#ac-update.</remarks>
/// <remarks>2026-11-26: Route SCR32 within Settings for FR-SETTINGS-001#ac-shortcuts.</remarks>
/// <remarks>2026-11-26: Route SCR29 through Settings for FR-BEETS-001#ac-open.</remarks>
/// <remarks>2026-11-26: Route SCR38 separately from browsing for FR-BEETS-001#ac-import and ac-recover.</remarks>
public enum Workspace { Bootstrap, Library, NowPlaying, Sync, Settings, Diagnostics, Extensions, HostLibrary, Records, Shortcuts, LibrarySettings, LibraryJobs }

/// <summary>Identifies a player presentation.</summary>
/// <remarks>2026-12-29: Add full-screen Now Playing for FR-PLAYQUEUE-001#ac-fullscreen-queue.</remarks>
public enum PresentationMode { Normal, Minimum, BoundedVisualization, FullVisualization, FullNowPlaying }

/// <summary>Distinguishes the reason an overlay was closed.</summary>
public enum OverlayCloseReason { Cancel, Close, Dismiss }

/// <summary>Selects a workspace and optionally its requested peer.</summary>
public sealed record WorkspaceRoute(Workspace Workspace, Guid? PeerId = null);

/// <summary>Selects a mode or restores the prior windowed presentation.</summary>
public sealed record ModeSelection(PresentationMode? Mode) { public static ModeSelection RestoreWindowed { get; } = new((PresentationMode?)null); }

/// <summary>Describes an overlay proposal and the application owner supplying its input.</summary>
public abstract record OverlayIntent
{
    public sealed record ChoosePresentation : OverlayIntent;
    public sealed record PairMediaPeer : OverlayIntent;
    public sealed record RegisterInstance(Guid LibraryId) : OverlayIntent;
    public sealed record RevokeInstance(Guid InstanceId, long RegistryRevision) : OverlayIntent;
    /// <summary>Opens the current shortcut owner's conflict review.</summary>
    /// <remarks>2026-11-26: Capture the SCR33 overlay identity for FR-SETTINGS-001#ac-shortcuts.</remarks>
    public sealed record ShortcutConflict : OverlayIntent;
    /// <summary>Opens the active Library Settings owner's host setup review.</summary>
    /// <remarks>2026-11-26: Keep the SCR35 review bound to the host owner for FR-BEETS-001#ac-open.</remarks>
    public sealed record HostLibrarySetup : OverlayIntent;
    /// <summary>Opens the guided import source selector.</summary>
    /// <remarks>2026-11-26: Keep SCR36 window-owned for FR-BEETS-001#ac-import.</remarks>
    public sealed record ImportSources : OverlayIntent;
    /// <summary>Reviews a specific item of a specific host job.</summary>
    /// <remarks>2026-11-26: Keep SCR37 pinned to the reviewed album for FR-BEETS-001#ac-import.</remarks>
    public sealed record ReviewImport(Guid JobId, Guid ItemId) : OverlayIntent;
    /// <summary>Opens the track tag editor for one catalog record.</summary>
    /// <remarks>2026-11-26: Pin SCR39 to the selected track for FR-BEETS-001#ac-edit.</remarks>
    public sealed record EditTags(Guid TrackId) : OverlayIntent;
    /// <summary>Reviews organization or removal of the exact ordered catalog selection.</summary>
    /// <remarks>2026-11-27: Pin SCR40 and SCR41 to the selection and revision for FR-BEETS-001#ac-edit.</remarks>
    public sealed record ReviewMaintenance(bool Organize, ImmutableArray<Guid> TrackIds, long CatalogRevision) : OverlayIntent;
    /// <summary>Reviews the retained operation against a particular host record revision.</summary>
    /// <remarks>2026-11-27: Pin SCR46 to the displayed comparison for FR-RECORDS-001#ac-offline.</remarks>
    public sealed record ResolveOfflineEdit(Guid ConflictId, long HostRevision) : OverlayIntent;
    /// <summary>Reviews replacement of one expired committed cursor.</summary>
    /// <remarks>2026-11-27: Pin SCR47 to the current replica for FR-RECORDS-001#ac-replicate.</remarks>
    public sealed record RecoverSnapshot(long Cursor) : OverlayIntent;
    /// <summary>Shows feedback for the active playlist draft's save attempt.</summary>
    /// <remarks>2026-11-27: Identify SCR04 separately from other modal owners for FR-DISPATCH-001#ac-update.</remarks>
    public sealed record PlaylistSaveError : OverlayIntent;
}

/// <summary>Identifies a currently active window-owned overlay.</summary>
public sealed record OverlayState(Guid OverlayId, Guid OwnerId, OverlayIntent Intent, string? FocusTarget = null);

/// <summary>Contains the current shell navigation, playback identity and overlay stack.</summary>
public sealed record ShellState(Guid WindowId, long Revision, WorkspaceRoute Route, PresentationMode Mode, PresentationMode PriorWindowedMode, Guid PlaybackSessionId, ImmutableArray<OverlayState> Overlays, string? FocusTarget = null);

/// <summary>Changes the active workspace.</summary>
public sealed record NavigateWorkspace(Guid WindowId, WorkspaceRoute Route) : ICommand<ShellState>;

/// <summary>Opens the requested overlay for its owner.</summary>
public sealed record OpenOverlay(Guid WindowId, Guid OwnerId, OverlayIntent Intent) : ICommand<ShellState>;

/// <summary>Applies or restores the requested player presentation.</summary>
public sealed record ChangePresentation(Guid WindowId, ModeSelection ModeOrRestore) : ICommand<ShellState>;

/// <summary>Closes the identified overlay and restores focus.</summary>
public sealed record CloseOverlay(Guid WindowId, Guid OverlayId, OverlayCloseReason Reason) : ICommand<ShellState>;

/// <summary>Applies one live registered Android connection transition.</summary>
public sealed record ApplyAndroidPeerArrival(Guid WindowId, Guid PeerId, long ConnectionGeneration) : ICommand<ShellState>;
