using System.Collections.Immutable;
using System.Text.Json;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Applies removal only to the explicitly selected shared record namespace.</summary>
/// <remarks>2026-11-30: Preserve local audio and private records for FR-PEERSYNC-001#ac-committed-records.</remarks>
internal sealed class DirectCatalogRemoval(LiteDbDesktopPlaylistStore store, DirectPeerCatalogTarget target, LibraryBatchScope scope) : IDirectPeerRemoval
{
    /// <inheritdoc />
    public Task<Outcome<RemovalPlan>> PreviewAsync(GetRemovalPlan query, CancellationToken token) => store.PreviewDirectRemovalAsync(target, scope, query, token);

    /// <inheritdoc />
    public Task<Outcome<RemovalPlan>> ReadAsync(Guid plan, CancellationToken token) => store.ReadDirectRemovalPlanAsync(target, plan, token);

    /// <inheritdoc />
    public Task<Outcome<LibraryBatchChange.Remove>> PrepareAsync(RemovalPlan plan, RemovalApproval approval, CancellationToken token) =>
        store.PrepareDirectRemovalAsync(target, scope, plan, approval, token);

    /// <inheritdoc />
    public Task<Outcome<LibraryJobReceipt>> PublishAsync(RemovalPlan plan, Guid operation, CancellationToken token) =>
        store.PublishDirectRemovalAsync(target, scope, plan, operation, token);
}

