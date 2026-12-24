using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Native.Persistence;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Publishes an exact Direct review while withholding both playlist and native delivery until final settlement.</summary>
/// <remarks>2026-12-05: FR-LIBRARY-002#ac-batch-commit preflights the whole batch before any native effect and commits both delivery roles together.</remarks>
internal sealed class DirectNativePlaylistBatchPublisher(LiteDbDesktopPlaylistStore store, INativeLibraryWorker worker,
    IApprovedLibraryBatchPublisher nativeOnly, INativeRemovalBatchFiles? removalFiles = null) : IApprovedLibraryBatchPublisher
{
    public async Task<Outcome<LibraryBatchCommitReceipt>> PublishAsync(LibraryBatchScope scope, LibraryBatchReview review, Guid operation,
        CancellationToken token)
    {
        if (!review.Entries.Any(entry => entry.Change is LibraryBatchChange.Playlist or LibraryBatchChange.Favorite))
            return await nativeOnly.PublishAsync(scope, review, operation, token).ConfigureAwait(false);
        var prepared = await store.PrepareDirectNativePlaylistBatchAsync(scope, review, operation, token).ConfigureAwait(false);
        if (prepared is not Outcome<PreparedDirectNativePlaylistBatch>.Success { Value: var plan })
            return LiteDbDesktopPlaylistStore.DirectCatalogFailure<PreparedDirectNativePlaylistBatch, LibraryBatchCommitReceipt>(prepared);

        var nativeEffects = ImmutableArray.CreateBuilder<NativeEditOutboxEntry>(plan.Native.Length);
        foreach (var edit in plan.Native)
        {
            if (edit.AcceptedNativeRevision is not null)
            {
                nativeEffects.Add(edit);
                continue;
            }
            var applied = await NativeLocalBatchPublisher.ReadOrApplyAsync(worker, edit, token).ConfigureAwait(false);
            if (applied is not Outcome<NativeApplyVerification>.Success { Value: var readback })
                return await HoldPreparedBatchAsync(scope, review, operation, edit, applied, "native-playlist-batch-native-readback-unavailable").ConfigureAwait(false);
            var accepted = await ((INativeEditOutbox)store).CompleteNativeEditAsync(edit.Key, readback, CancellationToken.None).ConfigureAwait(false);
            if (accepted is not Outcome<NativeEditOutboxEntry>.Success { Value: { AcceptedNativeRevision: not null } completed })
                return await HoldPreparedBatchAsync(scope, review, operation, edit, accepted, "native-playlist-batch-native-acceptance-unavailable").ConfigureAwait(false);
            nativeEffects.Add(completed);
        }
        if (review.Entries.Any(entry => entry.Change is LibraryBatchChange.Remove { Native.Plan.Mode: RemovalMode.CatalogAndAudio }))
        {
            var audio = removalFiles is null ? new Outcome<bool>.DependencyFailure("native-audio-delete-owner-unavailable", false)
                : await removalFiles.CompleteAsync(scope, review, operation, nativeEffects.MoveToImmutable(), token).ConfigureAwait(false);
            if (audio is not Outcome<bool>.Success { Value: true })
                return LiteDbDesktopPlaylistStore.DirectCatalogFailure<bool, LibraryBatchCommitReceipt>(audio);
        }
        return new Outcome<LibraryBatchCommitReceipt>.Success(plan.Receipt);
    }

    /// <summary>Retains the exact terminal child without releasing any of the sealed batch's publication paths.</summary>
    private async Task<Outcome<LibraryBatchCommitReceipt>> HoldPreparedBatchAsync<T>(LibraryBatchScope scope, LibraryBatchReview review,
        Guid operation, NativeEditOutboxEntry edit, Outcome<T> result, string fallback)
    {
        if (result is Outcome<T>.Cancelled)
            return new Outcome<LibraryBatchCommitReceipt>.Cancelled();
        if (result is Outcome<T>.DependencyFailure { Retryable: true } pending)
            return new Outcome<LibraryBatchCommitReceipt>.DependencyFailure(pending.Code, true);

        var code = result switch
        {
            Outcome<T>.DependencyFailure failure => failure.Code,
            Outcome<T>.Conflict conflict => conflict.Code,
            Outcome<T>.Invalid { Issues.Count: > 0 } invalid => invalid.Issues[0].Code,
            _ => fallback
        };
        var intent = edit.Approval.Intent;
        NativeMutationReadback? observed = null;
        if (intent.Before is { } before)
        {
            var current = await worker.ExecuteAsync(new(NativeWorkerOperation.Inspect, edit.Locations), CancellationToken.None).ConfigureAwait(false);
            if (current is { Status: NativeWorkerStatus.Success, Inspection: { } inspection })
            {
                var records = intent.TargetKind == NativeEntityKind.Item ? inspection.Items : inspection.Albums;
                var record = records.FirstOrDefault(candidate => candidate.Kind == intent.TargetKind && candidate.NativeKey == before.NativeKey);
                observed = new(before.NativeKey, intent.TargetKind, record, record is null);
            }
        }
        var held = await store.HoldDirectNativeBatchChildAsync(scope, review, operation, edit, code, observed, CancellationToken.None).ConfigureAwait(false);
        return new Outcome<LibraryBatchCommitReceipt>.DependencyFailure(held is Outcome<bool>.Success
            ? code : "native-playlist-batch-hold-unavailable", false);
    }
}

