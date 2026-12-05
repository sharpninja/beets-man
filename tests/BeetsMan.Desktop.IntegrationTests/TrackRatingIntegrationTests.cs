using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Tests;
using LiteDB;
using Xunit;
using static BeetsMan.Desktop.Tests.TrackRatingAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Runs the rating contract against the local catalog and durable batch state.</summary>
/// <remarks>2026-11-27: Bind TEST-LIBRARY-005 and FR-LIBRARY-003#ac-track-rating and ac-rating-batch to real LiteDB.</remarks>
public sealed class TrackRatingIntegrationTests
{
    /// <summary>Verifies exact stale, clear, and replay results after reopening the catalog.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task TrackRatingPersistsWithExactOperationReplay()
    {
        using var fixture = new RatingCatalog();
        var token = TestContext.Current.CancellationToken;
        var clearOperation = Guid.NewGuid();
        var clear = new SetTrackRating(Track, 14, null);
        TrackRatingState saved;
        using (var store = fixture.Open())
        {
            var routes = fixture.Compose(store);
            var set = Success(await routes.SendAsync(new SetTrackRating(Track, InitialRevision, 4), fixture.Command(), token));
            Assert.Equal(new TrackRatingState(Track, 4, 13), set);
            Assert.Equal("stale-track-rating", Assert.IsType<Outcome<TrackRatingState>.Conflict>(await routes.SendAsync(
                new SetTrackRating(Track, InitialRevision, 3), fixture.Command(), token)).Code);
            await SetFiveAsync(routes, token);
            var invalid = Assert.IsType<Outcome<TrackRatingState>.Invalid>(await routes.SendAsync(
                new SetTrackRating(Track, 14, 6), fixture.Command(), token));
            Assert.Equal("invalid-track-rating", Assert.Single(invalid.Issues).Code);
            Assert.Equal(5, Success(await routes.QueryAsync(new GetTrackRating(Track), fixture.Origin, token)).Rating);
            saved = Success(await routes.SendAsync(clear, fixture.Command(clearOperation), token));
            Assert.Equal(new TrackRatingState(Track, null, 15), saved);
        }
        using (var store = fixture.Open())
        {
            var routes = fixture.Compose(store);
            Assert.Equal(saved, Success(await routes.QueryAsync(new GetTrackRating(Track), fixture.Origin, token)));
            Assert.Equal(saved, Success(await routes.SendAsync(clear, fixture.Command(clearOperation), token)));
            Assert.Equal("operation-intent-mismatch", Assert.IsType<Outcome<TrackRatingState>.Conflict>(await routes.SendAsync(
                clear with { Rating = 1 }, fixture.Command(clearOperation), token)).Code);
        }
        Assert.Equal(fixture.Audio, await File.ReadAllBytesAsync(fixture.TrackPath, token));

        async Task SetFiveAsync(RequestDispatcher routes, CancellationToken ct) => Assert.Equal(new TrackRatingState(Track, 5, 14),
            Success(await routes.SendAsync(new SetTrackRating(Track, 13, 5), fixture.Command(), ct)));
    }

