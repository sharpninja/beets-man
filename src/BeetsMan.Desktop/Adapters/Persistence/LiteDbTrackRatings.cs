using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Persists scoped track ratings and their local operation receipts on the existing desktop database lane.</summary>
/// <remarks>2026-11-27: Implement standalone rating and private batch projection for FR-LIBRARY-003#ac-track-rating and ac-rating-batch.</remarks>
/// <remarks>2026-11-29: Append committed local ratings to direct-peer history on the same transaction for FR-PEERSYNC-001#ac-committed-records.</remarks>
public sealed partial class LiteDbDesktopPlaylistStore : ITrackRatingReader, ITrackRatingWriter
{
    private const string RatingBatchPublish = "PublishTrackRatingBatch";
    private const string RatingBatchWithdraw = "WithdrawTrackRatingBatch";

    /// <inheritdoc />
    Task<Outcome<TrackRatingState>> ITrackRatingReader.ReadRatingAsync(LibraryBatchScope scope, Guid trackId, CancellationToken token) =>
        ReadAsync<TrackRatingState>(_ => WithBatchRepository<Outcome<TrackRatingState>>(repository =>
        {
            var mode = repository.Read(scope);
            var entries = mode.BatchId is { } batch ? repository.ReadEntries(scope, batch) : [];
            if (ReadRatingTrack(scope.LibraryId, trackId) is not { } track ||
                !new LocalMaintenanceCatalog(scope.OriginInstanceId, mode.Revision, entries).Includes(trackId))
                return MissingRating<TrackRatingState>();
            var latest = entries.LastOrDefault(entry => entry.Change is LibraryBatchChange.TrackRating rating && rating.TrackId == trackId);
            return latest?.Change is LibraryBatchChange.TrackRating staged
                ? new Outcome<TrackRatingState>.Success(new(trackId, staged.Rating, track["SourceRevision"].AsInt64,
                    repository.FindStage(scope, latest.OperationId)?.Receipt))
                : new Outcome<TrackRatingState>.Success(new(trackId, RatingValue(track), track["SourceRevision"].AsInt64));
        }), token);

    /// <inheritdoc />
    Task<Outcome<TrackRatingState>> ITrackRatingWriter.WriteRatingAsync(LibraryBatchScope scope, SetTrackRating edit, Guid operation, CancellationToken token) =>
        OnLaneAsync(() => Transact<TrackRatingState>(() =>
        {
            var operations = database.GetCollection<BsonDocument>("pending_operations");
            var operationKey = OperationId(new(scope.OriginInstanceId, operation));
            var intent = JsonSerializer.Serialize(edit);
            if (operations.FindById(operationKey) is { } prior)
                return ReadRatingReceipt<TrackRatingState>(prior, scope, nameof(SetTrackRating), intent);
            if (ReadRatingTrack(scope.LibraryId, edit.TrackId) is not { } track)
                return MissingRating<TrackRatingState>();
            var trackRevision = track["SourceRevision"].AsInt64;
            if (trackRevision != edit.ExpectedTrackRevision)
                return new Outcome<TrackRatingState>.Conflict("stale-track-rating", trackRevision);
            var revision = AdvanceLocalCatalogRevision(scope.LibraryId, trackRevision);
            SaveRating(track, edit.Rating, revision);
            if (RecordDirectTrackCommit<TrackRatingState>(scope.LibraryId, operation, track) is { } directFailure)
                return directFailure;
            var accepted = new TrackRatingState(edit.TrackId, edit.Rating, revision);
            SaveRatingReceipt(operations, scope, operation, nameof(SetTrackRating), intent, accepted);
            return new Outcome<TrackRatingState>.Success(accepted);
        }, token), token);

    /// <summary>Publishes the exact approved standalone library batch and its receipt in a local transaction.</summary>
    /// <remarks>2026-11-27: Publish the final rating per track for FR-LIBRARY-003#ac-rating-batch and TEST-LIBRARY-005.</remarks>
    /// <remarks>2026-11-30: Publish the final playlist and favorite versions alongside ratings for FR-PEERSYNC-001#ac-committed-records.</remarks>
    internal Task<Outcome<LibraryBatchCommitReceipt>> PublishStandaloneBatchAsync(LibraryBatchScope scope, LibraryBatchReview review, Guid operation,
        CancellationToken token) => OnLaneAsync(() => Transact(() => PublishStandaloneBatch(scope, review, operation, token), token), token);

