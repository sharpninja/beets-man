using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore : IRegisteredNativePlaylistBatchStore
{
    private const string RegisteredPlaylistBatch = "RegisteredNativePlaylistBatch";

    /// <summary>Pins the reviewed scope, original inputs and resulting playlist identity before any other owner applies physically.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review forbids delivering a private draft or partial batch.</remarks>
    Task<Outcome<RegisteredNativePlaylistBatchPlan>> IRegisteredNativePlaylistBatchStore.PrepareRegisteredNativePlaylistsAsync(
        LibraryBatchScope scope, LibraryBatchReview review, Guid operation, CancellationToken token) =>
        OnLaneAsync(() => Transact(() =>
        {
            if (review.ReviewId is not { } reviewId || !WithBatchRepository(repository =>
                    NativeSealMatches(repository.Read(scope), review.Version, reviewId, operation) &&
                    RegisteredPlaylistReviewDigest(repository.ReadEntries(scope, review.Version.BatchId)) == RegisteredPlaylistReviewDigest(review.Entries)))
                return new Outcome<RegisteredNativePlaylistBatchPlan>.Conflict("stale-registered-native-playlist-review", null);

            var planned = PlanRegisteredPlaylistBatch(scope, operation, review.Entries, token);
            if (planned is not Outcome<VerifiedRegisteredPlaylistBatch>.Success { Value: var plan })
                return NativeBaselineFailure<VerifiedRegisteredPlaylistBatch, RegisteredNativePlaylistBatchPlan>(planned);
            var expected = WriteRegisteredPlaylistBatch(plan, review.Version, reviewId, review.Entries, operation);
            var pending = PendingRecords();
            if (pending.FindById(expected["_id"]) is { } existing)
            {
                if (!existing.Equals(expected))
                    return new Outcome<RegisteredNativePlaylistBatchPlan>.DependencyFailure("registered-native-playlist-batch-proof-changed", true);
            }
            else
                pending.Insert(expected);

            var revision = NextNativePlaylistCatalogRevision(scope.LibraryId, plan.Baseline);
            return revision is { } next ? new Outcome<RegisteredNativePlaylistBatchPlan>.Success(new(next, plan.Receipts)) :
                new Outcome<RegisteredNativePlaylistBatchPlan>.DependencyFailure("registered-native-playlist-batch-revision-unavailable", false);
        }, token), token);

    /// <summary>Publishes every reviewed playlist and queues one immutable group in the same transaction as final approval.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-002#ac-batch-commit rechecks local before editions, exact review and current authority before exposing any group.</remarks>
    private Outcome<bool> ReleaseRegisteredNativePlaylists(LibraryBatchScope scope, LibraryBatchCommitRecord committed, ImmutableArray<LibraryBatchEntry> entries)
    {
        if (!entries.Any(entry => entry.Change is LibraryBatchChange.Playlist { RegisteredCatalog: not null }))
            return new Outcome<bool>.Success(true);
        var receipt = committed.Receipt;
        var planned = PlanRegisteredPlaylistBatch(scope, receipt.OperationId, entries, CancellationToken.None);
        if (planned is not Outcome<VerifiedRegisteredPlaylistBatch>.Success { Value: var plan })
            return NativeBaselineFailure<VerifiedRegisteredPlaylistBatch, bool>(planned);
        var proof = WriteRegisteredPlaylistBatch(plan, receipt.Version, committed.Seal.Command.Approval.ReviewId, entries, receipt.OperationId);
        var pending = PendingRecords();
        if (receipt.Playlists.IsDefault || !receipt.Playlists.SequenceEqual(plan.Receipts) ||
            pending.FindById(proof["_id"]) is not { } stored || !stored.Equals(proof))
            return new Outcome<bool>.DependencyFailure("registered-native-playlist-batch-proof-changed", true);

        var current = database.GetCollection<BsonDocument>("sync_checkpoints").FindById($"{scope.LibraryId:N}/local-catalog")?["AppliedRevision"].AsInt64 ?? 0L;
        var mirrored = CatalogCheckpoint(scope.LibraryId)?["AppliedRevision"].AsInt64 ?? 0L;
        if (receipt.CatalogRevision <= Math.Max(plan.Baseline, mirrored) || receipt.CatalogRevision < current)
            return new Outcome<bool>.Conflict("registered-native-playlist-batch-revision-changed", Math.Max(current, mirrored));
        if (receipt.CatalogRevision > current)
            AdvanceLocalCatalogRevision(scope.LibraryId, receipt.CatalogRevision - 1);
        var applied = CommitRegisteredLocalPlaylists(plan.Authority, receipt.OperationId, plan.Changes, receipt.CatalogRevision);
        if (applied is not Outcome<long>.Success)
            return NativeBaselineFailure<long, bool>(applied);
        stored["State"] = "Finalized";
        return pending.Update(stored) ? new Outcome<bool>.Success(true)
            : new Outcome<bool>.DependencyFailure("registered-native-playlist-batch-finalization-unavailable", true);
    }

    private Outcome<VerifiedRegisteredPlaylistBatch> PlanRegisteredPlaylistBatch(LibraryBatchScope batch, Guid operation,
        ImmutableArray<LibraryBatchEntry> entries, CancellationToken token)
    {
        var authority = ReadRegisteredNativeEditAuthority(batch.LibraryId, batch.OriginInstanceId);
        if (batch.IsDirectPeer || authority is not Outcome<RegisteredNativeEditAuthority?>.Success { Value: { } owner })
            return RegisteredPlaylistDenied<VerifiedRegisteredPlaylistBatch>();
        var scope = RegisteredPlaylistScope(owner);
        var changes = new Dictionary<Guid, RegisteredNativePlaylistChange>();
        var receipts = ImmutableArray.CreateBuilder<LibraryBatchPublishedPlaylist>();
        var baseline = 0L;
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry.Change is not LibraryBatchChange.Playlist playlist)
                continue;
            if (playlist.RegisteredCatalog != scope || playlist.QueueSource is { ExpectedRevisionPinned: false } ||
                playlist.QueueSource is not null && playlist.BasePlaylist is null || playlist.BasePlaylist is null && playlist.DraftId == Guid.Empty)
                return RegisteredPlaylistDenied<VerifiedRegisteredPlaylistBatch>();
            var allocated = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(
                $"{RegisteredPlaylistNamespace(scope)}/batch/{operation:N}/{playlist.DraftId:N}")).AsSpan(0, 16), bigEndian: true);
            var prepared = PlanRegisteredLocalPlaylist(scope, playlist.BasePlaylist, playlist.Name, playlist.Entries, allocated);
            if (prepared is not Outcome<RegisteredNativePlaylistChange>.Success { Value: var edition })
                return NativeBaselineFailure<RegisteredNativePlaylistChange, VerifiedRegisteredPlaylistBatch>(prepared);
            var id = edition.Accepted.PlaylistId;
            if (changes.TryGetValue(id, out var latest) &&
                (latest.Accepted.Revision != edition.Accepted.Revision || latest.PreviousDigest != edition.PreviousDigest))
                return new Outcome<VerifiedRegisteredPlaylistBatch>.Conflict("stale-saved-playlist", latest.Accepted.Revision);
            changes[id] = edition;
            receipts.Add(new(entry.OperationId, new(id, edition.Accepted.Revision)));
            baseline = Math.Max(baseline, ReadLocalPlaylist(scope.LibraryId, id)?["SourceRevision"].AsInt64 ?? 0L);
        }
        return changes.Count == 0 ? RegisteredPlaylistDenied<VerifiedRegisteredPlaylistBatch>() :
            new Outcome<VerifiedRegisteredPlaylistBatch>.Success(new(owner, [.. changes.Values.OrderBy(edition => edition.Accepted.PlaylistId)],
                receipts.ToImmutable(), baseline));
    }

    private static BsonDocument WriteRegisteredPlaylistBatch(VerifiedRegisteredPlaylistBatch plan, LibraryBatchVersion batch, Guid review,
        ImmutableArray<LibraryBatchEntry> entries, Guid operation)
    {
        var scope = RegisteredPlaylistScope(plan.Authority);
        return new BsonDocument
        {
            ["_id"] = $"{RegisteredPlaylistNamespace(scope)}/batch/{operation:N}", ["LibraryId"] = scope.LibraryId,
            ["AgreementId"] = scope.AgreementId, ["OriginInstanceId"] = scope.OriginInstanceId, ["OperationId"] = operation,
            ["CommandType"] = RegisteredPlaylistBatch, ["State"] = "Prepared", ["RegisteredPlaylistScope"] = WriteRegisteredPlaylistScope(scope),
            ["Payload"] = new BsonDocument
            {
                ["Version"] = 1, ["BatchId"] = batch.BatchId, ["BatchRevision"] = batch.Revision, ["ReviewId"] = review,
                ["Digest"] = RegisteredPlaylistReviewDigest(entries), ["PreviousCatalogRevision"] = plan.Baseline,
                ["Editions"] = new BsonArray(plan.Changes.Select(change => new BsonDocument
                {
                    ["PlaylistId"] = change.Accepted.PlaylistId, ["Revision"] = change.Accepted.Revision,
                    ["AcceptedDigest"] = RegisteredNativePlaylistProtocol.Digest(change.Accepted),
                    ["PreviousDigest"] = change.PreviousDigest is { } previous ? new BsonValue(previous) : BsonValue.Null
                }))
            }
        };
    }

    private static string RegisteredPlaylistReviewDigest(ImmutableArray<LibraryBatchEntry> entries) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(entries)));

    private sealed record VerifiedRegisteredPlaylistBatch(RegisteredNativeEditAuthority Authority, RegisteredNativePlaylistChange[] Changes,
        ImmutableArray<LibraryBatchPublishedPlaylist> Receipts, long Baseline);
}
