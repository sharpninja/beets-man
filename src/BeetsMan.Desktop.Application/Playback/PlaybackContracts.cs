using System.Collections.Immutable;
using System.Text.Json.Serialization;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;

namespace BeetsMan.Desktop.Application.Playback;

/// <summary>Lists the operations supported by the active playback backend.</summary>
/// <remarks>2026-11-24: Define the shared player and queue contracts for FR-PLAYER-001#ac-transport, ac-mix, ac-fade and ac-queue-autosave.</remarks>
[Flags]
public enum PlaybackCapabilities { None = 0, Transport = 1, Seek = 2, Volume = 4, Mixer = 8, Equalizer = 16, Visualization = 32 }

/// <summary>Identifies one of the two independently cued decks.</summary>
public enum DeckId { A, B }

/// <summary>Describes the current transport state.</summary>
public enum TransportStatus { Stopped, Playing, Paused }

/// <summary>Identifies an explicit transport request.</summary>
/// <remarks>2026-11-25: Resolve toggle atomically in the playback lane for FR-SETTINGS-001#ac-shortcuts.</remarks>
public enum TransportAction { Play, Pause, Next, Previous, Stop, TogglePlayPause }

/// <summary>Determines whether enqueueing starts playback of the selection.</summary>
public enum EnqueueMode { Append, PlayNow }

/// <summary>Specifies the queue repetition policy.</summary>
public enum RepeatMode { Off, All, One }

/// <summary>Distinguishes queue-only edits from the outcome of a requested playlist save.</summary>
/// <remarks>2026-11-24: Distinguish a local batch stage for FR-LIBRARY-002#ac-batch-local.</remarks>
public enum QueueSaveStatus { NotRequested, Saved, Pending, Conflict, Failed, StagedInBatch }

/// <summary>Contains one occurrence of a track in the active queue.</summary>
public sealed record QueueEntry(Guid EntryId, Guid TrackId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? AlbumContextId = null)
{
    /// <summary>Gets whether this occurrence is eligible for queue transport.</summary>
    /// <remarks>2026-12-29: Apply independent checks per occurrence for FR-PLAYQUEUE-001#ac-checked-occurrence.</remarks>
    public bool IsChecked { get; init; } = true;
}

/// <summary>Captures queue order, revision, and its optional playlist backing.</summary>
public sealed record QueueSnapshot(long QueueRevision, ImmutableArray<QueueEntry> Entries, bool AutoSave, PlaylistVersion? BackingPlaylist = null,
    QueueSaveStatus SaveStatus = QueueSaveStatus.NotRequested, PlaylistSavedReceipt? SaveReceipt = null,
    bool Shuffle = false, RepeatMode Repeat = RepeatMode.Off, LibraryBatchStageReceipt? BatchSave = null)
{
    /// <summary>Gets the name captured when the queue was bound to its saved playlist.</summary>
    /// <remarks>2026-11-25: Expose the playlist shown beside the STB04 auto-save switch for FR-PLAYER-001#ac-queue-autosave.</remarks>
    public string? BackingPlaylistName { get; init; }

    /// <summary>Gets the selected shared catalog of the current queue backing.</summary>
    /// <remarks>2026-11-30: Report shared queue ownership for FR-PLAYER-001#ac-queue-autosave.</remarks>
    public DirectPeerCatalogTarget? DirectCatalog { get; init; }

    /// <summary>Gets the album that owns the current ordered queue, when one is active.</summary>
    /// <remarks>2026-12-29: Distinguish Album from Playlist and manual Queue for FR-PLAYQUEUE-001#ac-mode-order.</remarks>
    public NativeAlbumQueueIdentity? NativeAlbum { get; init; }

    /// <summary>Gets the selected optical Album.</summary>
    /// <remarks>2026-12-29: Expose native disc identity for FR-PLAYQUEUE-001#ac-cd-album-mode.</remarks>
    public OpticalAlbumQueue? OpticalAlbum { get; init; }

    /// <summary>Gets whether the queue retains a single Album's native ordering.</summary>
    /// <remarks>2026-12-29: Apply Album rules to catalog and optical playback for FR-PLAYQUEUE-001#ac-mode-order.</remarks>
    public bool IsAlbum => NativeAlbum is not null || OpticalAlbum is not null;

    /// <summary>Gets the durable unchecked optical occurrences independently of the selected catalog.</summary>
    /// <remarks>2026-12-29: Carry disc checks through source switches for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
    internal ImmutableArray<Guid> UncheckedOpticalEntries { get; init; } = [];

    /// <summary>Gets the retained unchecked album member keys for the session.</summary>
    /// <remarks>2026-12-29: Keep album choices across source switches for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
    internal ImmutableArray<UncheckedAlbumMember> UncheckedAlbumMembers { get; init; } = [];
}

/// <summary>Contains the state of a specific deck.</summary>
public sealed record DeckState(DeckId DeckId, Guid? TrackId, TimeSpan Position, TimeSpan? Duration,
    TransportStatus Status, bool Ready, double Gain, string? ErrorCode = null);