    /// <summary>Applies the verified ordinary subset on the enclosing desktop storage transaction.</summary>
    /// <remarks>2026-12-13: FR-LIBRARY-002#ac-batch-commit shares atomic storage with native release for a mixed review.</remarks>
    private Outcome<LibraryBatchCommitReceipt> PublishStandaloneBatch(LibraryBatchScope scope, LibraryBatchReview review, Guid operation,
        CancellationToken token)
    {
        var operations = database.GetCollection<BsonDocument>("pending_operations");
        var operationKey = OperationId(new(scope.OriginInstanceId, operation));
        var intent = JsonSerializer.Serialize(review);
        if (operations.FindById(operationKey) is { } prior)
            return ReadRatingReceipt<LibraryBatchCommitReceipt>(prior, scope, RatingBatchPublish, intent);
        if (!MatchesRatingApproval(scope, review.Version, review.ReviewId, operation))
            return new Outcome<LibraryBatchCommitReceipt>.Conflict("stale-library-batch-review", null);

        var ratings = new Dictionary<Guid, (BsonDocument Track, int? Rating)>();
        var favorites = new Dictionary<Guid, FavoriteState>();
        var playlists = new Dictionary<(bool Backed, Guid Id), StandalonePlaylistWrite>();
        var playlistReceipts = new List<LibraryBatchPublishedPlaylist>();
        var listener = new LibraryRecordScope(scope.LibraryId, scope.OriginInstanceId);
        var baseline = 0L;
        foreach (var entry in review.Entries)
        {
            token.ThrowIfCancellationRequested();
            switch (entry.Change)
            {
                case LibraryBatchChange.TrackRating rating:
                    if (!ratings.TryGetValue(rating.TrackId, out var current))
                    {
                        if (ReadRatingTrack(scope.LibraryId, rating.TrackId) is not { } track)
                            return MissingRating<LibraryBatchCommitReceipt>();
                        current = (track, RatingValue(track));
                    }
                    var actual = current.Track["SourceRevision"].AsInt64;
                    if (actual != rating.ExpectedRevision || current.Rating != rating.Before)
                        return new Outcome<LibraryBatchCommitReceipt>.Conflict("stale-track-rating", actual);
                    baseline = Math.Max(baseline, actual);
                    ratings[rating.TrackId] = (current.Track, rating.Rating);
                    break;
                case LibraryBatchChange.Favorite favorite:
                    if (!favorites.TryGetValue(favorite.TrackId, out var confirmed))
                        confirmed = ReadEffectiveFavorite(listener, favorite.TrackId);
                    if (confirmed.PendingSync || confirmed.Revision != favorite.ExpectedRevision || confirmed.IsFavorite != favorite.Before)
                        return new Outcome<LibraryBatchCommitReceipt>.Conflict("stale-local-favorite", confirmed.Revision);
                    baseline = Math.Max(baseline, confirmed.Revision);
                    favorites[favorite.TrackId] = confirmed with { IsFavorite = favorite.IsFavorite };
                    break;
                case LibraryBatchChange.Playlist playlist:
                    if (!ValidLocalPlaylist(playlist.Name, playlist.Entries))
                        return new Outcome<LibraryBatchCommitReceipt>.Invalid([new("invalid-playlist-save")]);
                    var key = (playlist.BasePlaylist is not null, playlist.BasePlaylist?.PlaylistId ?? playlist.DraftId);
                    if (!playlists.TryGetValue(key, out var publication))
                    {
                        var saved = playlist.BasePlaylist is { } backing ? ReadLocalPlaylist(scope.LibraryId, backing.PlaylistId) : null;
                        var savedRevision = saved?["PlaylistRevision"].AsInt64;
                        if (savedRevision != playlist.BasePlaylist?.Revision)
                            return new Outcome<LibraryBatchCommitReceipt>.Conflict("stale-saved-playlist", savedRevision);
                        baseline = Math.Max(baseline, saved?["SourceRevision"].AsInt64 ?? 0);
                        publication = new(new(playlist.BasePlaylist?.PlaylistId ?? Guid.NewGuid(), checked((savedRevision ?? 0) + 1)), playlist);
                    }
                    else if (publication.Change.BasePlaylist != playlist.BasePlaylist)
                        return new Outcome<LibraryBatchCommitReceipt>.Conflict("stale-saved-playlist", publication.Change.BasePlaylist?.Revision);
                    playlists[key] = publication with { Change = playlist };
                    playlistReceipts.Add(new(entry.OperationId, publication.Version));
                    break;
                default:
                    return new Outcome<LibraryBatchCommitReceipt>.Invalid([new("standalone-batch-change-unavailable")]);
            }
        }
        var revision = AdvanceLocalCatalogRevision(scope.LibraryId, baseline);
        foreach (var write in ratings.Values.OrderBy(write => write.Track["_id"].AsGuid))
        {
            SaveRating(write.Track, write.Rating, revision);
            if (RecordDirectTrackCommit<LibraryBatchCommitReceipt>(scope.LibraryId, operation, write.Track) is { } directFailure)
                return directFailure;
        }
        foreach (var playlist in playlists.Values.OrderBy(item => item.Version.PlaylistId))
        {
            if (WriteLocalPlaylist<LibraryBatchCommitReceipt>(scope.LibraryId, operation, revision, playlist.Version,
                playlist.Change.Name, playlist.Change.Entries) is { } failure)
                return failure;
        }
        foreach (var favorite in favorites.Values.OrderBy(item => item.TrackId))
        {
            var id = LibraryRecordIdentity.Favorite(scope.LibraryId, favorite.TrackId);
            var change = FavoriteProjection(id, favorite.TrackId, favorite.IsFavorite);
            if (!ApplyCatalogChange(scope.LibraryId, revision, change))
                return new Outcome<LibraryBatchCommitReceipt>.Conflict("library-record-projection-mismatch", null);
            if (RecordDirectCatalogCommit<LibraryBatchCommitReceipt>(scope.LibraryId, operation, change) is { } failure)
                return failure;
        }
        var accepted = new LibraryBatchCommitReceipt(scope.LibraryId, review.Version, operation, revision,
            playlistReceipts.Count == 0 ? default : [.. playlistReceipts]);
        SaveRatingReceipt(operations, scope, operation, RatingBatchPublish, intent, accepted);
        return new Outcome<LibraryBatchCommitReceipt>.Success(accepted);
    }

