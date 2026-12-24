using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BeetsMan.Desktop.Presentation;

/// <summary>Describes the provisioned registry endpoint and an opaque OS credential selection handle.</summary>
/// <remarks>2026-11-27: Supply SCR43 without giving the view a credential value for FR-RECORDS-001#ac-register.</remarks>
internal sealed record RegistryConnection(Uri Endpoint, Guid? CredentialSelection);

/// <summary>Owns registration, replication status, and resolution of offline edits.</summary>
/// <remarks>2026-11-24: Bind FR-RECORDS-001#ac-register, ac-replicate, ac-notify and ac-offline to typed requests.</remarks>
/// <remarks>2026-11-25: Use the reviewed revocation revision and expose the host's role and permissions for FR-RECORDS-001#ac-register.</remarks>
/// <remarks>2026-11-25: Retain the newest Last seen observation across roster replays for FR-RECORDS-001#ac-register.</remarks>
public sealed partial class ReplicaViewModel(PresentationServices services, Guid ownerId, Guid libraryId, Guid instanceId,
    ShellViewModel shell, Func<(Guid AgreementId, Guid SnapshotId, Guid LocalCatalogId)?>? registeredRatingScope = null,
    Func<Guid, string?>? registeredRatingTrackTitle = null,
    Func<(Guid AgreementId, Guid SnapshotId, Guid LocalCatalogId)?>? registeredNativeSelection = null,
    Func<(Guid AgreementId, Guid SnapshotId, Guid LocalCatalogId), CancellationToken, Task<bool>>? selectRegisteredLibrary = null)
    : PresentationViewModel(services, ownerId)
{
    [ObservableProperty] private RegisteredInstancesSnapshot? instances;
    [ObservableProperty] private RegistrationReceipt? registration;
    [ObservableProperty] private ReplicationState? state;
    [ObservableProperty] private ReplicaConflictReceipt? resolution;
    private readonly HashSet<Guid> resolvedConflicts = [];
    private Guid RegisteredLibraryId => libraryId;
    private readonly Func<(Guid AgreementId, Guid SnapshotId, Guid LocalCatalogId)?>? registeredRatingSelection = registeredRatingScope;
    private readonly Func<Guid, string?>? readRegisteredRatingTrackTitle = registeredRatingTrackTitle;
    private readonly ShellViewModel registeredReplicaShell = shell;
    private readonly Func<(Guid AgreementId, Guid SnapshotId, Guid LocalCatalogId)?>? readRegisteredNativeSelection =
        registeredNativeSelection ?? registeredRatingScope;
    private readonly Func<(Guid AgreementId, Guid SnapshotId, Guid LocalCatalogId), CancellationToken, Task<bool>>? selectExactRegisteredLibrary =
        selectRegisteredLibrary;

    /// <summary>Gets the identity of the explicit snapshot request, including any exact retry.</summary>
    /// <remarks>2026-11-27: Fence the SCR47 staging count to the reviewed operation for FR-RECORDS-001#ac-replicate.</remarks>
    internal Guid? SnapshotOperationId { get; private set; }

    /// <summary>Gets the desktop identity used to distinguish self-enrollment and peer management.</summary>
    /// <remarks>2026-11-27: Identify the current desktop in SCR42 for FR-RECORDS-001#ac-register.</remarks>
    internal Guid InstanceId => instanceId;

    /// <summary>Evaluates whether the current registry permits review of a peer revocation.</summary>
    /// <remarks>2026-11-27: Share the SCR42 action condition with the overlay command for FR-RECORDS-001#ac-register.</remarks>
    internal bool CanReviewRevocation(Guid selected) => Instances is { CanManage: true } registry && selected != instanceId &&
        registry.Instances.Any(item => item.InstanceId == selected && !item.Revoked);

    /// <summary>Clears feedback before a new registration or revocation review.</summary>
    /// <remarks>2026-11-27: Keep SCR43 and SCR44 feedback scoped to the current review for FR-RECORDS-001#ac-register.</remarks>
    internal void ClearReviewFeedback() => ClearFailure();

    [RelayCommand]
    private Task LoadInstancesAsync(CancellationToken token) => ReadAsync(new GetRegisteredInstances(libraryId), "instances",
        ApplyInstances, token, Accepts);

    [RelayCommand]
    private Task OpenRegistrationAsync(CancellationToken token) =>
        registeredReplicaShell.OpenOverlayAsync(Scope.OwnerId, new OverlayIntent.RegisterInstance(libraryId), token);

    [RelayCommand]
    private Task OpenRevocationAsync(Guid selectedInstance, CancellationToken token) => Instances is { } registry && CanReviewRevocation(selectedInstance)
            ? registeredReplicaShell.OpenOverlayAsync(Scope.OwnerId, new OverlayIntent.RevokeInstance(selectedInstance, registry.Revision), token)
            : Task.CompletedTask;

    [RelayCommand]
    private Task RegisterAsync(RegistrationDraft draft, CancellationToken token)
    {
        var accepted = false;
        return WriteAsync(new RegisterInstance(libraryId, draft, Instances?.Revision ?? 0), incoming =>
        {
            accepted = true;
            Registration = incoming;
            var items = Instances?.Instances ?? [];
            var existing = items.FirstOrDefault(item => item.InstanceId == incoming.Instance.InstanceId);
            ApplyInstances(new(libraryId, incoming.Revision,
                existing is null ? items.Add(incoming.Instance) : items.Replace(existing, incoming.Instance))
                { CanManage = incoming.Instance.Role == DesktopRegistrationRole.Operator });
        }, token, incoming => incoming.LibraryId == libraryId && incoming.Instance.InstanceId == instanceId &&
            incoming.Revision >= (Instances?.Revision ?? 0), blocksInteraction: true,
            afterResult: () => accepted ? LoadInstancesAsync(token) : Task.CompletedTask);
    }

    [RelayCommand]
    private Task RevokeAsync(Guid selectedInstance, CancellationToken token)
    {
        if (Instances is not { CanManage: true } || registeredReplicaShell.State is not { Overlays.IsDefaultOrEmpty: false } window ||
            window.Overlays[^1] is not { Intent: OverlayIntent.RevokeInstance approval } overlay ||
            overlay.OwnerId != Scope.OwnerId || approval.InstanceId != selectedInstance)
            return Task.CompletedTask;
        return WriteAsync(new RevokeInstance(libraryId, selectedInstance, approval.RegistryRevision),
            ApplyInstances, token, Accepts, blocksInteraction: true);
    }

    [RelayCommand]
    private Task RefreshStatusAsync(CancellationToken token) => RefreshStatusAndRegisteredRatingAsync(token);

    [RelayCommand]
    private Task RetrySyncAsync(CancellationToken token) => RetrySyncAndRegisteredRatingAsync(token);

    [RelayCommand]
    private Task RefreshSnapshotAsync(CancellationToken token) => RecoverAsync(ReplicaRecoveryMode.Snapshot, token);

    [RelayCommand]
    private Task KeepHostAsync(ReplicaConflict conflict, CancellationToken token) => ResolveAsync(conflict, ReplicaResolution.KeepHost, token);

    [RelayCommand]
    private Task ReapplyLocalAsync(ReplicaConflict conflict, CancellationToken token) => ResolveAsync(conflict, ReplicaResolution.ReapplyLocal, token);

    /// <summary>Applies the active replica's current checkpoint and pending state.</summary>
    public Task ReceiveAsync(ReplicationState incoming) => PostAsync(Scope, () =>
    {
        if (Accepts(incoming))
            ApplyState(incoming);
    });

    /// <summary>Reads durable staged rows without applying an in-flight catalog snapshot to the live view.</summary>
    /// <remarks>2026-11-27: Report the exact SCR47 progress for FR-RECORDS-001#ac-replicate.</remarks>
    internal Task ObserveSnapshotAsync(Guid operation, Action<ReplicaSnapshotProgress> observe, CancellationToken token) =>
        ReadAsync(new GetReplicationStatus(libraryId, instanceId), "snapshot-progress", result => observe(result.SnapshotDownload!), token,
            result => Accepts(result) && SnapshotOperationId == operation && result.SnapshotDownload is { Total: > 0, Received: >= 0 } progress &&
                progress.SnapshotId == operation && progress.Received <= progress.Total, preserveFailure: true);

    /// <summary>Observes the exact replay without replacing feedback from a different review.</summary>
    /// <remarks>2026-11-27: Track STB09 host publication separately from accepting the local decision for FR-RECORDS-001#ac-offline.</remarks>
    internal Task ObservePlaylistReplayAsync(Guid conflict, Guid operation, Action<ReplicaPlaylistReplay> observe, CancellationToken token) =>
        ReadAsync(new GetReplicaPlaylistReplay(conflict, operation), "playlist-replay", observe, token,
            state => state.ConflictId == conflict && state.OperationId == operation, preserveFailure: true);

    /// <summary>Routes snapshot recovery with an operation identity shared by progress and final acknowledgment.</summary>
    /// <remarks>2026-11-27: Keep the old cursor visible and use the system wait pointer during SCR47 for FR-RECORDS-001#ac-replicate.</remarks>
    private Task RecoverAsync(ReplicaRecoveryMode mode, CancellationToken token)
    {
        if (State is not { } current)
            return Task.CompletedTask;
        var operation = Guid.NewGuid();
        var snapshot = mode == ReplicaRecoveryMode.Snapshot;
        if (snapshot)
            SnapshotOperationId = operation;
        return WriteAsync(new ResumeReplication(libraryId, instanceId, mode, current.Cursor), ApplyState, token,
            incoming => Accepts(incoming) && (!snapshot || incoming.RecoveryOperationId == operation && !incoming.SnapshotRequired),
            blocksInteraction: snapshot, operationId: operation);
    }

    /// <summary>Settles the exact conflict and reloads the outbox count after the durable decision.</summary>
    /// <remarks>2026-11-27: Reject stale reviews and prevent older in-flight status replies from reopening settled conflicts for FR-RECORDS-001#ac-offline.</remarks>
    private Task ResolveAsync(ReplicaConflict conflict, ReplicaResolution choice, CancellationToken token) =>
        State is { } current && current.Conflicts.Contains(conflict) && (conflict.PlaylistBaseRevision is null || conflict.Playlist is not null)
            ? WriteAsync(new ResolveReplicaConflict(conflict.ConflictId, choice, conflict.HostRevision), incoming =>
            {
                resolvedConflicts.Add(incoming.ConflictId);
                if (State is { } latest && latest.Conflicts.Contains(conflict))
                    ApplyState(latest);
                Resolution = incoming;
            }, token, incoming => incoming.ConflictId == conflict.ConflictId && incoming.Resolution == choice,
                blocksInteraction: true, afterResult: () => resolvedConflicts.Contains(conflict.ConflictId) ? RefreshStatusAsync(token) : Task.CompletedTask)
            : Task.CompletedTask;

    /// <summary>Applies the active replica state while retaining locally acknowledged conflict decisions.</summary>
    /// <remarks>2026-11-27: Avoid resurrecting a settled SCR46 decision during automatic refresh for FR-RECORDS-001#ac-offline.</remarks>
    private void ApplyState(ReplicationState incoming)
    {
        if (resolvedConflicts.Count > 0 && incoming.Conflicts.Any(conflict => resolvedConflicts.Contains(conflict.ConflictId)))
            incoming = incoming with { Conflicts = [.. incoming.Conflicts.Where(conflict => !resolvedConflicts.Contains(conflict.ConflictId))] };
        State = incoming;
    }

    private bool Accepts(RegisteredInstancesSnapshot incoming) => incoming.LibraryId == libraryId && incoming.Revision >= (Instances?.Revision ?? 0);

    private void ApplyInstances(RegisteredInstancesSnapshot incoming)
    {
        if (Instances is { } current)
        {
            var known = current.Instances.ToDictionary(item => item.InstanceId, item => item.LastSeenUtc);
            incoming = incoming with
            {
                Instances = [.. incoming.Instances.Select(item =>
                    known.TryGetValue(item.InstanceId, out var observed) && observed is { } time &&
                    (item.LastSeenUtc is null || item.LastSeenUtc < time) ? item with { LastSeenUtc = time } : item)]
            };
        }
        Instances = incoming;
    }

    private bool Accepts(ReplicationState incoming) => incoming.LibraryId == libraryId && incoming.InstanceId == instanceId &&
        incoming.Revision >= (State?.Revision ?? 0);
}
