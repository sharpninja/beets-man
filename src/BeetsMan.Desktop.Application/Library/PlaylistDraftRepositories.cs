using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Replication;

namespace BeetsMan.Desktop.Application.Library;

/// <summary>Identifies a durable pending operation across retries and application restarts.</summary>
/// <remarks>2026-11-24: Materialize local draft persistence for FR-RECORDS-001#ac-offline and TR-RECORDS-ARCH-001#ac-litedb-repositories.</remarks>
public readonly record struct OperationKey(Guid OriginInstanceId, Guid OperationId);

/// <summary>Distinguishes a pending save, a completed receipt, and a conflict requiring resolution.</summary>
public enum PendingPlaylistSaveStatus { Pending, Accepted, Conflicted, Rejected, Resolved }

/// <summary>Stores the exact ordered playlist and expected versions for a replayable save operation.</summary>
/// <remarks>2026-11-24: Record the source queue for FR-PLAYER-001#ac-queue-autosave and FR-RECORDS-001#ac-offline.</remarks>
public sealed record PendingPlaylistSave(OperationKey Key, Guid DraftId, long DraftRevision, PlaylistVersion? BasePlaylist,
    string Name, ImmutableArray<PlaylistEntry> Entries, PendingPlaylistSaveStatus Status, PlaylistSavedReceipt? Receipt = null,
    string? ConflictCode = null, long? ActualHostRevision = null, ImmutableArray<ValidationIssue> Issues = default,
    QueuePlaylistSaveSource? QueueSource = null)
{
    /// <summary>Gets the originating library on a save created by a conflict decision.</summary>
    /// <remarks>2026-11-27: Scope playlist replay under FR-RECORDS-001#ac-offline.</remarks>
    public Guid? ResolutionLibraryId { get; init; }

    /// <summary>Gets the original decision when this operation reapplies a reviewed conflict.</summary>
    /// <remarks>2026-11-27: Preserve the exact decision across replay for FR-RECORDS-001#ac-offline.</remarks>
    public ResolveReplicaConflict? ResolutionIntent { get; init; }

    /// <summary>Gets the recorded decision operation that settled this earlier proposal.</summary>
    public Guid? ResolutionOperationId { get; init; }
}

/// <summary>Identifies the originating playback queue and the prior save whose revision must be observed.</summary>
/// <remarks>2026-11-24: Preserve the intent and dependency chain for FR-PLAYER-001#ac-queue-autosave and FR-RECORDS-001#ac-offline.</remarks>
public sealed record QueuePlaylistSaveSource(Guid SessionId, long QueueRevision, string IntentHash, OperationKey? Predecessor,
    bool ExpectedRevisionPinned);

/// <summary>Reads local playlist drafts outside the writer callback.</summary>
/// <remarks>2026-11-25: Read recoverable named saves for FR-RECORDS-001#ac-offline.</remarks>
public interface IPlaylistDraftReader
{
    /// <summary>Reads one detached draft snapshot by its stable identifier.</summary>
    Task<Outcome<PlaylistDraft?>> ReadDraftAsync(Guid draftId, CancellationToken cancellationToken);

    /// <summary>Reads one origin's pending named saves in draft revision order.</summary>
    Task<Outcome<ImmutableArray<PendingPlaylistSave>>> ReadPendingDraftSavesAsync(Guid originInstanceId, CancellationToken cancellationToken);
}

/// <summary>Accesses ordered local draft state inside a write transaction.</summary>
public interface IPlaylistDraftRepository
{
    /// <summary>Looks up an existing draft.</summary>
    PlaylistDraft? Find(Guid draftId);

    /// <summary>Inserts a new draft.</summary>
    void Add(PlaylistDraft draft);

    /// <summary>Replaces the draft only when its stored revision matches.</summary>
    bool TryReplace(PlaylistDraft draft, long expectedRevision);
}

/// <summary>Accesses playlist operations and their receipts inside the same write transaction.</summary>
public interface IPendingPlaylistSaveRepository
{
    /// <summary>Resolves an attempted save by its stable operation key.</summary>
    PendingPlaylistSave? Find(OperationKey key);

    /// <summary>Records a new pending save and its replay payload.</summary>
    void Add(PendingPlaylistSave operation);

    /// <summary>Stores an observed outcome for an existing operation.</summary>
    bool TryReplace(PendingPlaylistSave operation, PendingPlaylistSaveStatus expected);
}

/// <summary>Specifies the collections participating in one local playlist write.</summary>
public interface IPlaylistDraftWriteRepositories
{
    /// <summary>Gets the local draft repository for this transaction.</summary>
    IPlaylistDraftRepository Drafts { get; }

    /// <summary>Gets the pending operation repository for this transaction.</summary>
    IPendingPlaylistSaveRepository Operations { get; }
}
