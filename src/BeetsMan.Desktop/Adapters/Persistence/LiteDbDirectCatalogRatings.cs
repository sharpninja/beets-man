using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Binds ordinary rating and batch commands to the explicitly selected direct catalog.</summary>
/// <remarks>2026-11-30: Support reverse rating publication without touching private tracks for FR-PEERSYNC-001#ac-committed-records.</remarks>
internal sealed class DirectCatalogRatings(LiteDbDesktopPlaylistStore store, DirectPeerCatalogTarget target) :
    ITrackRatingReader, ITrackRatingWriter, IApprovedLibraryBatchPublisher, IApprovedLibraryBatchWithdrawal
{
    /// <inheritdoc />
    public Task<Outcome<TrackRatingState>> ReadRatingAsync(LibraryBatchScope scope, Guid trackId, CancellationToken token) =>
        store.ReadDirectRatingAsync(target, scope, trackId, token);

    /// <inheritdoc />
    public Task<Outcome<TrackRatingState>> WriteRatingAsync(LibraryBatchScope scope, SetTrackRating edit, Guid operation, CancellationToken token) =>
        store.WriteDirectRatingAsync(target, scope, edit, operation, token);

    /// <inheritdoc />
    public Task<Outcome<LibraryBatchCommitReceipt>> PublishAsync(LibraryBatchScope scope, LibraryBatchReview approved, Guid operationId, CancellationToken token) =>
        store.PublishDirectLibraryBatchAsync(target, scope, approved, operationId, token);

    /// <inheritdoc />
    public Task<Outcome<LibraryBatchWithdrawalReceipt>> WithdrawAsync(LibraryBatchScope scope, LibraryBatchApproval approval, Guid operationId, CancellationToken token) =>
        store.WithdrawRatingBatchAsync(scope, approval, operationId, token);
}