/// <summary>Contains immutable playlist ownership and prepared native effects for one sealed local review.</summary>
internal sealed record PreparedDirectNativePlaylistBatch(ImmutableArray<NativeEditOutboxEntry> Native, LibraryBatchCommitReceipt Receipt);

public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string NativeDirectPlaylistBatchCommand = "DirectNativePlaylistBatch";

    /// <summary>Records all app-owned preconditions and native intents before the worker can change any physical catalog.</summary>
    internal Task<Outcome<PreparedDirectNativePlaylistBatch>> PrepareDirectNativePlaylistBatchAsync(LibraryBatchScope scope, LibraryBatchReview review,
        Guid operation, CancellationToken token) => OnLaneAsync(() => TransactPeerAgreement<PreparedDirectNativePlaylistBatch>(repository =>
    {
        var prior = scope.NativeDirectCatalog.HasValue ? PendingRecords().FindById(NativeDirectPlaylistBatchId(scope, operation)) : null;
        if (prior is not null && prior["State"].IsString && prior["State"].AsString == "Held")
            return ReadHeldDirectNativeBatch(scope, review, operation, prior);
        var authorized = ResolveDirectNativePlaylistOwner(repository, scope, true, token);
        if (authorized is Outcome<NativeDirectPlaylistOwner>.Success { Value: var native })
            return PrepareDirectNativePlaylistBatch(scope, native.Selection, native.Agreement, review, operation, token);
        return prior is not null
            ? new Outcome<PreparedDirectNativePlaylistBatch>.DependencyFailure("native-playlist-batch-authority-changed", true)
            : DirectCatalogFailure<NativeDirectPlaylistOwner, PreparedDirectNativePlaylistBatch>(authorized);
    }, token), token);

    private Outcome<PreparedDirectNativePlaylistBatch> PrepareDirectNativePlaylistBatch(LibraryBatchScope scope, SelectedDirectNativeCatalog owner,
        DirectPeerAgreementState agreement, LibraryBatchReview review, Guid operation, CancellationToken token)
    {
        if (review.ReviewId is not { } reviewId || !WithBatchRepository(repository =>
                NativeSealMatches(repository.Read(scope), review.Version, reviewId, operation) &&
                NativeDirectPlaylistReviewMatches(repository.ReadEntries(scope, review.Version.BatchId), review.Entries)))
            return new Outcome<PreparedDirectNativePlaylistBatch>.Conflict("stale-native-playlist-batch-review", null);
        var pending = PendingRecords();
        var key = NativeDirectPlaylistBatchId(scope, operation);
        var prior = pending.FindById(key);
        var planned = PlanDirectNativePlaylistBatch(scope, owner, operation, review.Entries);
        if (planned is not Outcome<DirectNativePlaylistBatchPlan>.Success { Value: var plan })
            return prior is null ? DirectCatalogFailure<DirectNativePlaylistBatchPlan, PreparedDirectNativePlaylistBatch>(planned)
                : new Outcome<PreparedDirectNativePlaylistBatch>.DependencyFailure("native-playlist-batch-owner-changed", true);
        var pinned = WriteDirectNativePlaylistBatch(scope, owner, agreement, operation, review.Version, reviewId, review.Entries, plan);
        if (prior is not null && !prior.Equals(pinned))
            return new Outcome<PreparedDirectNativePlaylistBatch>.DependencyFailure("native-playlist-batch-owner-changed", true);

        var hasRatings = review.Entries.Any(entry => entry.Change is LibraryBatchChange.TrackRating { Native: not null });
        if (hasRatings)
        {
            var checkedRatings = PlanSelectedNativeTrackRatingBatch(scope, review, operation, token);
            if (checkedRatings is not Outcome<bool>.Success)
                return prior is null ? DirectCatalogFailure<bool, PreparedDirectNativePlaylistBatch>(checkedRatings)
                    : new Outcome<PreparedDirectNativePlaylistBatch>.DependencyFailure("native-playlist-batch-rating-owner-changed", true);
        }

        var native = ImmutableArray<NativeEditOutboxEntry>.Empty;
        if (review.Entries.Any(entry => entry.Change is LibraryBatchChange.NativeMetadata or LibraryBatchChange.Remove { Native: not null }))
        {
            if (review.Entries.Any(entry => entry.Change is LibraryBatchChange.Remove { Native: { } removal } &&
                removal.SnapshotId != owner.SnapshotId))
                return NativePlaylistDenied<PreparedDirectNativePlaylistBatch>();
            var prepared = PrepareNativeEditBatch(scope, review, operation, token, allowDirectAppRecords: true, allowNativeRatings: hasRatings);
            if (prepared is not Outcome<ImmutableArray<NativeEditOutboxEntry>>.Success preparedEdits)
                return prior is null ? DirectCatalogFailure<ImmutableArray<NativeEditOutboxEntry>, PreparedDirectNativePlaylistBatch>(prepared)
                    : new Outcome<PreparedDirectNativePlaylistBatch>.DependencyFailure("native-playlist-batch-native-acceptance-unavailable", true);
            native = preparedEdits.Value;
        }
        if (prior is null) pending.Insert(pinned);
        var revision = NextNativePlaylistCatalogRevision(scope.LibraryId, plan.Baseline);
        return revision is { } next
            ? new Outcome<PreparedDirectNativePlaylistBatch>.Success(new(native, new(scope.LibraryId, review.Version, operation, next, plan.Receipts)))
            : new Outcome<PreparedDirectNativePlaylistBatch>.DependencyFailure("native-playlist-catalog-revision-unavailable", false);
    }

    private Outcome<bool> ReleaseDirectNativePlaylistBatch(LibraryBatchScope scope, LibraryBatchCommitRecord committed,
        ImmutableArray<LibraryBatchEntry> entries)
    {
        if (scope.NativeDirectCatalog is null || !entries.Any(entry => entry.Change is LibraryBatchChange.Playlist or LibraryBatchChange.Favorite))
            return new Outcome<bool>.Success(true);

        var repository = new DirectPeerAgreements(database);
        try
        {
            var owner = ResolveDirectNativePlaylistOwner(repository, scope, true, CancellationToken.None);
            if (owner is not Outcome<NativeDirectPlaylistOwner>.Success { Value: var native })
                return DirectCatalogFailure<NativeDirectPlaylistOwner, bool>(owner);
            var operation = committed.Seal.OperationId;
            var pending = PendingRecords();
            var id = NativeDirectPlaylistBatchId(scope, operation);
            var planned = PlanDirectNativePlaylistBatch(scope, native.Selection, operation, entries);
            if (planned is not Outcome<DirectNativePlaylistBatchPlan>.Success { Value: var plan })
                return DirectCatalogFailure<DirectNativePlaylistBatchPlan, bool>(planned);
            var expected = WriteDirectNativePlaylistBatch(scope, native.Selection, native.Agreement, operation, committed.Receipt.Version,
                committed.Seal.Command.Approval.ReviewId, entries, plan);
            if (pending.FindById(id) is not { } saved || !saved.Equals(expected) ||
                !plan.Receipts.SequenceEqual(committed.Receipt.Playlists) ||
                NextNativePlaylistCatalogRevision(scope.LibraryId, plan.Baseline) != committed.Receipt.CatalogRevision)
                return new Outcome<bool>.DependencyFailure("native-playlist-batch-receipt-changed", true);

            var revision = AdvanceLocalCatalogRevision(scope.LibraryId, plan.Baseline);
            foreach (var publication in plan.Playlists)
            {
                var applied = ApplyNativeDirectPlaylist(native.Selection, native.Agreement, operation, revision, publication);
                if (applied is not Outcome<bool>.Success) return applied;
            }
            foreach (var favorite in plan.Favorites)
            {
                var favoriteId = LibraryRecordIdentity.Favorite(scope.LibraryId, favorite.TrackId);
                var change = FavoriteProjection(favoriteId, favorite.TrackId, favorite.IsFavorite);
                var applied = ApplyOwnNativeListener(native.Selection, native.Agreement, operation, revision, favorite.TrackId, change,
                    favorite.ExpectedRevision);
                if (applied is not Outcome<bool>.Success) return applied;
            }
            saved["State"] = "Finalized";
            return pending.Update(saved) ? new Outcome<bool>.Success(true)
                : new Outcome<bool>.DependencyFailure("native-playlist-batch-receipt-unavailable", true);
        }
        finally { repository.Close(); }
    }

    private Outcome<DirectNativePlaylistBatchPlan> PlanDirectNativePlaylistBatch(LibraryBatchScope scope, SelectedDirectNativeCatalog owner,
        Guid operation, ImmutableArray<LibraryBatchEntry> entries)
    {
        var plans = new Dictionary<(bool Existing, Guid Identity), NativeDirectPlaylistPublication>();
        var favorites = new Dictionary<Guid, LibraryBatchChange.Favorite>();
        var receipts = ImmutableArray.CreateBuilder<LibraryBatchPublishedPlaylist>();
        var ratedTracks = entries.Select(entry => entry.Change).OfType<LibraryBatchChange.TrackRating>()
            .Where(rating => rating.Native is not null).Select(rating => rating.TrackId).ToHashSet();
        var baseline = 0L;
        foreach (var entry in entries)
        {
            if (entry.Change.IsNativeManagement)
                continue;
            if (entry.Change is LibraryBatchChange.Remove { Native: { } removal })
            {
                baseline = Math.Max(baseline, removal.Entries.Max(item => item.ExpectedNativeRevision));
                continue;
            }
            if (entry.Change is LibraryBatchChange.NativeMetadata metadata)
            {
                var previous = metadata.Intent.ExpectedNativeRevision ?? 0L;
                if (metadata.Intent.TargetKind == NativeEntityKind.Item && ratedTracks.Contains(metadata.Intent.StableEntityId))
                {
                    if (previous == long.MaxValue)
                        return new Outcome<DirectNativePlaylistBatchPlan>.Conflict("native-track-rating-batch-revision-exhausted", previous);
                    previous++;
                }
                baseline = Math.Max(baseline, previous);
                continue;
            }
            if (entry.Change is LibraryBatchChange.TrackRating { Native: not null } rating)
            {
                baseline = Math.Max(baseline, rating.ExpectedRevision);
                continue;
            }
            if (entry.Change is LibraryBatchChange.Favorite favorite)
            {
                if (!NativeListenerTrackExists(owner, favorite.TrackId))
                    return NativePlaylistDenied<DirectNativePlaylistBatchPlan>();
                var accepted = NativeFavorite(scope.LibraryId, favorite.TrackId);
                var staged = favorites.GetValueOrDefault(favorite.TrackId);
                if (favorite.ExpectedRevision != accepted.Revision || favorite.Before != (staged?.IsFavorite ?? accepted.IsFavorite))
                    return new Outcome<DirectNativePlaylistBatchPlan>.Conflict("stale-local-favorite", accepted.Revision);
                favorites[favorite.TrackId] = favorite with { Before = staged?.Before ?? favorite.Before };
                baseline = Math.Max(baseline, accepted.Revision);
                continue;
            }
            if (entry.Change is not LibraryBatchChange.Playlist playlist || playlist.QueueSource is { ExpectedRevisionPinned: false } ||
                playlist.QueueSource is not null && playlist.BasePlaylist is null || playlist.BasePlaylist is null && playlist.DraftId == Guid.Empty)
                return new Outcome<DirectNativePlaylistBatchPlan>.Invalid([new("native-playlist-batch-change-unavailable")]);
            var identity = (playlist.BasePlaylist is not null, playlist.BasePlaylist?.PlaylistId ?? playlist.DraftId);
            var allocated = NativePlaylistBatchPlaylistId(scope, operation, identity.Item2);
            var planned = PlanNativeDirectPlaylist(owner, playlist.BasePlaylist, playlist.Name, playlist.Entries, allocated);
            if (planned is not Outcome<NativeDirectPlaylistPublication>.Success { Value: var body })
                return DirectCatalogFailure<NativeDirectPlaylistPublication, DirectNativePlaylistBatchPlan>(planned);
            if (plans.TryGetValue(identity, out var prior) && (prior.Before != body.Before || prior.Version != body.Version))
                return new Outcome<DirectNativePlaylistBatchPlan>.Conflict("stale-saved-playlist", prior.Before?.Revision);

            plans[identity] = body;
            baseline = Math.Max(baseline, body.BaseSourceRevision);
            receipts.Add(new(entry.OperationId, body.Version));
        }
        return new Outcome<DirectNativePlaylistBatchPlan>.Success(new([.. plans.Values.OrderBy(item => item.Version.PlaylistId)],
            [.. favorites.Values.OrderBy(item => item.TrackId)], receipts.ToImmutable(), baseline));
    }

    private long? NextNativePlaylistCatalogRevision(Guid library, long baseline)
    {
        var local = database.GetCollection<BsonDocument>("sync_checkpoints").FindById($"{library:N}/local-catalog");
        var mirrored = CatalogCheckpoint(library)?["AppliedRevision"].AsInt64 ?? 0;
        var latest = Math.Max(Math.Max(mirrored, baseline), local?["AppliedRevision"].AsInt64 ?? 0);
        return latest == long.MaxValue ? null : latest + 1;
    }

    private static bool NativeDirectPlaylistReviewMatches(ImmutableArray<LibraryBatchEntry> stored, ImmutableArray<LibraryBatchEntry> submitted) =>
        !submitted.IsDefaultOrEmpty && stored.Length == submitted.Length && stored.Zip(submitted).All(pair =>
            pair.First.OperationId == pair.Second.OperationId && pair.First.Position == pair.Second.Position &&
            ((pair.First.Change, pair.Second.Change) switch
            {
                (LibraryBatchChange.Playlist first, LibraryBatchChange.Playlist second) => SameNativeDirectPlaylistReview(first, second),
                (LibraryBatchChange.Favorite first, LibraryBatchChange.Favorite second) => first == second,
                (LibraryBatchChange.TrackRating { Native: not null } first, LibraryBatchChange.TrackRating { Native: not null } second) =>
                    first == second,
                (LibraryBatchChange.NativeMetadata first, LibraryBatchChange.NativeMetadata second) =>
                    first.ReviewedCatalogRevision == second.ReviewedCatalogRevision &&
                    string.Equals(NativeApprovalDigest.Compute(first.Intent), NativeApprovalDigest.Compute(second.Intent), StringComparison.Ordinal),
                (LibraryBatchChange.Remove, LibraryBatchChange.Remove) => MatchesNativeRemovalStage(pair.First, pair.Second),
                _ when pair.First.Change.IsNativeManagement => ExactNativeManagementStage(pair.First, pair.Second),
                _ => false
            }));

    private static bool SameNativeDirectPlaylistReview(LibraryBatchChange.Playlist first, LibraryBatchChange.Playlist second) =>
        first.DraftId == second.DraftId && first.DraftRevision == second.DraftRevision && first.BasePlaylist == second.BasePlaylist &&
        string.Equals(first.Name, second.Name, StringComparison.Ordinal) && first.QueueSource == second.QueueSource &&
        !first.Entries.IsDefault && !second.Entries.IsDefault && first.Entries.SequenceEqual(second.Entries);

    private static BsonDocument WriteDirectNativePlaylistBatch(LibraryBatchScope scope, SelectedDirectNativeCatalog owner,
        DirectPeerAgreementState agreement, Guid operation, LibraryBatchVersion version, Guid review, ImmutableArray<LibraryBatchEntry> entries,
        DirectNativePlaylistBatchPlan plan) => new()
    {
        ["_id"] = NativeDirectPlaylistBatchId(scope, operation), ["CommandType"] = NativeDirectPlaylistBatchCommand, ["State"] = "Prepared",
        ["LibraryId"] = scope.LibraryId, ["DirectAgreementId"] = agreement.Transcript.ProposalId,
        ["OriginInstanceId"] = scope.OriginInstanceId, ["OperationId"] = operation,
        ["Payload"] = new BsonDocument
        {
            ["Version"] = 1, ["ScopeDigest"] = agreement.TermsDigest, ["ApprovalRevision"] = agreement.Revision,
            ["LocalCatalogId"] = owner.Binding.LocalCatalogId, ["SnapshotId"] = owner.SnapshotId,
            ["BatchId"] = version.BatchId, ["BatchRevision"] = version.Revision, ["ReviewId"] = review,
            ["ReviewDigest"] = NativeDirectReviewDigest(entries),
            ["Playlists"] = new BsonArray(plan.Playlists.Select(playlist => new BsonDocument
            {
                ["PlaylistId"] = playlist.Version.PlaylistId, ["Revision"] = playlist.Version.Revision,
                ["PreviousSourceRevision"] = playlist.BaseSourceRevision, ["Name"] = playlist.Name,
                ["Entries"] = WriteEntries(playlist.Entries)
            })),
            ["Receipts"] = new BsonArray(plan.Receipts.Select(receipt => new BsonDocument
            {
                ["OperationId"] = receipt.EntryOperationId, ["PlaylistId"] = receipt.Version.PlaylistId,
                ["PlaylistRevision"] = receipt.Version.Revision
            }))
        }
    };

    private static string NativeDirectReviewDigest(ImmutableArray<LibraryBatchEntry> entries) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(entries)));

    private static string NativeDirectPlaylistBatchId(LibraryBatchScope scope, Guid operation) =>
        $"direct-native-playlist-batch/{scope.LibraryId:N}/{scope.NativeDirectCatalog!.Value.AgreementId:N}/{scope.OriginInstanceId:N}/{operation:N}";

    private static Guid NativePlaylistBatchPlaylistId(LibraryBatchScope scope, Guid operation, Guid draft) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"{NativeDirectPlaylistBatchId(scope, operation)}/{draft:N}")).AsSpan(0, 16), bigEndian: true);

    private sealed record DirectNativePlaylistBatchPlan(ImmutableArray<NativeDirectPlaylistPublication> Playlists,
        ImmutableArray<LibraryBatchChange.Favorite> Favorites,
        ImmutableArray<LibraryBatchPublishedPlaylist> Receipts, long Baseline);
}
