using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.Replication;

/// <summary>Contains redacted registration data and a credential-store handle.</summary>
/// <remarks>2026-11-24: Materialize documented contracts for FR-RECORDS-001#ac-register, ac-replicate, ac-notify, and ac-offline.</remarks>
public sealed record RegistrationDraft(string Name, Uri Host, Guid CredentialSelectionToken);

/// <summary>Describes one registered instance visible to an authorized user.</summary>
/// <remarks>2026-11-25: Project the host assigned role for FR-RECORDS-001#ac-register.</remarks>
/// <remarks>2026-11-25: Project the optional host Last seen observation for FR-RECORDS-001#ac-register.</remarks>
public sealed record RegisteredInstance(Guid InstanceId, string Name, bool Revoked)
{
    public DesktopRegistrationRole Role { get; init; }

    /// <summary>Gets the most recent retained authenticated activity reported by the host.</summary>
    public DateTimeOffset? LastSeenUtc { get; init; }
}

/// <summary>Returns the registry for one library at a consistent revision.</summary>
/// <remarks>2026-11-25: Project the current caller's Operator permission for FR-RECORDS-001#ac-register.</remarks>
public sealed record RegisteredInstancesSnapshot(Guid LibraryId, long Revision, ImmutableArray<RegisteredInstance> Instances)
{
    public bool CanManage { get; init; }
}

/// <summary>Identifies the accepted registration.</summary>
public sealed record RegistrationReceipt(Guid LibraryId, RegisteredInstance Instance, long Revision);

/// <summary>Distinguishes incremental delivery from replacing an expired snapshot.</summary>
public enum ReplicaRecoveryMode { Incremental, Snapshot }

/// <summary>Identifies the available replica conflict resolutions.</summary>
public enum ReplicaResolution { KeepHost, ReapplyLocal }

/// <summary>Describes an unresolved local draft and the current host revision.</summary>
public sealed record ReplicaConflict(Guid ConflictId, Guid RecordId, long HostRevision, string HostSummary, string LocalSummary)
{
    /// <summary>Gets the exact reviewed playlist and the ordered offline proposal when both versions are available.</summary>
    /// <remarks>2026-11-27: Expose the playlist comparison for FR-RECORDS-001#ac-offline and TEST-RECORDS-002.</remarks>
    public ReplicaPlaylistComparison? Playlist { get; init; }

    /// <summary>Gets the original playlist revision, including while the host order is unavailable.</summary>
    /// <remarks>2026-11-27: Fence SCR46 decisions until both playlist versions are available for FR-RECORDS-001#ac-offline.</remarks>
    public long? PlaylistBaseRevision { get; init; }
}

/// <summary>Identifies the named draft and preserves each distinct playlist occurrence in both versions.</summary>
/// <remarks>2026-11-27: Supply the STB09 and STB19 comparison for FR-RECORDS-001#ac-offline.</remarks>
public sealed record ReplicaPlaylistComparison(Guid DraftId, ImmutableArray<PlaylistEntry> HostEntries, ImmutableArray<PlaylistEntry> LocalEntries)
{
    /// <summary>Gets the catalog titles keyed by track identity, independently of playlist occurrence order.</summary>
    /// <remarks>2026-11-27: Display the real ordered track names in SCR46 for FR-RECORDS-001#ac-offline.</remarks>
    public ImmutableArray<ReplicaTrackCaption> Captions { get; init; } = [];

    // Replication polls construct fresh arrays from LiteDB. Compare the ordered contents to avoid republishing an identical conflict.
    public bool Equals(ReplicaPlaylistComparison? other) => other is not null && DraftId == other.DraftId &&
        HostEntries.AsSpan().SequenceEqual(other.HostEntries.AsSpan()) && LocalEntries.AsSpan().SequenceEqual(other.LocalEntries.AsSpan()) &&
        Captions.AsSpan().SequenceEqual(other.Captions.AsSpan());

    public override int GetHashCode() => DraftId.GetHashCode();
}

/// <summary>Provides one locally known title for all appearances of a track in a conflict.</summary>
/// <remarks>2026-11-27: Keep title lookup independent of occurrence identity for FR-RECORDS-001#ac-offline.</remarks>
public sealed record ReplicaTrackCaption(Guid TrackId, string Title);

/// <summary>Identifies a retained local edit kind and its optional display name.</summary>
/// <remarks>2026-11-27: List the actual local edits in SCR45 and SCR47 for FR-RECORDS-001#ac-offline.</remarks>
public sealed record ReplicaPendingEdit(string Kind, string? Name = null);