public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string SharedRatingWrite = "SetDirectPeerTrackRating";
    // Existing operation rows keep this discriminator when a rating-only approval is replayed.
    private const string SharedBatchWrite = "PublishDirectPeerRatingBatch";

    /// <summary>Checks that the remembered local identity is bound to the requested direct catalog.</summary>
    /// <remarks>2026-11-30: Fence the selected dispatcher for TR-PEERSYNC-ARCH-001#ac-scoped-effects.</remarks>
    internal Task<Outcome<bool>> CheckDirectCatalogAsync(DirectPeerCatalogTarget target, bool writable, CancellationToken token) =>
        InDirectCatalogAsync(target, writable, (_, _, _) => new Outcome<bool>.Success(true), token);

    /// <summary>Reads the shared rating and overlays this desktop's private stages.</summary>
    /// <remarks>2026-11-30: Provide the same rating query contract for FR-LIBRARY-003#ac-track-rating in the direct catalog.</remarks>
    internal Task<Outcome<TrackRatingState>> ReadDirectRatingAsync(DirectPeerCatalogTarget target, LibraryBatchScope scope, Guid track, CancellationToken token) =>
        InDirectCatalogAsync<TrackRatingState>(target, false, (repository, _, progress) =>
        {
            var current = ReadDirectTrack(repository, progress.Manifest!, track);
            if (current.Change?.Entity is not ReplicaTrack direct)
                return MissingRating<TrackRatingState>();
            return WithBatchRepository<Outcome<TrackRatingState>>(batch =>
            {
                var entries = batch.Read(scope).BatchId is { } batchId ? batch.ReadEntries(scope, batchId) : [];
                var stage = entries.LastOrDefault(entry => entry.Change is LibraryBatchChange.TrackRating rating && rating.TrackId == track);
                return stage?.Change is LibraryBatchChange.TrackRating pending
                    ? new Outcome<TrackRatingState>.Success(new(track, pending.Rating, current.Revision, batch.FindStage(scope, stage.OperationId)?.Receipt))
                    : new Outcome<TrackRatingState>.Success(new(track, direct.Rating, current.Revision));
            });
        }, token);

    /// <summary>Writes a successor to the shared track edition and retains the exact normal rating receipt.</summary>
    /// <remarks>2026-11-30: Append the receiver's local origin and committed edition atomically for FR-PEERSYNC-001#ac-committed-records.</remarks>
    internal Task<Outcome<TrackRatingState>> WriteDirectRatingAsync(DirectPeerCatalogTarget target, LibraryBatchScope scope, SetTrackRating edit,
        Guid operation, CancellationToken token) => InDirectCatalogAsync<TrackRatingState>(target, true, (repository, local, progress) =>
    {
        var operations = PendingRecords();
        var intent = JsonSerializer.Serialize(new { target, edit });
        if (operations.FindById(OperationId(new(scope.OriginInstanceId, operation))) is { } prior)
            return ReadRatingReceipt<TrackRatingState>(prior, scope, SharedRatingWrite, intent);
        var current = ReadDirectTrack(repository, progress.Manifest!, edit.TrackId);
        if (current.Change?.Entity is not ReplicaTrack track)
            return MissingRating<TrackRatingState>();
        if (current.Revision != edit.ExpectedTrackRevision)
            return new Outcome<TrackRatingState>.Conflict("stale-track-rating", current.Revision);
        if (current.HasConflict)
            return new Outcome<TrackRatingState>.Conflict("direct-peer-record-review-required", current.Revision);
        var changed = current.Change with { Entity = track with { Rating = edit.Rating } };
        var written = DirectPeerRecordJournal.AppendInTransaction(repository, target.AgreementId, local, operation, changed);
        if (written is not Outcome<DirectPeerRecordOperation>.Success)
            return DirectCatalogFailure<DirectPeerRecordOperation, TrackRatingState>(written);
        var accepted = new TrackRatingState(edit.TrackId, edit.Rating, checked(current.Revision + 1));
        SaveRatingReceipt(operations, scope, operation, SharedRatingWrite, intent, accepted);
        return new Outcome<TrackRatingState>.Success(accepted);
    }, token);

    /// <summary>Publishes final reviewed ratings, tags, removal, favorites and playlists with their original batch receipt.</summary>
    /// <remarks>2026-11-30: Keep reverse authoring private until approval for FR-LIBRARY-002#ac-batch-commit and FR-PEERSYNC-001#ac-committed-records.</remarks>
    internal Task<Outcome<LibraryBatchCommitReceipt>> PublishDirectLibraryBatchAsync(DirectPeerCatalogTarget target, LibraryBatchScope scope,
        LibraryBatchReview review, Guid operation, CancellationToken token) => InDirectCatalogAsync<LibraryBatchCommitReceipt>(target, true, (repository, local, progress) =>
    {
        var operations = PendingRecords();
        var intent = JsonSerializer.Serialize(new { target, review });
        if (operations.FindById(OperationId(new(scope.OriginInstanceId, operation))) is { } prior)
            return ReadRatingReceipt<LibraryBatchCommitReceipt>(prior, scope, SharedBatchWrite, intent);
        if (!MatchesRatingApproval(scope, review.Version, review.ReviewId, operation))
            return new Outcome<LibraryBatchCommitReceipt>.Conflict("stale-library-batch-review", null);
        var manifest = progress.Manifest!;
        var final = new Dictionary<DirectPeerRecordKey, (long Revision, CatalogFeedChange? Record)>();
        var draftArtists = new Dictionary<Guid, CatalogFeedChange>();
        var playlists = new Dictionary<(bool Existing, Guid Id), (PlaylistVersion? Base, DirectPlaylistWrite Write)>();
        var playlistReceipts = new List<LibraryBatchPublishedPlaylist>();
        foreach (var entry in review.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry.Change is LibraryBatchChange.Remove removal)
            {
                var plan = repository.FindDirectRemovalPlan(local.InstanceId, target, removal.Plan.PlanId);
                if (plan is null || removal.Plan.LibraryId != scope.LibraryId || removal.Approval != new RemovalApproval(plan.PlanId, plan.Mode) ||
                    !DirectPeerRemovalHandlers.Matches(removal.Plan with { LibraryId = plan.LibraryId }, plan))
                    return new Outcome<LibraryBatchCommitReceipt>.Invalid([new("library-maintenance-preview-mismatch")]);
                var plannedRemoval = PlanDirectRemoval(repository, local, progress, plan, LocalMaintenanceCatalog.Unscoped, token);
                if (plannedRemoval is not Outcome<ImmutableArray<CatalogFeedChange>>.Success { Value: var tombstones })
                    return DirectCatalogFailure<ImmutableArray<CatalogFeedChange>, LibraryBatchCommitReceipt>(plannedRemoval);
                foreach (var tombstone in tombstones)
                {
                    var removed = new DirectPeerRecordKey(tombstone.Kind, tombstone.RecordId);
                    if (final.TryGetValue(removed, out var priorRemoval) && priorRemoval.Record?.Operation == CatalogEntityOperation.Delete)
                        return new Outcome<LibraryBatchCommitReceipt>.Invalid([new("library-track-unavailable")]);
                    final[removed] = (ReadDirectTrack(repository, manifest, tombstone.RecordId).Revision, tombstone);
                }
                continue;
            }
            if (entry.Change is LibraryBatchChange.Playlist playlist)
            {
                var plannedPlaylist = PlanDirectBatchPlaylist(repository, manifest, playlists, playlist);
                if (plannedPlaylist is not Outcome<DirectPlaylistWrite>.Success { Value: var write })
                    return DirectCatalogFailure<DirectPlaylistWrite, LibraryBatchCommitReceipt>(plannedPlaylist);
                playlistReceipts.Add(new(entry.OperationId, write.Version));
                continue;
            }
            var key = entry.Change switch
            {
                LibraryBatchChange.TrackRating rating => new DirectPeerRecordKey(CatalogEntityKind.Track, rating.TrackId),
                LibraryBatchChange.TrackTags tags => new DirectPeerRecordKey(CatalogEntityKind.Track, tags.TrackId),
                LibraryBatchChange.Favorite favorite => DirectFavoriteKey(manifest, favorite.TrackId),
                _ => null
            };
            if (key is null)
                return new Outcome<LibraryBatchCommitReceipt>.Invalid([new("direct-peer-batch-change-unavailable")]);
            if (!final.TryGetValue(key, out var effective))
            {
                var current = DirectPeerRecordJournal.ReadSelectedRecordInTransaction(repository, manifest, key);
                if (current.HasConflict)
                    return new Outcome<LibraryBatchCommitReceipt>.Conflict("direct-peer-record-review-required", current.Revision);
                effective = (key.Kind == CatalogEntityKind.Favorite ? DirectFavoriteRevision(current) : current.Revision, current.Change);
            }
            var planned = entry.Change is LibraryBatchChange.TrackTags edit
                ? PlanDirectTagStage(repository, manifest, edit, effective.Revision, effective.Record, draftArtists)
                : PlanDirectBatchChange(entry.Change, key, effective.Revision, effective.Record);
            if (planned is not Outcome<CatalogFeedChange>.Success { Value: var change })
                return DirectCatalogFailure<CatalogFeedChange, LibraryBatchCommitReceipt>(planned);
            final[key] = (effective.Revision, change);
        }
        var trackArtists = final.Values.Select(item => item.Record?.Entity).OfType<ReplicaTrack>()
            .Select(track => track.ArtistId).OfType<Guid>().ToHashSet();
        var changes = final.Values.Select(item => item.Record!).Concat(playlists.Values.Select(item => item.Write.Change))
            .Concat(draftArtists.Values.Where(artist => trackArtists.Contains(artist.RecordId)));
        foreach (var change in changes.OrderBy(change => change.Kind).ThenBy(change => change.RecordId))
        {
            var appended = DirectPeerRecordJournal.AppendInTransaction(repository, target.AgreementId, local, operation, change);
            if (appended is not Outcome<DirectPeerRecordOperation>.Success)
                return DirectCatalogFailure<DirectPeerRecordOperation, LibraryBatchCommitReceipt>(appended);
        }
        var revision = DirectCatalogRevision(repository, local, progress);
        var accepted = new LibraryBatchCommitReceipt(scope.LibraryId, review.Version, operation, revision,
            playlistReceipts.Count == 0 ? default : [.. playlistReceipts]);
        SaveRatingReceipt(operations, scope, operation, SharedBatchWrite, intent, accepted);
        return new Outcome<LibraryBatchCommitReceipt>.Success(accepted);
    }, token);

    /// <summary>Computes the local selected catalog revision after all current authored and received operations.</summary>
    /// <remarks>2026-11-30: Report the scope's ordered feed for FR-PEERSYNC-001#ac-committed-records.</remarks>
    private static long DirectCatalogRevision(IDirectPeerRecordRepository repository, DirectPeerPublicIdentity local, DirectPeerBaselineProgress progress) =>
        checked(1L + progress.Checkpoints.Where(cursor => cursor.OriginId != local.InstanceId).Sum(cursor => cursor.ReceivedThrough) +
            repository.AuthoredThrough(progress.Manifest!.AgreementId, local.InstanceId));

    /// <summary>Validates a stage against its original revision and the previous reviewed value.</summary>
    /// <remarks>2026-11-30: Replay stages in approval order for FR-LIBRARY-002#ac-batch-commit.</remarks>
    private static Outcome<CatalogFeedChange> PlanDirectBatchChange(LibraryBatchChange edit, DirectPeerRecordKey key, long revision,
        CatalogFeedChange? current) => edit switch
    {
        LibraryBatchChange.TrackRating when current?.Entity is not ReplicaTrack => MissingRating<CatalogFeedChange>(),
        LibraryBatchChange.TrackRating rating when current?.Entity is ReplicaTrack track && rating.ExpectedRevision == revision && rating.Before == track.Rating =>
            new Outcome<CatalogFeedChange>.Success(current with { Entity = track with { Rating = rating.Rating } }),
        LibraryBatchChange.TrackRating => new Outcome<CatalogFeedChange>.Conflict("stale-track-rating", revision),
        LibraryBatchChange.Favorite favorite when favorite.ExpectedRevision == revision && favorite.Before == (current?.Entity is ReplicaFavorite) =>
            new Outcome<CatalogFeedChange>.Success(FavoriteProjection(key.RecordId, favorite.TrackId, favorite.IsFavorite)),
        LibraryBatchChange.Favorite => new Outcome<CatalogFeedChange>.Conflict("stale-local-favorite", revision),
        _ => new Outcome<CatalogFeedChange>.Invalid([new("direct-peer-batch-change-unavailable")])
    };

    /// <summary>Opens a verified direct catalog for the operation on the same database transaction lane.</summary>
    /// <remarks>2026-11-30: Prevent a revoked or substituted binding from appending a shared edit for TR-PEERSYNC-ARCH-001#ac-scoped-effects.</remarks>
    private Task<Outcome<T>> InDirectCatalogAsync<T>(DirectPeerCatalogTarget target, bool writable,
        Func<DirectPeerAgreements, DirectPeerPublicIdentity, DirectPeerBaselineProgress, Outcome<T>> action, CancellationToken token,
        CatalogEntityKind? kind = null) =>
        OnLaneAsync(() => TransactPeerAgreement<T>(repository =>
        {
            var identity = database.GetCollection<BsonDocument>("direct_peer_identity").FindById("device");
            if (identity is null)
                return new Outcome<T>.Invalid([new("direct-peer-catalog-unavailable")]);
            var local = ReadDirectIdentity(identity).Identity;
            var selected = DirectPeerRecordJournal.ResolveCatalogInTransaction(repository, target, local, writable, kind);
            return selected is Outcome<DirectPeerBaselineProgress>.Success { Value: var progress } ? action(repository, local, progress) :
                DirectCatalogFailure<DirectPeerBaselineProgress, T>(selected);
        }, token), token);

    private static DirectPeerSelectedRecord ReadDirectTrack(IDirectPeerRecordRepository repository, DirectPeerBaselineManifest manifest, Guid track) =>
        DirectPeerRecordJournal.ReadSelectedRecordInTransaction(repository, manifest, new(CatalogEntityKind.Track, track));

    internal static Outcome<T> DirectCatalogFailure<TSource, T>(Outcome<TSource> failure) => failure switch
    {
        Outcome<TSource>.Conflict conflict => new Outcome<T>.Conflict(conflict.Code, conflict.ActualRevision),
        Outcome<TSource>.Invalid invalid => new Outcome<T>.Invalid(invalid.Issues),
        Outcome<TSource>.Cancelled => new Outcome<T>.Cancelled(),
        Outcome<TSource>.DependencyFailure unavailable => new Outcome<T>.DependencyFailure(unavailable.Code, unavailable.Retryable),
        _ => throw new InvalidOperationException("A failed direct catalog operation was expected.")
    };
}