/// <summary>Identifies a failed native or configured playback engine attempt for the specified track.</summary>
/// <remarks>2026-11-25: Supply the playback alert for FR-SETTINGS-001#ac-precedence and FR-PLAYER-001#ac-transport.</remarks>
public sealed record PlaybackEngineFailure(Guid SessionId, Guid TrackId, string StrategyId, string Code);

/// <summary>Contains master output and fade settings reported by the playback owner.</summary>
public sealed record MasterOutput(double Gain, double CrossfaderPosition, bool AutoFadeEnabled, bool FadeActive,
    ImmutableArray<double> EqualizerBands, bool EqualizerBypassed, string? FadeErrorCode = null);

/// <summary>Contains the shared immutable state for all presentations of a playback session.</summary>
/// <remarks>2026-11-24: Carry the selected queue occurrence for FR-PLAYER-001#ac-transport, including repeated tracks.</remarks>
/// <remarks>2026-11-25: Expose the active engine and exact local profile identity for FR-CLI-001#ac-switch.</remarks>
/// <remarks>2026-12-27: Carry the selected recording separately from its original queue occurrence for FR-TRACKVERSION-001#ac-album-precedence.</remarks>
public sealed record PlaybackState(Guid SessionId, long Revision, QueueSnapshot Queue, PlaybackCapabilities Capabilities,
    TransportStatus Status, Guid? ActiveTrackId = null, TimeSpan Position = default, TimeSpan? Duration = null,
    ImmutableArray<DeckState> Decks = default, MasterOutput? Output = null, Guid? ActiveQueueEntryId = null,
    string StrategyId = PlaybackStrategyIds.SoundFlow, Guid? StrategyProfileId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RecordingPlaybackState? Recording = null)
{
    /// <summary>Gets the single equalizer the active native mixer reported.</summary>
    /// <remarks>2026-12-27: Surface the applied profile and its source for FR-PLAYBACKPROFILE-001#ac-eq-profiles.</remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AppliedPlaybackEqualizer? AppliedEqualizer { get; init; }

    /// <summary>Gets the native mixer's leveling result for its selected deck.</summary>
    /// <remarks>2026-12-27: Expose the target and applied gain for FR-PLAYBACKPROFILE-001#ac-loudness.</remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AppliedPlaybackLeveling? AppliedLeveling { get; init; }
}

/// <summary>Describes effective leveling after the headroom limit, before separate volume, fade, pan and EQ adjustments.</summary>
/// <remarks>2026-12-27: Disclose the actual leveling correction associated with FR-PLAYBACKPROFILE-001#ac-loudness.</remarks>
public sealed record AppliedPlaybackLeveling(DeckId Deck, Guid TrackId, double TargetLufs, double RequestedGainDb, double AppliedGainDb)
{
    /// <summary>Gets whether available headroom reduced the requested correction.</summary>
    public bool HeadroomLimited => AppliedGainDb < RequestedGainDb;
}

/// <summary>Reads the leveling result published by the active native mixer.</summary>
/// <remarks>2026-12-27: Keep the readback outside the callback for TR-PLAYBACKPROFILE-ARCH-001#ac-contract.</remarks>
public interface IPlaybackLevelingReadback
{
    /// <summary>Gets the selected deck's leveling result, or null when no measured leveling applies.</summary>
    AppliedPlaybackLeveling? ReadAppliedLeveling();
}

/// <summary>Describes the profile selected for the current native mixer output.</summary>
/// <remarks>2026-12-27: Report the actual mixer profile through TR-PLAYBACKPROFILE-ARCH-001#ac-contract.</remarks>
public sealed record AppliedPlaybackEqualizer(DeckId Deck, Guid? ProfileId, string? ProfileName, PlaybackProfileSource Source, bool Bypassed);

/// <summary>Reads the applied equalizer from the current output without changing it.</summary>
/// <remarks>2026-12-27: Use the mixer readback for FR-PLAYBACKPROFILE-001#ac-eq-profiles during manual and automatic blends.</remarks>
public interface IPlaybackEqualizerReadback
{
    /// <summary>Gets the currently applied configuration, or null when the output has no such readback.</summary>
    AppliedPlaybackEqualizer? ReadAppliedEqualizer();
}

/// <summary>Describes one scoped edit of preserve-order queue entries.</summary>
public abstract record QueueEdit
{
    public sealed record Reorder(ImmutableArray<Guid> OrderedEntryIds) : QueueEdit;
    public sealed record Remove(ImmutableArray<Guid> EntryIds) : QueueEdit;
}

/// <summary>Describes one gain or auto-fade adjustment.</summary>
public abstract record MixEdit
{
    public sealed record MasterGain(double Gain) : MixEdit;
    public sealed record DeckGain(DeckId DeckId, double Gain) : MixEdit;
    public sealed record CrossfaderPosition(double Position) : MixEdit;
    public sealed record AutoFadeEnabled(bool Enabled) : MixEdit;
}