/// <summary>Reports the durable staging count of the exact open snapshot capture.</summary>
/// <remarks>2026-11-27: Use verified staged rows for SCR47 progress for FR-RECORDS-001#ac-replicate.</remarks>
public sealed record ReplicaSnapshotProgress(Guid SnapshotId, int Received, int Total, long UpperRevision);

/// <summary>Contains committed replica state and its available recovery options.</summary>
public sealed record ReplicationState(Guid LibraryId, Guid InstanceId, long Revision, long Cursor, int PendingCount, bool SnapshotRequired, ImmutableArray<ReplicaConflict> Conflicts, Guid? RecoveryOperationId = null)
{
    /// <summary>Gets the last observed authenticated host window for the current session.</summary>
    /// <remarks>2026-11-27: Keep observed host revisions separate from committed cursors for FR-RECORDS-001#ac-notify.</remarks>
    public long? LatestHostCursor { get; init; }

    /// <summary>Gets the cursor explicitly acknowledged by the host in the current session.</summary>
    /// <remarks>2026-11-27: Show confirmed delivery separately from local commit for FR-RECORDS-001#ac-notify.</remarks>
    public long? AcknowledgedCursor { get; init; }

    /// <summary>Gets descriptions of the operations included in the pending count.</summary>
    /// <remarks>2026-11-27: Display the actual retained playlist and listener edits for FR-RECORDS-001#ac-offline.</remarks>
    public ImmutableArray<ReplicaPendingEdit> PendingEdits { get; init; } = [];

    /// <summary>Gets the progress of a staged snapshot if its cursor is still active.</summary>
    /// <remarks>2026-11-27: Keep SCR47 from displaying uncommitted rows as live for FR-RECORDS-001#ac-replicate.</remarks>
    public ReplicaSnapshotProgress? SnapshotDownload { get; init; }
}

/// <summary>Describes the recorded outcome of resolving a local conflict.</summary>
public sealed record ReplicaConflictReceipt(Guid ConflictId, ReplicaResolution Resolution, long? CommittedHostRevision)
{
    /// <summary>Gets the durable save operation queued by a playlist reapply decision.</summary>
    /// <remarks>2026-11-27: Follow the exact STB09 reapply result for FR-RECORDS-001#ac-offline.</remarks>
    public Guid? ReplayOperationId { get; init; }
}

/// <summary>Reads the exact local replay checkpoint and its host receipt.</summary>
/// <remarks>2026-11-27: Observe reapplication independently of local approval for FR-RECORDS-001#ac-offline.</remarks>
public sealed record GetReplicaPlaylistReplay(Guid ConflictId, Guid OperationId) : IQuery<ReplicaPlaylistReplay>;

/// <summary>Contains the durable status and optional host acknowledgment of a reapply operation.</summary>
/// <remarks>2026-11-27: Bind STB09 publication feedback to the exact save for FR-RECORDS-001#ac-offline.</remarks>
public sealed record ReplicaPlaylistReplay(Guid ConflictId, Guid OperationId, PendingPlaylistSaveStatus Status, PlaylistSavedReceipt? Receipt, string? FailureCode);

/// <summary>Reads registered desktop identities.</summary>
public sealed record GetRegisteredInstances(Guid LibraryId) : IQuery<RegisteredInstancesSnapshot>;

/// <summary>Accepts a new registered instance.</summary>
public sealed record RegisterInstance(Guid LibraryId, RegistrationDraft Draft, long ExpectedRevision) : ICommand<RegistrationReceipt>;

/// <summary>Revokes one versioned registration.</summary>
public sealed record RevokeInstance(Guid LibraryId, Guid InstanceId, long ExpectedRevision) : ICommand<RegisteredInstancesSnapshot>;

/// <summary>Reads current replica status.</summary>
public sealed record GetReplicationStatus(Guid LibraryId, Guid InstanceId) : IQuery<ReplicationState>;

/// <summary>Resumes delivery or starts a replacement snapshot.</summary>
public sealed record ResumeReplication(Guid LibraryId, Guid InstanceId, ReplicaRecoveryMode RecoveryMode, long ExpectedCursor) : ICommand<ReplicationState>;

/// <summary>Refreshes one registered replica from its durable cursor without initiating a snapshot.</summary>
/// <remarks>2026-11-25: Drive independent automatic delivery for FR-RECORDS-001#ac-replicate and ac-notify.</remarks>
public sealed record RefreshReplication(Guid LibraryId, Guid InstanceId) : ICommand<ReplicationState>;

/// <summary>Resolves one recorded conflict against the displayed version.</summary>
public sealed record ResolveReplicaConflict(Guid ConflictId, ReplicaResolution Resolution, long ExpectedHostRevision) : ICommand<ReplicaConflictReceipt>;
