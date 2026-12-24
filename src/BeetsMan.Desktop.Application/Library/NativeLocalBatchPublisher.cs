using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.Library;

/// <summary>Commits exact reviewed metadata-only operations to the local native catalog while offline.</summary>
/// <remarks>2026-12-05: FR-LIBRARY-002#ac-batch-commit and FR-LIBRARYREPLICA-001#ac-durable-reconciliation recover the owning proof without sending the library mutation to a peer.</remarks>
public sealed class NativeLocalBatchPublisher(INativeEditOutbox outbox, INativeLibraryWorker worker, IApprovedLibraryBatchPublisher legacy,
    INativeRemovalBatchFiles? removalFiles = null)
    : IApprovedLibraryBatchPublisher
{
    /// <inheritdoc />
    /// <remarks>2026-12-05: FR-LIBRARY-002#ac-batch-commit keeps external work behind exact approval and uses the original local outcome on retry.</remarks>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review and ac-import-retag keep new management approvals at the local batch owner.</remarks>
    public async Task<Outcome<LibraryBatchCommitReceipt>> PublishAsync(LibraryBatchScope scope, LibraryBatchReview review, Guid operationId,
        CancellationToken token)
    {
        if (review.Entries.IsDefaultOrEmpty)
            return await legacy.PublishAsync(scope, review, operationId, token).ConfigureAwait(false);
        var hasMetadata = review.Entries.Any(entry => entry.Change is LibraryBatchChange.NativeMetadata or LibraryBatchChange.Remove { Native: not null });
        var hasRatings = review.Entries.Any(entry => entry.Change is LibraryBatchChange.TrackRating { Native: not null });
        var hasFavorites = review.Entries.Any(entry => entry.Change is LibraryBatchChange.Favorite { RegisteredNative: not null });
        var hasPlaylists = review.Entries.Any(entry => entry.Change is LibraryBatchChange.Playlist { RegisteredCatalog: not null });
        if (!hasMetadata && !hasRatings && !hasFavorites && !hasPlaylists)
            return await legacy.PublishAsync(scope, review with
            {
                // The legacy host's v1 approval positions describe this supported ordered subset.
                // The operation identities and recorded local review positions remain unchanged.
                Entries = [.. review.Entries.Where(entry => !entry.Change.IsNativeManagement)
                    .Select((entry, index) => entry with { Position = index + 1 })]
            }, operationId, token).ConfigureAwait(false);
        if (review.Entries.Any(entry => !entry.Change.IsNativeManagement &&
            entry.Change is not (LibraryBatchChange.NativeMetadata or LibraryBatchChange.Remove { Native: not null } or
            LibraryBatchChange.TrackRating { Native: not null } or
            LibraryBatchChange.Favorite { RegisteredNative: not null } or LibraryBatchChange.Playlist { RegisteredCatalog: not null })))
            return new Outcome<LibraryBatchCommitReceipt>.Invalid([new("native-metadata-batch-mixed-unavailable")]);
        var localRevision = 0L;
        ImmutableArray<LibraryBatchPublishedPlaylist> playlists = default;
        if (hasRatings)
        {
            if (outbox is not INativeTrackRatingBatchStore ratings)
                return new Outcome<LibraryBatchCommitReceipt>.Invalid([new("native-track-rating-batch-unavailable")]);
            var verifiedRatings = await ratings.PrepareSelectedNativeRatingBatchAsync(scope, review, operationId, token).ConfigureAwait(false);
            if (verifiedRatings is not Outcome<long>.Success { Value: var eligibleRatingRevision })
                return LibraryBatchHandlers.CopyFailure<long, LibraryBatchCommitReceipt>(verifiedRatings);
            localRevision = eligibleRatingRevision;
        }
        if (hasFavorites)
        {
            if (outbox is not IRegisteredNativeFavoriteBatchStore favorites)
                return new Outcome<LibraryBatchCommitReceipt>.Invalid([new("registered-native-favorite-batch-unavailable")]);
            var verified = await favorites.PrepareRegisteredNativeFavoritesAsync(scope, review, operationId, token).ConfigureAwait(false);
            if (verified is not Outcome<long>.Success { Value: var eligibleFavoriteRevision })
                return LibraryBatchHandlers.CopyFailure<long, LibraryBatchCommitReceipt>(verified);
            localRevision = Math.Max(localRevision, eligibleFavoriteRevision);
        }
        if (hasPlaylists)
        {
            if (outbox is not IRegisteredNativePlaylistBatchStore playlistStore)
                return new Outcome<LibraryBatchCommitReceipt>.Invalid([new("registered-native-playlist-batch-unavailable")]);
            var verified = await playlistStore.PrepareRegisteredNativePlaylistsAsync(scope, review, operationId, token).ConfigureAwait(false);
            if (verified is not Outcome<RegisteredNativePlaylistBatchPlan>.Success { Value: var playlistPlan })
                return LibraryBatchHandlers.CopyFailure<RegisteredNativePlaylistBatchPlan, LibraryBatchCommitReceipt>(verified);
            localRevision = Math.Max(localRevision, playlistPlan.Baseline);
            playlists = playlistPlan.Playlists;
        }
        if (!hasMetadata)
            return new Outcome<LibraryBatchCommitReceipt>.Success(new(scope.LibraryId, review.Version, operationId, localRevision, Playlists: playlists));
        var prepared = await outbox.PrepareNativeEditBatchAsync(scope, review, operationId, token).ConfigureAwait(false);
        if (prepared is not Outcome<ImmutableArray<NativeEditOutboxEntry>>.Success { Value: var entries })
            return LibraryBatchHandlers.CopyFailure<ImmutableArray<NativeEditOutboxEntry>, LibraryBatchCommitReceipt>(prepared);

        var latest = 0L;
        var effects = ImmutableArray.CreateBuilder<NativeEditOutboxEntry>(entries.Length);
        foreach (var entry in entries)
        {
            if (entry.AcceptedNativeRevision is { } original)
            {
                latest = Math.Max(latest, original);
                effects.Add(entry);
                continue;
            }
            var observed = await ReadOrApplyAsync(worker, entry, token).ConfigureAwait(false);
            if (observed is not Outcome<NativeApplyVerification>.Success { Value: var verification })
                return LibraryBatchHandlers.CopyFailure<NativeApplyVerification, LibraryBatchCommitReceipt>(observed);
            var recorded = await outbox.CompleteNativeEditAsync(entry.Key, verification, CancellationToken.None).ConfigureAwait(false);
            if (recorded is not Outcome<NativeEditOutboxEntry>.Success { Value: { AcceptedNativeRevision: { } revision } completed })
                return new Outcome<LibraryBatchCommitReceipt>.DependencyFailure(recorded is Outcome<NativeEditOutboxEntry>.Conflict conflict
                    ? conflict.Code : "native-edit-local-commit-unavailable", recorded is not Outcome<NativeEditOutboxEntry>.Conflict);
            latest = Math.Max(latest, revision);
            effects.Add(completed);
        }
        if (review.Entries.Any(entry => entry.Change is LibraryBatchChange.Remove { Native.Plan.Mode: RemovalMode.CatalogAndAudio }))
        {
            var files = removalFiles is null
                ? new Outcome<bool>.DependencyFailure("native-audio-delete-owner-unavailable", false)
                : await removalFiles.CompleteAsync(scope, review, operationId, effects.MoveToImmutable(), token).ConfigureAwait(false);
            if (files is not Outcome<bool>.Success { Value: true })
                return LibraryBatchHandlers.CopyFailure<bool, LibraryBatchCommitReceipt>(files);
        }
        if (localRevision > 0 && latest == long.MaxValue)
            return new Outcome<LibraryBatchCommitReceipt>.DependencyFailure("native-library-batch-revision-unavailable", false);
        var batchRevision = localRevision > 0 ? Math.Max(localRevision, latest + 1) : latest;
        return new Outcome<LibraryBatchCommitReceipt>.Success(new(scope.LibraryId, review.Version, operationId, batchRevision, Playlists: playlists));
    }

    /// <summary>Reopens an already applied native operation before attempting its physical effect.</summary>
    public static async Task<Outcome<NativeApplyVerification>> ReadOrApplyAsync(INativeLibraryWorker worker, NativeEditOutboxEntry entry,
        CancellationToken token)
    {
        var observed = await worker.ExecuteAsync(new(NativeWorkerOperation.ReadOutcome, entry.Locations, entry.Approval), token).ConfigureAwait(false);
        if (observed.Status == NativeWorkerStatus.Pending)
            observed = await worker.ExecuteAsync(new(NativeWorkerOperation.Apply, entry.Locations, entry.Approval), token).ConfigureAwait(false);
        return observed is { Status: NativeWorkerStatus.Success, Mutation: { } readback }
            ? new Outcome<NativeApplyVerification>.Success(new(entry.Approval.Intent.Key, entry.Approval.ApprovedIntentDigest, readback))
            : new Outcome<NativeApplyVerification>.DependencyFailure(observed.Code ?? "native-edit-readback-unavailable",
                observed.Status is NativeWorkerStatus.Pending or NativeWorkerStatus.Unavailable);
    }
}

/// <summary>Completes the separately authorized local audio of a sealed batch after its native catalog readbacks.</summary>
public interface INativeRemovalBatchFiles
{
    Task<Outcome<bool>> CompleteAsync(LibraryBatchScope scope, LibraryBatchReview review, Guid approvalOperation,
        ImmutableArray<NativeEditOutboxEntry> acceptedEffects, CancellationToken token);
}