/// <summary>Describes an equalizer edit.</summary>
public abstract record EqualizerEdit
{
    public sealed record ApplyBands(ImmutableArray<double> Bands) : EqualizerEdit;
    public sealed record ResetBands : EqualizerEdit;
    public sealed record Bypass(bool Enabled) : EqualizerEdit;
}

/// <summary>Describes a change to the queue's playback policy.</summary>
public abstract record QueuePlaybackEdit
{
    public sealed record Shuffle(bool Enabled) : QueuePlaybackEdit;
    public sealed record Repeat(RepeatMode Mode) : QueuePlaybackEdit;
}

/// <summary>Reads the active playback session.</summary>
public sealed record GetPlaybackState(Guid SessionId) : IQuery<PlaybackState>;

/// <summary>Initializes an already configured playback session using the desktop restart preference.</summary>
/// <remarks>2026-11-25: Resume eligible audio from the startup command for FR-PLAYER-001#ac-resume-playback-after-restart.</remarks>
public sealed record InitializePlayback(Guid SessionId) : ICommand<PlaybackState>;

/// <summary>Advances automatic transitions from the observed playback clock.</summary>
/// <remarks>2026-11-25: Separate fade progress from read-only queries for FR-PLAYER-001#ac-fade.</remarks>
public sealed record AdvancePlayback(Guid SessionId) : ICommand<PlaybackState>;

/// <summary>Checks the live primary position and saves it before normal desktop shutdown.</summary>
public sealed record SavePlaybackForRestart(Guid SessionId) : ICommand<PlaybackState>;

/// <summary>Adds ordered tracks to a playback session.</summary>
public sealed record EnqueueTracks(Guid SessionId, ImmutableArray<Guid> OrderedTrackIds, EnqueueMode Mode) : ICommand<PlaybackState>
{
    public MusicGridRowKey? SourceOccurrence { get; init; }
}

/// <summary>Controls the active track or the named deck.</summary>
public sealed record Transport(Guid SessionId, TransportAction Action, DeckId? DeckId = null) : ICommand<PlaybackState>;

/// <summary>Starts the exact queue occurrence identified by <paramref name="EntryId"/> on the primary deck.</summary>
/// <remarks>2026-11-26: Start playback from a queue row for FR-PLAYER-001#ac-transport, preserving queue contents and order.</remarks>
public sealed record PlayQueueEntry(Guid SessionId, Guid EntryId) : ICommand<PlaybackState>;

/// <summary>Seeks only the track captured at the start of the user's gesture.</summary>
public sealed record Seek(Guid SessionId, Guid ActiveTrackId, TimeSpan Position, DeckId? DeckId = null) : ICommand<PlaybackState>;

/// <summary>Prepares the requested track on a deck.</summary>
public sealed record CueDeck(Guid SessionId, DeckId DeckId, Guid TrackId) : ICommand<PlaybackState>;

/// <summary>Applies a mixer adjustment.</summary>
public sealed record SetMix(Guid SessionId, MixEdit Edit) : ICommand<PlaybackState>;

/// <summary>Applies an equalizer adjustment.</summary>
public sealed record SetEqualizer(Guid SessionId, EqualizerEdit Edit) : ICommand<PlaybackState>;

/// <summary>Applies a shuffle or repeat adjustment.</summary>
public sealed record SetQueuePlaybackOptions(Guid SessionId, QueuePlaybackEdit Edit) : ICommand<PlaybackState>;

/// <summary>Changes one occurrence's playback eligibility at the observed queue revision.</summary>
/// <remarks>2026-12-29: Preserve order and scope the check to its exact occurrence for FR-PLAYQUEUE-001#ac-checked-occurrence.</remarks>
public sealed record SetQueueOccurrenceCheck(Guid SessionId, Guid EntryId, long ExpectedQueueRevision, bool IsChecked) : ICommand<PlaybackState>;

/// <summary>Loads a playlist into the session at the specified committed version.</summary>
public sealed record LoadPlaylistQueue(Guid SessionId, Guid PlaylistId, long ExpectedPlaylistRevision) : ICommand<PlaybackState>;

/// <summary>Returns to the retained manual queue at the observed queue revision.</summary>
/// <remarks>2026-12-29: Separate saved playlist order from the manual queue for FR-PLAYQUEUE-001#ac-mode-order.</remarks>
public sealed record ReturnToManualQueue(Guid SessionId, long ExpectedQueueRevision) : ICommand<PlaybackState>;

/// <summary>Edits queue entries at the expected queue and backing playlist revisions.</summary>
public sealed record EditQueue(Guid SessionId, QueueEdit Edit, long ExpectedQueueRevision, long? ExpectedPlaylistRevision) : ICommand<PlaybackState>;

/// <summary>Changes auto-save for the current saved-playlist-backed queue.</summary>
public sealed record SetQueueAutoSave(Guid SessionId, bool Enabled, long ExpectedQueueRevision) : ICommand<PlaybackState>;

/// <summary>Activates a previously proposed playback strategy.</summary>
public sealed record ChangePlaybackStrategy(Guid SessionId, Guid ProposalId, long ExpectedRevision) : ICommand<PlaybackState>;