    /// <summary>Reuses the mock gate's checks for the approved local batch at the real storage boundary.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task TrackRatingBatch_MatchesContract()
    {
        using var fixture = new RatingCatalog();
        var token = TestContext.Current.CancellationToken;
        int? staged;
        int beforeApproval;
        int afterRevert;
        ObservedBatch observed;
        using (var store = fixture.Open())
        {
            var routes = fixture.Compose(store);
            Success(await routes.SendAsync(new SetLibraryBatchMode(true, 0), fixture.Command(), token));
            await StageAsync(routes, InitialRevision, 3);
            await StageAsync(routes, InitialRevision, 4);
            staged = await ReadAsync(routes);
            beforeApproval = await PendingPublicationAsync(store);
        }
        using (var store = fixture.Open())
        {
            var routes = fixture.Compose(store);
            var retained = await ReadAsync(routes);
            var review = Success(await routes.QueryAsync(new GetLibraryBatchReview(), fixture.Origin, token));
            var entries = review.Entries.Select(entry =>
            {
                var rating = Assert.IsType<LibraryBatchChange.TrackRating>(entry.Change);
                return new Reviewed(rating.TrackId, rating.ExpectedRevision, rating.Before, rating.Rating);
            }).ToArray();
            var cancel = await ReadAsync(routes);
            Success(await routes.SendAsync(new RevertLibraryBatch(review.Version), fixture.Command(), token));
            var reverted = await ReadAsync(routes);
            afterRevert = await PendingPublicationAsync(store);
            await StageAsync(routes, InitialRevision, 3);
            await StageAsync(routes, InitialRevision, 4);
            var published = await ApproveAsync(routes);
            Assert.Equal(13, published.CatalogRevision);
            observed = new(retained, entries, cancel, reverted, await ReadAsync(routes));
        }
        int? reopened;
        bool enabled;
        using (var store = fixture.Open())
        {
            var routes = fixture.Compose(store);
            reopened = await ReadAsync(routes);
            await StageAsync(routes, 13, null);
            var page = Success(await fixture.Catalog(store).HandleAsync(new BrowseCatalog(CatalogCategory.Tracks, new(), new(CatalogSortKey.Rating)),
                fixture.Origin, token));
            Assert.Null(Assert.Single(page.Rows).Rating);
            Assert.Equal(14, (await ApproveAsync(routes)).CatalogRevision);
            enabled = Success(await routes.QueryAsync(new GetLibraryBatchMode(), fixture.Origin, token)) is { IsEnabled: true, ChangeCount: 0 };
        }
        using var finalStore = fixture.Open();
        var finalAudio = await File.ReadAllBytesAsync(fixture.TrackPath, token);
        VerifyBatch(new(false, staged, observed.Retained, observed.Entries, null, observed.Canceled, observed.Reverted, null, observed.Published,
            null, null, reopened, await ReadAsync(fixture.Compose(finalStore)), enabled,
            fixture.Audio.SequenceEqual(finalAudio)));
        TrackRatingMockTests.VerifyBatchPublication(false, new(beforeApproval, afterRevert,
            await PendingPublicationAsync(finalStore), []));

        async Task<int> PendingPublicationAsync(LiteDbDesktopPlaylistStore store) => Success(await store.ReadReplicaAsync(
            fixture.Scope.LibraryId, fixture.Scope.OriginInstanceId, token)).PendingEdits.Length;

        async Task<int?> ReadAsync(RequestDispatcher routes) =>
            Success(await routes.QueryAsync(new GetTrackRating(Track), fixture.Origin, token)).Rating;

        async Task StageAsync(RequestDispatcher routes, long revision, int? rating)
        {
            var result = Success(await routes.SendAsync(new SetTrackRating(Track, revision, rating), fixture.Command(), token));
            Assert.Equal(rating, result.Rating);
            Assert.NotNull(result.Stage);
        }

        async Task<LibraryBatchCommitReceipt> ApproveAsync(RequestDispatcher routes)
        {
            var review = Success(await routes.QueryAsync(new GetLibraryBatchReview(), fixture.Origin, token));
            return Success(await routes.SendAsync(new CommitLibraryBatch(new(review.Version, review.ReviewId!.Value)), fixture.Command(), token));
        }
    }

    private static T Success<T>(Outcome<T> outcome) => Assert.IsType<Outcome<T>.Success>(outcome).Value;

    private sealed record ObservedBatch(int? Retained, Reviewed[] Entries, int? Canceled, int? Reverted, int? Published);

    /// <summary>Seeds a preexisting catalog track and uses a separate database instance across restarts.</summary>
    internal sealed class RatingCatalog : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("beets-track-rating-");
        private string Db => Path.Combine(root.FullName, "catalog.db");
        internal readonly LibraryBatchScope Scope = new(Guid.NewGuid(), Guid.NewGuid());
        internal RequestContext Origin => new(Guid.NewGuid(), Scope.OriginInstanceId);
        internal string TrackPath => Path.Combine(root.FullName, "Harbor Lights.flac");
        internal byte[] Audio { get; } = [18, 25, 37];