    /// <summary>Fences a sealed standalone approval before clearing its private stages.</summary>
    /// <remarks>2026-11-27: Coordinate local approval and revert for FR-LIBRARY-003#ac-rating-batch and FR-LIBRARY-002#ac-batch-revert.</remarks>
    internal Task<Outcome<LibraryBatchWithdrawalReceipt>> WithdrawRatingBatchAsync(LibraryBatchScope scope, LibraryBatchApproval approval, Guid operation,
        CancellationToken token) => OnLaneAsync(() => Transact<LibraryBatchWithdrawalReceipt>(() =>
    {
        var operations = database.GetCollection<BsonDocument>("pending_operations");
        var operationKey = OperationId(new(scope.OriginInstanceId, operation));
        var intent = JsonSerializer.Serialize(approval);
        if (operations.FindById(operationKey) is { } prior)
            return ReadRatingReceipt<LibraryBatchWithdrawalReceipt>(prior, scope, RatingBatchWithdraw, intent);
        if (!MatchesRatingApproval(scope, approval.Version, approval.ReviewId, operation))
            return new Outcome<LibraryBatchWithdrawalReceipt>.Conflict("stale-library-batch-review", null);
        var accepted = new LibraryBatchWithdrawalReceipt(scope, approval, operation);
        SaveRatingReceipt(operations, scope, operation, RatingBatchWithdraw, intent, accepted);
        return new Outcome<LibraryBatchWithdrawalReceipt>.Success(accepted);
    }, token), token);

    private bool MatchesRatingApproval(LibraryBatchScope scope, LibraryBatchVersion version, Guid? review, Guid operation) =>
        WithBatchRepository(repository => repository.Read(scope).Seal is { } seal && seal.OperationId == operation &&
            seal.Command.Approval.Version == version && seal.Command.Approval.ReviewId == review);

    private BsonDocument? ReadRatingTrack(Guid library, Guid track) =>
        database.GetCollection<BsonDocument>("catalog_tracks").FindById(track) is { } row &&
        row["LibraryId"].IsGuid && row["LibraryId"].AsGuid == library && row["SourceRevision"].IsNumber && row["SourceRevision"].AsInt64 > 0
            ? row : null;

    private static int? RatingValue(BsonDocument row) => row["Rating"].IsNumber ? row["Rating"].AsInt32 : null;

    private void SaveRating(BsonDocument track, int? rating, long revision)
    {
        track["Rating"] = rating is { } stars ? new BsonValue(stars) : BsonValue.Null;
        track["SourceRevision"] = revision;
        database.GetCollection<BsonDocument>("catalog_tracks").Update(track);
    }

