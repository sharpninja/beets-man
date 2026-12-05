using System.Net;
using BeetsMan.Desktop.Tests;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Adapters.Persistence;
using BeetsMan.Host.Api;
using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Host.Tests;
using LiteDB;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BeetsMan.Host.IntegrationTests;

/// <summary>Observes ratings at the real authenticated host and a separate registered catalog recipient.</summary>
/// <remarks>2026-11-27: Bind FR-LIBRARY-003#ac-track-rating and ac-rating-batch and TEST-LIBRARY-005 through HTTPS and LiteDB.</remarks>
public sealed class TrackRatingHttpsTests
{
    /// <summary>Verifies nullable direct writes and one publication revision for a private ordered batch.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Integration")]
    public async Task OnlyCommittedRatingsReachThePeerFeed(bool clearInReviewedBatch)
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-host-ratings-");
        try
        {
            var library = Guid.NewGuid();
            var origin = Guid.NewGuid();
            var peer = Guid.NewGuid();
            var track = TrackRatingAssertions.Track;
            var hostPath = Path.Combine(root.FullName, "host.db");
            var desktopPath = Path.Combine(root.FullName, "desktop.db");
            var audioPath = Path.Combine(root.FullName, "Harbor Lights.flac");
            byte[] audio = [5, 17, 84];
            await File.WriteAllBytesAsync(audioPath, audio, token);
            using (LiteDbHostPlaylistStore.Open(hostPath, true)) { }
            using (LiteDbDesktopPlaylistStore.Open(desktopPath, true)) { }
            using (var db = new LiteDatabase(hostPath))
            {
                foreach (var instance in new[] { origin, peer })
                    db.GetCollection<BsonDocument>("registered_instances").Insert(new BsonDocument
                        { ["_id"] = instance, ["LibraryId"] = library, ["Role"] = "Desktop", ["Status"] = "Active" });
                db.GetCollection<BsonDocument>("catalog_tracks").Insert(new BsonDocument
                    { ["_id"] = track, ["LibraryId"] = library, ["Title"] = "Harbor Lights", ["Rating"] = 2,
                        ["RelativePath"] = "Harbor Lights.flac", ["Revision"] = 12L });
                db.GetCollection<BsonDocument>("revision_heads").Insert(new BsonDocument
                    { ["_id"] = library, ["CurrentRevision"] = 12L, ["MinRetainedRevision"] = 12L });
            }
            using (var db = new LiteDatabase(desktopPath))
            {
                db.GetCollection<BsonDocument>("catalog_tracks").Insert(new BsonDocument
                    { ["_id"] = track, ["LibraryId"] = library, ["Title"] = "Harbor Lights", ["Rating"] = 2,
                        ["RelativePath"] = "Harbor Lights.flac", ["SourceRevision"] = 12L });
                db.GetCollection<BsonDocument>("sync_checkpoints").Insert(new BsonDocument
                    { ["_id"] = $"{library:N}/catalog", ["LibraryId"] = library, ["AppliedRevision"] = 12L, ["OriginInstanceId"] = origin });
            }
            using var catalog = LiteDbHostPlaylistStore.Open(hostPath, false);
            using var local = LiteDbDesktopPlaylistStore.Open(desktopPath, false);
            using var certificate = LoopbackHttpsFixture.CreateCertificate();
            var credentials = new RatingCredentials(library, origin, peer);
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, endpoint => endpoint.UseHttps(certificate)));
            builder.Services.AddSingleton<IHostAccessTokenVerifier>(credentials);
            builder.Services.AddSingleton(new HostTrackRatings(catalog));
            builder.Services.AddSingleton(new HostApprovedLibraryBatches(catalog));
            builder.Services.AddSingleton(new HostApprovedBatchImportReviews(catalog));
            builder.Services.AddSingleton(new HostApprovedBatchImports(catalog,
                _ => throw new InvalidOperationException("A rating must not stage an audio import.")));
            await using var app = builder.Build();
            app.MapTrackRatings();
            app.MapApprovedLibraryBatches();
            await app.StartAsync(token);
            var address = new Uri(app.Urls.Single());
            using var client = new HttpClient(LoopbackHttpsFixture.CreateClientHandler(certificate));
            var transport = new HttpTrackRatingWriter(client, address, library, credentials);
            var publisher = new HttpApprovedLibraryBatchPublisher(client, address, library, credentials);
            var publication = new PublicationObserver(publisher);
            var scope = new LibraryBatchScope(library, origin);
            var peerScope = new LibraryBatchScope(library, peer);
            var batch = new LibraryBatchHandlers(scope, local, publication);
            var routes = batch.Register(new RequestDispatcher.Builder());
            new TrackRatingHandlers(scope, local, transport, batch, transport).Register(routes);
            var dispatch = routes.Build();
            var caller = new AuthenticatedHostInstance(library, peer);
            var feed = (IHostCatalogReplication)catalog;
            RequestContext Request() => new(Guid.NewGuid(), origin);
            CommandContext Command() => new(Request(), Guid.NewGuid());

            var active = Success(await dispatch.SendAsync(new SetLibraryBatchMode(true, 0), Command(), token));
            var stage = new SetTrackRating(track, 12, 3);
            var staged = Success(await dispatch.SendAsync(stage, Command(), token));
            Assert.NotNull(staged.Stage);
            Assert.Equal(3, Success(await dispatch.QueryAsync(new GetTrackRating(track), Request(), token)).Rating);
            Assert.Equal(2, Success(await transport.ReadRatingAsync(peerScope, track, token)).Rating);
            var empty = Assert.IsType<HostOutcome<CatalogFeedPage>.Success>(await feed.ReadCatalogChangesAsync(library, caller, 12, null, 10, token)).Value;
            Assert.Empty(empty.Revisions);
            var beforeApproval = publication.Attempts;

            var review = Success(await dispatch.QueryAsync(new GetLibraryBatchReview(), Request(), token));
            Assert.IsType<LibraryBatchChange.TrackRating>(Assert.Single(review.Entries).Change);
            var reverted = Success(await dispatch.SendAsync(new RevertLibraryBatch(review.Version), Command(), token));
            Assert.NotEqual(active.BatchId, reverted.BatchId);
            Assert.Equal(2, Success(await dispatch.QueryAsync(new GetTrackRating(track), Request(), token)).Rating);
            Assert.Equal(2, Success(await transport.ReadRatingAsync(peerScope, track, token)).Rating);
            var afterRevert = publication.Attempts;

            Success(await dispatch.SendAsync(stage, Command(), token));
            Success(await dispatch.SendAsync(stage with { Rating = 4 }, Command(), token));
            review = Success(await dispatch.QueryAsync(new GetLibraryBatchReview(), Request(), token));
            Assert.Equal(new LibraryBatchChange.TrackRating(track, 12, 3, 4), review.Entries[1].Change);
            var approve = new CommitLibraryBatch(new(review.Version, review.ReviewId!.Value), KeepModeEnabled: clearInReviewedBatch);
            var approved = Command();
            var committed = Success(await dispatch.SendAsync(approve, approved, token));
            Assert.Equal(13, committed.CatalogRevision);
            var afterApproval = publication.Attempts;
            var replayed = Success(await dispatch.SendAsync(approve, approved, token));
            Assert.Equal((committed.LibraryId, committed.Version, committed.OperationId, committed.CatalogRevision),
                (replayed.LibraryId, replayed.Version, replayed.OperationId, replayed.CatalogRevision));
            Assert.Equal(committed.Playlists.AsEnumerable(), replayed.Playlists.AsEnumerable());
            var peerRating = await VerifyPeerRevision(12, approved.OperationId);
            Assert.Equal(4, peerRating);

            if (clearInReviewedBatch)
            {
                var originPage = Assert.IsType<HostOutcome<CatalogFeedPage>.Success>(await feed.ReadCatalogChangesAsync(library,
                    new AuthenticatedHostInstance(library, origin), 12, null, 10, token)).Value;
                Assert.Equal(13, Success(await local.ApplyCatalogPageAsync(originPage, token)).Cursor);
                var clearStage = Success(await dispatch.SendAsync(new SetTrackRating(track, 13, null), Command(), token));
                Assert.NotNull(clearStage.Stage);
                Assert.Null(Success(await dispatch.QueryAsync(new GetTrackRating(track), Request(), token)).Rating);
                Assert.Equal(peerRating, Success(await transport.ReadRatingAsync(peerScope, track, token)).Rating);
                review = Success(await dispatch.QueryAsync(new GetLibraryBatchReview(), Request(), token));
                var clearedBatch = Command();
                var committedClear = Success(await dispatch.SendAsync(new CommitLibraryBatch(
                    new(review.Version, review.ReviewId!.Value), KeepModeEnabled: false), clearedBatch, token));
                var peerClear = await VerifyPeerRevision(13, clearedBatch.OperationId);
                Assert.Equal(2, publication.Attempts);
                TrackRatingMockTests.VerifyBatchPublication(true, new(beforeApproval, afterRevert, afterApproval,
                [
                    new(track, peerRating, committed.CatalogRevision),
                    new(track, peerClear, committedClear.CatalogRevision)
                ]));
                Assert.Equal(audio, await File.ReadAllBytesAsync(audioPath, token));
                return;
            }

            var clear = new SetTrackRating(track, 13, null);
            var clearAttempt = Command();
            var cleared = Success(await dispatch.SendAsync(clear, clearAttempt, token));
            Assert.Equal(new TrackRatingState(track, null, 14), cleared);
            Assert.Equal(cleared, Success(await dispatch.SendAsync(clear, clearAttempt, token)));
            Assert.Equal("operation-intent-mismatch", Assert.IsType<Outcome<TrackRatingState>.Conflict>(
                await dispatch.SendAsync(clear with { Rating = 3 }, clearAttempt, token)).Code);
            Assert.Equal("stale-track-rating", Assert.IsType<Outcome<TrackRatingState>.Conflict>(
                await dispatch.SendAsync(clear with { Rating = 3 }, Command(), token)).Code);
            Assert.Null(await VerifyPeerRevision(13, clearAttempt.OperationId));
            Assert.Null(Success(await transport.ReadRatingAsync(peerScope, track, token)).Rating);
            Assert.Equal(audio, await File.ReadAllBytesAsync(audioPath, token));

            async Task<int?> VerifyPeerRevision(long after, Guid operation)
            {
                var changes = Assert.IsType<HostOutcome<CatalogFeedPage>.Success>(
                    await feed.ReadCatalogChangesAsync(library, caller, after, null, 10, token)).Value;
                var revision = Assert.Single(changes.Revisions);
                Assert.Equal((after + 1, origin, operation), (revision.Revision, revision.OriginInstanceId, revision.OperationId));
                var change = Assert.Single(revision.Changes);
                Assert.Equal(track, change.RecordId);
                return Assert.IsType<ReplicaTrack>(change.Entity).Rating;
            }
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed class PublicationObserver(HttpApprovedLibraryBatchPublisher publisher) :
        IApprovedLibraryBatchPublisher, IApprovedLibraryBatchWithdrawal
    {
        internal int Attempts { get; private set; }

        public Task<Outcome<LibraryBatchCommitReceipt>> PublishAsync(LibraryBatchScope scope, LibraryBatchReview approved,
            Guid operationId, CancellationToken token)
        {
            Attempts++;
            return publisher.PublishAsync(scope, approved, operationId, token);
        }

        public Task<Outcome<LibraryBatchWithdrawalReceipt>> WithdrawAsync(LibraryBatchScope scope, LibraryBatchApproval approval,
            Guid operationId, CancellationToken token) => publisher.WithdrawAsync(scope, approval, operationId, token);
    }

    private static T Success<T>(Outcome<T> result) => Assert.IsType<Outcome<T>.Success>(result).Value;

    /// <summary>Issues two independently authenticated fixture credentials for TEST-LIBRARY-005.</summary>
    private sealed class RatingCredentials(Guid library, Guid origin, Guid peer) : IRegisteredHostTokenProvider, IHostAccessTokenVerifier
    {
        public ValueTask<string?> GetTokenAsync(Guid libraryId, Guid instanceId, CancellationToken token) =>
            ValueTask.FromResult(libraryId == library && (instanceId == origin || instanceId == peer) ? instanceId.ToString("N") : null);

        public ValueTask<AuthenticatedHostInstance?> VerifyAsync(string bearerToken, CancellationToken token) =>
            ValueTask.FromResult(Guid.TryParseExact(bearerToken, "N", out var instance) && (instance == origin || instance == peer)
                ? new AuthenticatedHostInstance(library, instance) : null);
    }
}