        internal RatingCatalog(int? initialRating = 2)
        {
            File.WriteAllBytes(TrackPath, Audio);
            using (LiteDbDesktopPlaylistStore.Open(Db, allowCreate: true)) { }
            using var database = new LiteDatabase(Db);
            database.GetCollection<BsonDocument>("catalog_tracks").Insert(new BsonDocument
            {
                ["_id"] = Track, ["LibraryId"] = Scope.LibraryId, ["SourceRevision"] = InitialRevision, ["Title"] = "Harbor Lights",
                ["Rating"] = initialRating is { } rating ? new BsonValue(rating) : BsonValue.Null, ["RelativePath"] = "Harbor Lights.flac"
            });
            database.GetCollection<BsonDocument>("sync_checkpoints").Insert(new BsonDocument
            {
                ["_id"] = $"{Scope.LibraryId:N}/local-catalog", ["LibraryId"] = Scope.LibraryId, ["AppliedRevision"] = InitialRevision
            });
        }

        internal RequestDispatcher Compose(LiteDbDesktopPlaylistStore store, ITrackRatingWriter? connectedWriter = null)
        {
            var batch = new LibraryBatchHandlers(Scope, store, new StandaloneLibraryBatchPublisher(store));
            var catalog = Catalog(store);
            var routes = batch.Register(new RequestDispatcher.Builder()).RegisterQuery<BrowseCatalog, CatalogPage>(catalog)
                .RegisterQuery<OpenMusicGrid, MusicGridResult>(catalog)
                .RegisterQuery<ReadMusicGridRange, MusicGridRange>(catalog)
                .RegisterQuery<ResolveMusicGridSelection, MusicGridSelection>(catalog);
            new TrackRatingHandlers(Scope, store, connectedWriter ?? store, batch, connectedWriter as ITrackRatingReader).Register(routes);
            return routes.Build();
        }

        /// <summary>Creates a saved playlist with the same track at two distinct occurrence IDs.</summary>
        internal Guid SeedRepeatedPlaylist(Guid? secondTrackId = null, int? secondRating = null, long secondRevision = InitialRevision)
        {
            var playlist = Guid.NewGuid();
            var night = secondTrackId ?? Guid.NewGuid();
            using var database = new LiteDatabase(Db);
            database.GetCollection<BsonDocument>("catalog_tracks").Insert(new BsonDocument
            {
                ["_id"] = night, ["LibraryId"] = Scope.LibraryId, ["SourceRevision"] = secondRevision, ["Title"] = "Night Crossing",
                ["Rating"] = secondRating is { } rating ? new BsonValue(rating) : BsonValue.Null,
                ["RelativePath"] = "Night Crossing.flac"
            });
            database.GetCollection<BsonDocument>("catalog_playlists").Insert(new BsonDocument
            {
                ["_id"] = playlist, ["LibraryId"] = Scope.LibraryId, ["PlaylistRevision"] = 1L, ["Name"] = "Repeated tracks",
                ["Entries"] = new BsonArray(Occurrences.Select((occurrence, index) => new BsonDocument
                    { ["EntryId"] = occurrence, ["TrackId"] = index == 1 ? night : Track }))
            });
            return playlist;
        }

        internal CommandContext Command(Guid? operation = null) => new(Origin, operation ?? Guid.NewGuid());
        internal LiteDbCatalogReader Catalog(LiteDbDesktopPlaylistStore store) => new(store, Scope.LibraryId, root.FullName, () => false, batchScope: Scope);
        internal LiteDbDesktopPlaylistStore Open() => LiteDbDesktopPlaylistStore.Open(Db, allowCreate: false);
        public void Dispose() => root.Delete(recursive: true);
    }
}
