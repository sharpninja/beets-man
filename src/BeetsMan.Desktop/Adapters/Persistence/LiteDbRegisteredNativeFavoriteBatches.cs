using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore : IRegisteredNativeFavoriteBatchStore
{
    private sealed record ReviewedRegisteredFavorite(RegisteredNativeEditAuthority Authority, Guid OperationId, LibraryBatchChange.Favorite Favorite);

    /// <summary>Fences the exact favorite review and exact currently selected native baseline before external effects begin.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review delays share eligibility until the entire review commits.</remarks>
    Task<Outcome<long>> IRegisteredNativeFavoriteBatchStore.PrepareRegisteredNativeFavoritesAsync(LibraryBatchScope scope, LibraryBatchReview review,
        Guid operation, CancellationToken token) => OnLaneAsync<long>(() => Transact(() =>
    {
        if (review.ReviewId is not { } reviewId || !WithBatchRepository(repository =>
            NativeSealMatches(repository.Read(scope), review.Version, reviewId, operation) &&
            RegisteredFavoriteStagesMatch(repository.ReadEntries(scope, review.Version.BatchId), review.Entries)))
            return new Outcome<long>.Conflict("stale-registered-native-favorite-review", null);
        var planned = PlanRegisteredNativeFavorites(scope, review.Entries, token);
        if (planned is not Outcome<ImmutableArray<ReviewedRegisteredFavorite>>.Success { Value: var ready })
            return NativeBaselineFailure<ImmutableArray<ReviewedRegisteredFavorite>, long>(planned);
        var revision = NextNativePlaylistCatalogRevision(scope.LibraryId, ready.Select(plan => plan.Favorite.ExpectedRevision).DefaultIfEmpty().Max());
        return revision is { } next ? SuccessRecord(next) : RecordConflict<long>("registered-native-favorite-revision-exhausted");
    }, token), token);

    /// <summary>Commits the final reviewed favorite per Item with the same transaction that finalizes native delivery.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review and ac-durable-reconciliation leave no outbound effect from a rejected or reverted batch.</remarks>
    private Outcome<bool> ReleaseRegisteredNativeFavorites(LibraryBatchScope scope, LibraryBatchCommitRecord committed, ImmutableArray<LibraryBatchEntry> entries)
    {
        if (!entries.Any(entry => entry.Change is LibraryBatchChange.Favorite { RegisteredNative: not null }))
            return SuccessRecord(true);
        var planned = PlanRegisteredNativeFavorites(scope, entries, CancellationToken.None);
        if (planned is not Outcome<ImmutableArray<ReviewedRegisteredFavorite>>.Success { Value: var ready })
            return NativeBaselineFailure<ImmutableArray<ReviewedRegisteredFavorite>, bool>(planned);
        var requested = committed.Receipt.CatalogRevision;
        var prior = database.GetCollection<BsonDocument>("sync_checkpoints").FindById($"{scope.LibraryId:N}/local-catalog")?["AppliedRevision"].AsInt64 ?? 0L;
        if (prior > requested || requested <= (CatalogCheckpoint(scope.LibraryId)?["AppliedRevision"].AsInt64 ?? 0L) ||
            ready.Any(plan => requested <= plan.Favorite.ExpectedRevision))
            return RecordConflict<bool>("registered-native-favorite-batch-revision-changed", prior);
        if (prior < requested) AdvanceLocalCatalogRevision(scope.LibraryId, requested - 1);
        foreach (var plan in ready)
        {
            var favorite = plan.Favorite;
            if (!AcceptLocalRegisteredListener(plan.Authority, plan.OperationId, requested,
                new LibraryRecordIntent.Favorite(favorite.TrackId, favorite.IsFavorite, favorite.ExpectedRevision)))
                return RecordConflict<bool>("registered-native-listener-local-readback-failed");
        }
        return SuccessRecord(true);
    }

    private Outcome<ImmutableArray<ReviewedRegisteredFavorite>> PlanRegisteredNativeFavorites(LibraryBatchScope scope,
        ImmutableArray<LibraryBatchEntry> entries, CancellationToken token)
    {
        var result = new Dictionary<Guid, ReviewedRegisteredFavorite>();
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry.Change is not LibraryBatchChange.Favorite { RegisteredNative: { } reviewed } favorite)
                continue;
            var resolved = ActiveRegisteredListener(new(scope.LibraryId, scope.OriginInstanceId), favorite.TrackId);
            if (resolved is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var current })
                return NativeBaselineFailure<RegisteredNativeEditAuthority, ImmutableArray<ReviewedRegisteredFavorite>>(resolved);
            if (reviewed != new RegisteredNativeListenerSelection(current.Access.Enrollment.AgreementId, current.Access.SnapshotId,
                current.Binding.LocalCatalogId, current.Binding.Revision))
                return RecordConflict<ImmutableArray<ReviewedRegisteredFavorite>>("registered-native-favorite-scope-changed");
            var tracked = NativeFavorite(scope.LibraryId, favorite.TrackId);
            if (RegisteredFavoriteResolutionBlocksWrite(current, favorite.TrackId))
                return RecordConflict<ImmutableArray<ReviewedRegisteredFavorite>>("registered-native-favorite-resolution-in-progress", tracked.Revision);
            var before = result.TryGetValue(favorite.TrackId, out var preceding) ? preceding.Favorite.IsFavorite : tracked.IsFavorite;
            if (tracked.Revision != favorite.ExpectedRevision || before != favorite.Before)
                return RecordConflict<ImmutableArray<ReviewedRegisteredFavorite>>("stale-local-favorite", tracked.Revision);
            result[favorite.TrackId] = new(current, entry.OperationId, favorite);
        }
        return SuccessRecord(result.Values.ToImmutableArray());
    }

    private static bool RegisteredFavoriteStagesMatch(ImmutableArray<LibraryBatchEntry> stored, ImmutableArray<LibraryBatchEntry> requested) =>
        stored.Length == requested.Length && stored.Zip(requested).All(pair => pair.First.OperationId == pair.Second.OperationId &&
            pair.First.Position == pair.Second.Position && (pair.First.Change is not LibraryBatchChange.Favorite { RegisteredNative: not null } &&
            pair.Second.Change is not LibraryBatchChange.Favorite { RegisteredNative: not null } || pair.First.Change == pair.Second.Change));
}
