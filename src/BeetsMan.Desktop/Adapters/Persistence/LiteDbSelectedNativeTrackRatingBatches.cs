using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore : INativeTrackRatingBatchStore
{
    private sealed record PlannedNativeTrackRating(LibraryBatchEntry Entry, LibraryBatchChange.TrackRating Change, NativeEntityKey Mapping);

    /// <inheritdoc />
    Task<Outcome<long>> INativeTrackRatingBatchStore.PrepareSelectedNativeRatingBatchAsync(LibraryBatchScope scope, LibraryBatchReview review, Guid operation,
        CancellationToken token) => OnLaneAsync<long>(() => Transact(() =>
    {
        var ready = PlanSelectedNativeTrackRatingBatch(scope, review, operation, token);
        if (ready is not Outcome<bool>.Success)
            return NativeBaselineFailure<bool, long>(ready);
        var baseline = review.Entries.Select(entry => entry.Change switch
        {
            LibraryBatchChange.TrackRating rating => rating.ExpectedRevision,
            LibraryBatchChange.NativeMetadata metadata => metadata.Intent.ExpectedNativeRevision ?? 0L,
            _ => 0L
        }).DefaultIfEmpty().Max();
        return NextNativePlaylistCatalogRevision(scope.LibraryId, baseline) is { } revision ? new Outcome<long>.Success(revision) :
            new Outcome<long>.Conflict("track-rating-revision-exhausted", baseline);
    }, token), token);

    /// <summary>Checks the immutable sealed native rating subset before any member of a mixed batch writes.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-002#ac-batch-commit and FR-LIBRARY-003#ac-rating-batch verify owning native and accepted app predicates.</remarks>
    private Outcome<bool> PlanSelectedNativeTrackRatingBatch(LibraryBatchScope scope, LibraryBatchReview review, Guid operation, CancellationToken token)
    {
        if (review.ReviewId is not { } reviewId || !WithBatchRepository(repository =>
                NativeSealMatches(repository.Read(scope), review.Version, reviewId, operation) && OrderedNativeRatingEntriesMatch(
                    repository.ReadEntries(scope, review.Version.BatchId), review.Entries)))
            return new Outcome<bool>.Conflict("stale-native-track-rating-review", null);
        var planned = PlanSelectedNativeTrackRatingEffects(scope, review.Version, reviewId, operation, review.Entries, token);
        return planned is Outcome<ImmutableArray<PlannedNativeTrackRating>>.Success ? new Outcome<bool>.Success(true) :
            NativeBaselineFailure<ImmutableArray<PlannedNativeTrackRating>, bool>(planned);
    }

    /// <summary>Accepts the final reviewed rating per track within the same transaction that finalizes all approved local effects.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-002#ac-batch-commit never publishes stars for a staged, discarded or incomplete review.</remarks>
    private Outcome<bool> ReleaseSelectedNativeTrackRatings(LibraryBatchScope scope, LibraryBatchCommitRecord committed, ImmutableArray<LibraryBatchEntry> entries)
    {
        if (!entries.Any(entry => entry.Change is LibraryBatchChange.TrackRating { Native: not null }))
            return new Outcome<bool>.Success(true);

        var approval = committed.Seal.Command.Approval;
        var operation = committed.Seal.OperationId;
        var prepared = PlanSelectedNativeTrackRatingEffects(scope, approval.Version, approval.ReviewId, operation, entries, CancellationToken.None);
        if (prepared is not Outcome<ImmutableArray<PlannedNativeTrackRating>>.Success { Value: var plans })
            return NativeBaselineFailure<ImmutableArray<PlannedNativeTrackRating>, bool>(prepared);
        var revision = committed.Receipt.CatalogRevision;
        var baseline = plans.Max(plan => plan.Mapping.LastObservedRevision);
        var before = database.GetCollection<BsonDocument>("sync_checkpoints").FindById($"{scope.LibraryId:N}/local-catalog")?["AppliedRevision"].AsInt64 ?? 0L;
        var mirrored = CatalogCheckpoint(scope.LibraryId)?["AppliedRevision"].AsInt64 ?? 0L;
        if (revision <= baseline || revision < before || revision <= mirrored)
            return new Outcome<bool>.Conflict("native-track-rating-batch-revision-changed", Math.Max(before, mirrored));
        if (before < revision && AdvanceLocalCatalogRevision(scope.LibraryId, revision - 1) != revision)
            return new Outcome<bool>.Conflict("native-track-rating-batch-revision-changed", before);

        foreach (var plan in plans)
        {
            var change = plan.Change;
            var selected = change.Native!;
            var intent = System.Text.Json.JsonSerializer.Serialize(new
            {
                scope.LibraryId, scope.OriginInstanceId, Batch = approval, ApprovalOperationId = operation, Stage = plan.Entry
            });
            var written = ApplySelectedNativeTrackRating(scope, selected.Selection, plan.Mapping, selected.BeforeAccepted, change.Rating,
                plan.Entry.OperationId, intent, agreedRevision: revision);
            if (written is not Outcome<TrackRatingState>.Success)
                return NativeBaselineFailure<TrackRatingState, bool>(written);
        }
        return new Outcome<bool>.Success(true);
    }

    /// <summary>Plans only current exact native ratings while allowing their own completed native metadata effects to advance mapping revisions.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories keeps repeated rating proposals serial and refuses unrelated writes.</remarks>
    private Outcome<ImmutableArray<PlannedNativeTrackRating>> PlanSelectedNativeTrackRatingEffects(LibraryBatchScope scope, LibraryBatchVersion version,
        Guid review, Guid operation, ImmutableArray<LibraryBatchEntry> changes, CancellationToken token)
    {
        var byTrack = new Dictionary<Guid, PlannedNativeTrackRating>();
        foreach (var entry in changes)
        {
            token.ThrowIfCancellationRequested();
            if (entry.Change is not LibraryBatchChange.TrackRating { Native: { } reviewed } rating)
                continue;
            var selected = reviewed.Selection;
            var authority = AuthorizeSelectedNativeTrackRating(scope, selected, true, token);
            if (authority is not Outcome<bool>.Success)
                return NativeBaselineFailure<bool, ImmutableArray<PlannedNativeTrackRating>>(authority);
            if (selected.Track.StableTrackId != rating.TrackId || FindExactNativeRatedItem(selected.Track) is not { } mapping)
                return MissingRating<ImmutableArray<PlannedNativeTrackRating>>();
            if (mapping.LastObservedRevision != rating.ExpectedRevision && !SameBatchNativeRatingPredecessor(scope, version, review, operation, changes, rating, mapping))
                return new Outcome<ImmutableArray<PlannedNativeTrackRating>>.Conflict("stale-track-rating", mapping.LastObservedRevision);
            var before = ReadAcceptedNativeTrackRating(scope.LibraryId, rating.TrackId);
            var previous = byTrack.TryGetValue(rating.TrackId, out var original) ? original.Change.Rating : before?.Rating;
            if (rating.Rating is < 1 or > 5 || before != reviewed.BeforeAccepted || previous != rating.Before ||
                original is not null && original.Change.ExpectedRevision != rating.ExpectedRevision)
                return new Outcome<ImmutableArray<PlannedNativeTrackRating>>.Conflict("stale-track-rating", mapping.LastObservedRevision);
            byTrack[rating.TrackId] = new(entry, rating, mapping);
        }
        return new Outcome<ImmutableArray<PlannedNativeTrackRating>>.Success([.. byTrack.Values.OrderBy(plan => plan.Entry.Position)]);
    }

    /// <summary>Recognizes a higher mapped native revision only when this exact review already verified that same physical operation.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-002#ac-batch-commit and FR-LIBRARYREPLICA-001#ac-durable-reconciliation preserve mixed retry and still reject competing effects.</remarks>
    private bool SameBatchNativeRatingPredecessor(LibraryBatchScope scope, LibraryBatchVersion version, Guid review, Guid operation,
        ImmutableArray<LibraryBatchEntry> changes, LibraryBatchChange.TrackRating selected, NativeEntityKey owner)
    {
        var native = changes.Where(entry => entry.Change is LibraryBatchChange.NativeMetadata { Intent.TargetKind: NativeEntityKind.Item } metadata &&
            metadata.Intent.StableEntityId == selected.TrackId).ToArray();
        if (native.Length == 0 || ((LibraryBatchChange.NativeMetadata)native[0].Change).Intent.ExpectedNativeRevision != selected.ExpectedRevision)
            return false;
        var outbox = database.GetCollection<BsonDocument>(NativeEditOutboxCollection);
        return native.Any(entry =>
        {
            var id = NativeOutboxId(new(scope.LibraryId, scope.OriginInstanceId, entry.OperationId));
            if (outbox.FindById(id) is not { } row)
                return false;
            var accepted = ReadNativeOutboxEntry(row);
            return accepted.BatchId == version.BatchId && accepted.ReviewId == review && accepted.ApprovalOperationId == operation &&
                accepted.AcceptedNativeRevision == owner.LastObservedRevision && accepted.Readback?.NativeKey == owner.NativeKey;
        });
    }

    private static bool OrderedNativeRatingEntriesMatch(ImmutableArray<LibraryBatchEntry> stored, ImmutableArray<LibraryBatchEntry> submitted)
    {
        if (stored.IsDefaultOrEmpty || submitted.IsDefaultOrEmpty || stored.Length != submitted.Length)
            return false;
        return stored.Zip(submitted).All(pair => pair.First.OperationId == pair.Second.OperationId && pair.First.Position == pair.Second.Position &&
            (pair.First.Change is not LibraryBatchChange.TrackRating { Native: not null } && pair.Second.Change is not LibraryBatchChange.TrackRating { Native: not null } ||
                pair.First.Change == pair.Second.Change));
    }
}