    /// <summary>Advances the standalone catalog revision beyond all local and previously mirrored revisions.</summary>
    /// <remarks>2026-11-30: Share local ordering between approved record kinds for FR-PEERSYNC-001#ac-committed-records.</remarks>
    private long AdvanceLocalCatalogRevision(Guid library, long baseline)
    {
        var checkpoints = database.GetCollection<BsonDocument>("sync_checkpoints");
        var key = $"{library:N}/local-catalog";
        var checkpoint = checkpoints.FindById(key);
        var mirrored = CatalogCheckpoint(library)?["AppliedRevision"].AsInt64 ?? 0;
        var revision = checked(Math.Max(Math.Max(baseline, mirrored), checkpoint?["AppliedRevision"].AsInt64 ?? 0) + 1);
        checkpoints.Upsert(new BsonDocument { ["_id"] = key, ["LibraryId"] = library, ["AppliedRevision"] = revision });
        return revision;
    }

    /// <summary>Pairs the final reviewed playlist body with the version returned for every stage targeting it.</summary>
    /// <remarks>2026-11-30: Keep repeat stages of one playlist in one final version for FR-LIBRARY-002#ac-batch-commit.</remarks>
    private sealed record StandalonePlaylistWrite(PlaylistVersion Version, LibraryBatchChange.Playlist Change);

    private static Outcome<T> ReadRatingReceipt<T>(BsonDocument row, LibraryBatchScope scope, string command, string intent) where T : class =>
        row["LibraryId"].IsGuid && row["LibraryId"].AsGuid == scope.LibraryId && row["CommandType"].AsString == command &&
        row["RatingIntent"].AsString == intent && row["RatingReceipt"].IsString &&
        JsonSerializer.Deserialize<T>(row["RatingReceipt"].AsString) is { } accepted
            ? new Outcome<T>.Success(accepted) : new Outcome<T>.Conflict("operation-intent-mismatch", null);

    private static void SaveRatingReceipt<T>(ILiteCollection<BsonDocument> operations, LibraryBatchScope scope, Guid operation,
        string command, string intent, T result) => operations.Insert(new BsonDocument
    {
        ["_id"] = OperationId(new(scope.OriginInstanceId, operation)), ["LibraryId"] = scope.LibraryId,
        ["OriginInstanceId"] = scope.OriginInstanceId, ["OperationId"] = operation, ["CommandType"] = command,
        ["State"] = "Completed", ["RatingIntent"] = intent, ["RatingReceipt"] = JsonSerializer.Serialize(result)
    });

    private static Outcome<T> MissingRating<T>() => new Outcome<T>.Invalid([new("library-track-unavailable")]);
}

/// <summary>Publishes an approved standalone library batch through the existing review lifecycle.</summary>
/// <remarks>2026-11-27: Route FR-LIBRARY-003#ac-rating-batch to the local catalog for TEST-LIBRARY-005.</remarks>
/// <remarks>2026-11-30: Add standalone playlist and favorite batches for FR-PEERSYNC-001#ac-committed-records.</remarks>
internal sealed class StandaloneLibraryBatchPublisher(LiteDbDesktopPlaylistStore store) : IApprovedStandaloneBatchPublisher, IApprovedLibraryBatchWithdrawal
{
    /// <inheritdoc />
    public bool Owns(LibraryBatchReview ordinary) => ordinary.Entries.All(entry => entry.Change is
        LibraryBatchChange.TrackRating { Native: null } or LibraryBatchChange.Favorite { RegisteredNative: null } or
        LibraryBatchChange.Playlist { RegisteredCatalog: null });

    /// <inheritdoc />
    public Task<Outcome<LibraryBatchCommitReceipt>> PublishAsync(LibraryBatchScope scope, LibraryBatchReview approved, Guid operationId,
        CancellationToken token) => approved.Entries.Any(entry => entry.Change is LibraryBatchChange.TrackRating or LibraryBatchChange.Playlist or LibraryBatchChange.Favorite)
            ? store.PublishStandaloneBatchAsync(scope, approved, operationId, token)
            : Task.FromResult<Outcome<LibraryBatchCommitReceipt>>(new Outcome<LibraryBatchCommitReceipt>.DependencyFailure("library-host-unconfigured", true));

    /// <inheritdoc />
    public Task<Outcome<LibraryBatchWithdrawalReceipt>> WithdrawAsync(LibraryBatchScope scope, LibraryBatchApproval approval, Guid operationId,
        CancellationToken token) => store.WithdrawRatingBatchAsync(scope, approval, operationId, token);
}