public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string DirectRemovalWrite = "RemoveDirectPeerTracks";

    /// <summary>Persists a preview only when its exact track selection is currently available.</summary>
    /// <remarks>2026-11-30: Pin reviewed catalog-only membership for FR-LIBRARY-002#ac-batch-review.</remarks>
    internal Task<Outcome<RemovalPlan>> PreviewDirectRemovalAsync(DirectPeerCatalogTarget target, LibraryBatchScope scope, GetRemovalPlan query,
        CancellationToken token) => InDirectCatalogAsync<RemovalPlan>(target, true, (repository, local, progress) =>
        {
            if (query.LibraryId != target.LocalCatalogId || query.Mode != RemovalMode.CatalogOnly || query.CatalogRevision <= 0 ||
                query.TrackIds.IsDefaultOrEmpty || query.TrackIds.Contains(Guid.Empty) || query.TrackIds.Distinct().Count() != query.TrackIds.Length)
                return new Outcome<RemovalPlan>.Invalid([new("invalid-library-maintenance-selection")]);
            var plan = new RemovalPlan(Guid.NewGuid(), target.LocalCatalogId, query.CatalogRevision, RemovalMode.CatalogOnly, query.TrackIds, []);
            var available = PlanDirectRemoval(repository, local, progress, plan, ReadLocalMaintenanceCatalog(scope), token);
            if (available is not Outcome<ImmutableArray<CatalogFeedChange>>.Success)
                return DirectCatalogFailure<ImmutableArray<CatalogFeedChange>, RemovalPlan>(available);
            repository.AddDirectRemovalPlan(local.InstanceId, target.AgreementId, plan);
            return new Outcome<RemovalPlan>.Success(plan);
        }, token, CatalogEntityKind.Track);

    /// <summary>Reads only a plan created by and for the same desktop and agreement.</summary>
    /// <remarks>2026-11-30: Retain typed plan identity across restarts for TR-PEERSYNC-ARCH-001#ac-scoped-effects.</remarks>
    internal Task<Outcome<RemovalPlan>> ReadDirectRemovalPlanAsync(DirectPeerCatalogTarget target, Guid plan, CancellationToken token) =>
        InDirectCatalogAsync<RemovalPlan>(target, false, (repository, local, _) =>
            repository.FindDirectRemovalPlan(local.InstanceId, target, plan) is { } reviewed ? new Outcome<RemovalPlan>.Success(reviewed) :
                new Outcome<RemovalPlan>.Invalid([new("library-maintenance-preview-required")]), token, CatalogEntityKind.Track);

    /// <summary>Admits the exact preview to the private batch after checking the current working selection.</summary>
    /// <remarks>2026-11-30: Keep staged removals and their audio private for FR-LIBRARY-002#ac-batch-local.</remarks>
    internal Task<Outcome<LibraryBatchChange.Remove>> PrepareDirectRemovalAsync(DirectPeerCatalogTarget target, LibraryBatchScope scope, RemovalPlan plan,
        RemovalApproval approval, CancellationToken token) => InDirectCatalogAsync<LibraryBatchChange.Remove>(target, true, (repository, local, progress) =>
        {
            var checkedPlan = PlanDirectRemoval(repository, local, progress, plan, ReadLocalMaintenanceCatalog(scope), token);
            return checkedPlan is Outcome<ImmutableArray<CatalogFeedChange>>.Success ? new Outcome<LibraryBatchChange.Remove>.Success(
                new(plan with { LibraryId = scope.LibraryId }, approval)) : DirectCatalogFailure<ImmutableArray<CatalogFeedChange>, LibraryBatchChange.Remove>(checkedPlan);
        }, token, CatalogEntityKind.Track);

    /// <summary>Publishes reviewed tombstones and a replayable local job atomically.</summary>
    /// <remarks>2026-11-30: A committed record removal leaves audio and unrelated records available for FR-PEERSYNC-001#ac-committed-records.</remarks>
    internal Task<Outcome<LibraryJobReceipt>> PublishDirectRemovalAsync(DirectPeerCatalogTarget target, LibraryBatchScope scope, RemovalPlan plan,
        Guid operation, CancellationToken token) => InDirectCatalogAsync<LibraryJobReceipt>(target, true, (repository, local, progress) =>
    {
        var operations = PendingRecords();
        var intent = JsonSerializer.Serialize(new { target, plan });
        if (operations.FindById(OperationId(new(scope.OriginInstanceId, operation))) is { } prior)
        {
            var replay = ReadRatingReceipt<LibraryJobStatus>(prior, scope, DirectRemovalWrite, intent);
            return replay is Outcome<LibraryJobStatus>.Success previous ? DirectJobReceipt(previous.Value) : DirectCatalogFailure<LibraryJobStatus, LibraryJobReceipt>(replay);
        }

        var planned = PlanDirectRemoval(repository, local, progress, plan, LocalMaintenanceCatalog.Unscoped, token);
        if (planned is not Outcome<ImmutableArray<CatalogFeedChange>>.Success { Value: var tombstones })
            return DirectCatalogFailure<ImmutableArray<CatalogFeedChange>, LibraryJobReceipt>(planned);
        foreach (var change in tombstones)
        {
            var written = DirectPeerRecordJournal.AppendInTransaction(repository, target.AgreementId, local, operation, change);
            if (written is not Outcome<DirectPeerRecordOperation>.Success)
                return DirectCatalogFailure<DirectPeerRecordOperation, LibraryJobReceipt>(written);
        }
        var result = new LibraryJobStatus(operation, target.LocalCatalogId, 1, LibraryJobPhase.Published,
            CatalogRevision: DirectCatalogRevision(repository, local, progress));
        SaveRatingReceipt(operations, scope, operation, DirectRemovalWrite, intent, result);
        return DirectJobReceipt(result);
    }, token, CatalogEntityKind.Track);

    private static Outcome<ImmutableArray<CatalogFeedChange>> PlanDirectRemoval(IDirectPeerRecordRepository repository, DirectPeerPublicIdentity local,
        DirectPeerBaselineProgress progress, RemovalPlan plan, LocalMaintenanceCatalog staged, CancellationToken token)
    {
        var revision = DirectCatalogRevision(repository, local, progress);
        if (plan.CatalogRevision != revision)
            return new Outcome<ImmutableArray<CatalogFeedChange>>.Conflict("stale-library-maintenance", revision);
        var manifest = progress.Manifest!;
        var changes = ImmutableArray.CreateBuilder<CatalogFeedChange>(plan.TrackIds.Length);
        foreach (var id in plan.TrackIds)
        {
            token.ThrowIfCancellationRequested();
            var edit = ReadDirectTrack(repository, manifest, id);
            if (edit.HasConflict)
                return new Outcome<ImmutableArray<CatalogFeedChange>>.Conflict("direct-peer-record-review-required", edit.Revision);
            if (edit.Change?.Entity is not ReplicaTrack || !staged.Includes(id))
                return new Outcome<ImmutableArray<CatalogFeedChange>>.Invalid([new("library-track-unavailable")]);
            changes.Add(new(CatalogEntityKind.Track, CatalogEntityOperation.Delete, id, null));
        }
        return new Outcome<ImmutableArray<CatalogFeedChange>>.Success(changes.MoveToImmutable());
    }

    private sealed partial class DirectPeerAgreements
    {
        /// <summary>Retains the exact reviewed preview with the agreement and the local issuer.</summary>
        /// <remarks>2026-11-30: Reject substituted plan bodies for TR-PEERSYNC-ARCH-001#ac-scoped-effects.</remarks>
        internal void AddDirectRemovalPlan(Guid local, Guid agreement, RemovalPlan plan)
        {
            Check();
            admissions.Insert(new BsonDocument
            {
                ["_id"] = AdmissionKey(local, plan.PlanId), ["RequestKind"] = nameof(GetRemovalPlan), ["ProposalId"] = agreement,
                ["Result"] = JsonSerializer.Serialize(plan)
            });
        }

        /// <summary>Returns a local plan only for its original agreement and bound catalog.</summary>
        /// <remarks>2026-11-30: Preserve the planning fence for FR-PEERSYNC-001#ac-committed-records.</remarks>
        internal RemovalPlan? FindDirectRemovalPlan(Guid local, DirectPeerCatalogTarget target, Guid id)
        {
            Check();
            var row = admissions.FindById(AdmissionKey(local, id));
            if (row is null || !string.Equals(row["RequestKind"].AsString, nameof(GetRemovalPlan), StringComparison.Ordinal) ||
                row["ProposalId"].AsGuid != target.AgreementId)
                return null;
            try
            {
                if (!row["Result"].IsString || JsonSerializer.Deserialize<RemovalPlan>(row["Result"].AsString) is not { } plan ||
                    plan.PlanId != id || plan.LibraryId != target.LocalCatalogId || plan.CatalogRevision <= 0 ||
                    !DirectPeerRemovalHandlers.IsCatalogOnly(plan) || plan.TrackIds.Contains(Guid.Empty) || plan.TrackIds.Distinct().Count() != plan.TrackIds.Length)
                    throw new InvalidDataException("Stored shared catalog removal plan is invalid.");
                return plan;
            }
            catch (JsonException malformed)
            {
                throw new InvalidDataException("Stored shared catalog removal plan cannot be decoded.", malformed);
            }
        }
    }
}
