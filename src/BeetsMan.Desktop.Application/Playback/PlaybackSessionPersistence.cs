using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Replication;

using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.Playback;

/// <summary>Preserves queue order and position by queue occurrence across restarts.</summary>
/// <remarks>2026-11-24: Preserve playback and queue state for FR-PLAYER-001#ac-transport and TR-RECORDS-ARCH-001#ac-litedb-repositories.</remarks>
/// <remarks>2026-11-25: Reuse the active play on resumption for FR-RECORDS-001#ac-offline.</remarks>
public sealed record PlaybackCheckpoint(Guid SessionId, long CheckpointRevision, long QueueRevision,
    ImmutableArray<QueueEntry> Queue, Guid? ActiveEntryId, TimeSpan Position, bool Shuffle, RepeatMode Repeat,
    PlaylistQueueBinding? PlaylistBacking = null, PlaybackPlayOccurrence? ActivePlay = null, bool WasPlaying = false)
{
    /// <summary>Gets the owner of the active or retained Manual occurrences.</summary>
    /// <remarks>2026-12-29: Preserve the exact native binding through restarts and source switches for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
    public RecordingCatalogScope? ManualCatalog { get; init; }

    /// <summary>Indicates that a legacy Manual queue could not be associated with its original native binding.</summary>
    /// <remarks>2026-12-29: Keep unresolved rows intact for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
    public bool ManualCatalogUnresolved { get; init; }

    /// <summary>Gets the manual occurrences retained while playing from another queue source.</summary>
    /// <remarks>2026-12-29: Preserve manual order and checks across a playlist-backed restart for FR-PLAYQUEUE-001#ac-mode-order and ac-check-persistence.</remarks>
    public ImmutableArray<QueueEntry> RetainedManualQueue { get; init; } = [];

    /// <summary>Gets the active catalog album, if any.</summary>
    /// <remarks>2026-12-29: Restore Album mode with its exact owner for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
    public NativeAlbumQueueIdentity? NativeAlbum { get; init; }

    /// <summary>Gets the durable unchecked album member keys.</summary>
    /// <remarks>2026-12-29: Preserve separate album choices for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
    public ImmutableArray<UncheckedAlbumMember> UncheckedAlbumMembers { get; init; } = [];

    /// <summary>Gets the optical layout saved as the current Album before restart.</summary>
    /// <remarks>2026-12-29: Require explicit disc selection on reopen for FR-PLAYQUEUE-001#ac-cd-album-mode.</remarks>
    public string? OpticalLayoutDigest { get; init; }

    /// <summary>Gets the physical track numbers for the optical checkpoint's ordered occurrences.</summary>
    /// <remarks>2026-12-29: Persist optical reference identity for TR-RECORDS-ARCH-001#ac-litedb-c4-entities.</remarks>
    public ImmutableArray<OpticalQueueTrack> OpticalTracks { get; init; } = [];

    /// <summary>Gets the durable optical checks for all observed discs.</summary>
    /// <remarks>2026-12-29: Rebind checks to the same media layout after reopening for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
    public ImmutableArray<Guid> UncheckedOpticalEntries { get; init; } = [];

    /// <summary>Gets the source choice to commit atomically with the checkpoint, if the command made one.</summary>
    /// <remarks>2026-12-29: Carry the write intent without storing it in the checkpoint document for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
    public AlbumSourceCheckEdit? AlbumSourceCheckEdit { get; init; }
}

/// <summary>Ties an already recorded play to the track and queue occurrence it started.</summary>
public sealed record PlaybackPlayOccurrence(Guid PlayId, Guid TrackId, Guid? QueueEntryId);

/// <summary>Records the playlist source and the last requested auto-save for the current queue.</summary>
/// <remarks>2026-11-24: Preserve playlist provenance and pending replay across restart for FR-PLAYER-001#ac-queue-autosave.</remarks>
/// <remarks>2026-11-24: Keep local staged saves separate from earlier direct attempts for FR-LIBRARY-002#ac-batch-local.</remarks>
/// <remarks>2026-11-24: The stage receipt also links to the settled batch result after publication for FR-LIBRARY-002#ac-batch-commit.</remarks>
public sealed record PlaylistQueueBinding(PlaylistVersion Version, string Name, OperationKey? LastSave = null, LibraryBatchStageReceipt? StagedSave = null)
{
    /// <summary>Gets the native source's library and local catalog pair, when the playlist has an admitted native owner.</summary>
    /// <remarks>2026-12-29: Preserve the chosen catalog in TR-RECORDS-ARCH-001#ac-litedb-c4-entities.</remarks>
    public RecordingCatalogScope? NativeCatalog { get; init; }

