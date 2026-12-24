using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.Replication;

/// <summary>Opens a disposable projection of an already retained registered host snapshot.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-recovery-snapshot keeps recovery separate from enrollment and native writes.</remarks>
public sealed record OpenNativeRecoverySnapshot(NativeReplicaEnrollmentSnapshot Reviewed, Guid SourceSnapshotId) : ICommand<NativeRecoverySnapshot>;

/// <summary>Reads an exact locally retained recovery projection.</summary>
public sealed record GetNativeRecoverySnapshot(Guid SnapshotId) : IQuery<NativeRecoverySnapshot?>;

/// <summary>Disposes the exact local projection without changing the enrolled native library.</summary>
public sealed record CloseNativeRecoverySnapshot(Guid SnapshotId) : ICommand<bool>;

/// <summary>Identifies the independent capture, source consent, and verified local projection.</summary>
public sealed record NativeRecoverySnapshotReceipt(Guid SnapshotId, NativeReplicaOperationKey SourceScope, Guid SourceNativeCatalogId,
    Guid RecipientInstanceId, long AgreementRevision, string ScopeDigest, long StartingCheckpoint, string ManifestDigest,
    string ProjectionDigest);

/// <summary>Contains only cached display metadata from the selected library.</summary>
public sealed record NativeRecoverySnapshotTrack(Guid TrackId, string Title, string Artist, string Album);

/// <summary>Represents a read-only setup or recovery projection.</summary>
public sealed record NativeRecoverySnapshot(int Version, NativeRecoverySnapshotReceipt Receipt, ImmutableArray<NativeRecoverySnapshotTrack> Tracks)
{
    /// <summary>Identifies the projection as read-only for desktop presentation.</summary>
    public bool IsReadOnly => true;
}

/// <summary>Owns authenticated capture, offline lookup, and disposal outside the writable catalog and LiteDB.</summary>
public interface INativeRecoverySnapshotWorkspace
{
    Task<Outcome<NativeRecoverySnapshot>> OpenAsync(OpenNativeRecoverySnapshot command, Guid snapshotId, CancellationToken token);
    Task<Outcome<NativeRecoverySnapshot?>> ReadAsync(Guid snapshotId, CancellationToken token);
    Task<Outcome<bool>> CloseAsync(Guid snapshotId, CancellationToken token);
}

/// <summary>Exposes only the read-only projection lifecycle on the configured registered library.</summary>
public sealed class NativeRecoverySnapshotHandlers(Guid library, Guid origin, INativeRecoverySnapshotWorkspace? workspace) :
    ICommandHandler<OpenNativeRecoverySnapshot, NativeRecoverySnapshot>, IQueryHandler<GetNativeRecoverySnapshot, NativeRecoverySnapshot?>,
    ICommandHandler<CloseNativeRecoverySnapshot, bool>
{
    /// <summary>Registers the recovery lifecycle and scoped offline lookup.</summary>
    public RequestDispatcher.Builder Register(RequestDispatcher.Builder routes) => routes
        .RegisterCommand<OpenNativeRecoverySnapshot, NativeRecoverySnapshot>(this)
        .RegisterQuery<GetNativeRecoverySnapshot, NativeRecoverySnapshot?>(this)
        .RegisterCommand<CloseNativeRecoverySnapshot, bool>(this);

    /// <inheritdoc />
    public Task<Outcome<NativeRecoverySnapshot>> HandleAsync(OpenNativeRecoverySnapshot command, CommandContext context, CancellationToken token) =>
        IsLocalRequest(context.Request, context.OperationId) && command.SourceSnapshotId != Guid.Empty &&
        RegisteredNativeReplicaBaselineHandlers.IsAuthorized(command.Reviewed, library, origin)
            ? workspace?.OpenAsync(command, context.OperationId, token) ?? Unavailable<NativeRecoverySnapshot>()
            : Invalid<NativeRecoverySnapshot>();

    /// <inheritdoc />
    public Task<Outcome<NativeRecoverySnapshot?>> HandleAsync(GetNativeRecoverySnapshot query, RequestContext context, CancellationToken token) =>
        IsLocalRequest(context, query.SnapshotId)
            ? workspace?.ReadAsync(query.SnapshotId, token) ?? Unavailable<NativeRecoverySnapshot?>()
            : Invalid<NativeRecoverySnapshot?>();

    /// <inheritdoc />
    public Task<Outcome<bool>> HandleAsync(CloseNativeRecoverySnapshot command, CommandContext context, CancellationToken token) =>
        IsLocalRequest(context.Request, command.SnapshotId) && context.OperationId != Guid.Empty
            ? workspace?.CloseAsync(command.SnapshotId, token) ?? Unavailable<bool>()
            : Invalid<bool>();

    private bool IsLocalRequest(RequestContext context, Guid snapshotId) =>
        context.OriginInstanceId == origin && context.DirectCatalog is null && snapshotId != Guid.Empty;

    private static Task<Outcome<T>> Invalid<T>() => Task.FromResult<Outcome<T>>(new Outcome<T>.Invalid([new("invalid-native-recovery-scope")]));

    private static Task<Outcome<T>> Unavailable<T>() => Task.FromResult<Outcome<T>>(
        new Outcome<T>.DependencyFailure("native-recovery-storage-unavailable", true));
}