    /// <summary>Gets the verified shared catalog that owns the exact saved playlist.</summary>
    /// <remarks>2026-11-30: Restore shared queue ownership for FR-PLAYER-001#ac-queue-autosave and TR-PEERSYNC-ARCH-001#ac-scoped-effects.</remarks>
    public DirectPeerCatalogTarget? DirectCatalog { get; init; }

    /// <summary>Gets the exact accepted Registered local playlist workspace behind this queue.</summary>
    /// <remarks>2026-12-05: FR-PLAYER-001#ac-queue-autosave preserves the original accepted baseline across close and replay.</remarks>
    public RegisteredNativePlaylistScope? RegisteredCatalog { get; init; }
}

/// <summary>Reads and commits detached, versioned playback checkpoints.</summary>
public interface IPlaybackCheckpointStore
{
    /// <summary>Returns the saved checkpoint or an empty successful result for a new session.</summary>
    Task<Outcome<PlaybackCheckpoint?>> ReadCheckpointAsync(Guid sessionId, CancellationToken cancellationToken);

    /// <summary>Commits the checkpoint at the expected storage revision.</summary>
    Task<Outcome<PlaybackCheckpoint>> SaveCheckpointAsync(PlaybackCheckpoint checkpoint, long expectedRevision, CancellationToken cancellationToken);
}

/// <summary>Reads the desktop-local opt-in before startup can play any audio.</summary>
/// <remarks>2026-11-25: Gate playback on restart for FR-PLAYER-001#ac-resume-playback-after-restart.</remarks>
public interface IPlaybackRestartPreference
{
    Task<Outcome<bool>> ReadRestartPreferenceAsync(CancellationToken token);
}

/// <summary>Stages a new play with the detached playback checkpoint in one local transaction.</summary>
/// <remarks>2026-11-25: Record actual starts once and replay them offline for FR-RECORDS-001#ac-offline.</remarks>
public interface IPlaybackHistoryCheckpointStore : IPlaybackCheckpointStore
{
    Task<Outcome<PlaybackCheckpoint>> SaveCheckpointWithPlayAsync(PlaybackCheckpoint checkpoint, long expectedRevision,
        LibraryRecordScope scope, RecordPlay play, CancellationToken token);
}

/// <summary>Persists the queue checkpoint and its requested playlist publication on a single write lane.</summary>
/// <remarks>2026-11-24: Add the queue publication durability seam for FR-PLAYER-001#ac-queue-autosave and FR-RECORDS-001#ac-offline.</remarks>
public interface IQueuePlaylistSaveStore : IPlaybackCheckpointStore
{
    /// <summary>Atomically commits the queue change and its pending playlist publication.</summary>
    Task<Outcome<PlaybackCheckpoint>> StageQueueSaveAsync(PlaybackCheckpoint checkpoint, long expectedRevision,
        PendingPlaylistSave operation, CancellationToken cancellationToken);

    /// <summary>Reads a known operation by origin and operation identity.</summary>
    Task<Outcome<PendingPlaylistSave?>> ReadQueueSaveAsync(OperationKey key, CancellationToken cancellationToken);

    /// <summary>Returns the session's pending publication intents in queue revision order.</summary>
    Task<Outcome<ImmutableArray<PendingPlaylistSave>>> ReadPendingQueueSavesAsync(Guid sessionId, CancellationToken cancellationToken);

    /// <summary>Persists a pinned attempt or terminal result while the corresponding operation is still pending.</summary>
    Task<Outcome<PendingPlaylistSave>> RecordQueueSaveAsync(PendingPlaylistSave operation, CancellationToken cancellationToken);
}

/// <summary>Commits the private queue checkpoint and its reviewed save in one desktop transaction.</summary>
/// <remarks>2026-11-24: Prevent partial stage or checkpoint updates for FR-LIBRARY-002#ac-batch-local and ac-batch-revert.</remarks>
public interface IQueuePlaylistBatchStore
{
    Task<Outcome<LibraryBatchStageReceipt>> StageQueueBatchSaveAsync(PlaybackCheckpoint checkpoint, long expectedRevision,
        Func<ILibraryBatchRepository, Outcome<LibraryBatchStageReceipt>> stage, CancellationToken token);
}
