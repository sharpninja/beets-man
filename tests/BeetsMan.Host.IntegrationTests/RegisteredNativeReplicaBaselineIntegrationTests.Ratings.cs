using System.Net;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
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

public sealed partial class RegisteredNativeReplicaBaselineIntegrationTests
{
    /// <summary>Publishes a reviewed native sidecar rating from one approved Desktop to another through its registered HTTPS Host.</summary>
    /// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind verifies independent Host/native positions, an explicit clear, offline successor and lost acknowledgment without native writes.</remarks>
    [Fact]
    public async Task RegisteredNativeRatingsReconcileSealedClearAndOfflineSuccessorAtIndependentHostPositions()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-registered-native-ratings-");
        try
        {
            var files = Prepare(root.FullName);
            var outsideEnrollment = Guid.NewGuid();
            using (var seed = new LiteDatabase(files.Database))
            {
                var keys = seed.GetCollection<BsonDocument>("native_entity_keys");
                var identity = Key(StableItem, NativeEntityKind.Item, 31)["_id"];
                var mapped = keys.FindById(identity);
                mapped["PublishedRevision"] = 84L;
                Assert.True(keys.Update(mapped));
                seed.GetCollection<BsonDocument>("registered_instances").Insert(new BsonDocument
                    { ["_id"] = outsideEnrollment, ["LibraryId"] = Library, ["Role"] = "Desktop", ["Status"] = "Active" });
            }
            var native = await new ObservedCatalog(files.Locations).ExecuteAsync(new(NativeWorkerOperation.Inspect, files.Locations), token);
            var source = new RegisteredMetadataOwner(native.Inspection!);
            var author = new RegisteredMetadataOwner(nativeKeyStart: 200);
            var recipient = new RegisteredMetadataOwner(nativeKeyStart: 400);
            var authorFiles = RegisteredDesktopFiles.Create(root.FullName, Desktop);
            var recipientFiles = RegisteredDesktopFiles.Create(root.FullName, OtherDesktop);
            using var host = LiteDbHostPlaylistStore.Open(files.Database, false, new Clock());
            var left = await ApproveRegisteredMetadataAsync(host, Desktop, Agreement, token);
            var right = await ApproveRegisteredMetadataAsync(host, OtherDesktop, Guid.NewGuid(), token);
            using var certificate = LoopbackHttpsFixture.CreateCertificate();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, listener => listener.UseHttps(certificate)));
            var capture = new HostNativeReplicaBaseline(Library, files.Locations, files.Stage, source, host);
            builder.Services.AddSingleton<IHostAccessTokenVerifier>(new Verifier());
            builder.Services.AddSingleton<IHostNativeReplicaEnrollment>(host);
            builder.Services.AddSingleton(capture);
            builder.Services.AddSingleton(new HostRegisteredNativeReplicaAudio(Library, files.Locations.MusicRoot, capture, host));
            builder.Services.AddSingleton(new HostRegisteredNativeEdits(Library, files.Locations, source, host));
            await using var web = builder.Build();
            web.MapNativeReplicaEnrollment();
            web.MapRegisteredNativeBaseline();
            web.MapRegisteredNativeEdits();
            await web.StartAsync(token);
            var endpoint = new Uri(web.Urls.Single());
            using var client = new HttpClient(LoopbackHttpsFixture.CreateClientHandler(certificate));
            var send = new HttpRegisteredNativeEditsHost(client, endpoint, Library, Desktop, new MetadataToken(Desktop));
            var receive = new HttpRegisteredNativeEditsHost(client, endpoint, Library, OtherDesktop, new MetadataToken(OtherDesktop));
            await InstallRegisteredMetadataBaselineAsync(authorFiles, author, client, endpoint, left, token);
            await InstallRegisteredMetadataBaselineAsync(recipientFiles, recipient, client, endpoint, right, token);

            var context = new RequestContext(Guid.NewGuid(), Desktop);
            SubmitRegisteredNativeRating submitted;
            RegisteredNativeRatingReceipt first;
            using (var desktop = LiteDbDesktopPlaylistStore.Open(authorFiles.Store, false))
            {
                var (dispatcher, scope, target) = await RegisterNativeRatingOnApprovedBaselineAsync(desktop, Desktop, author, token);
                Assert.Equal(new NativeAcceptedTrackRating(4, 41), DesktopAccepted(
                    await ((INativeTrackRatingStore)desktop).ReadNativeTrackRatingAsync(target, token)).Accepted);
                DesktopAccepted(await dispatcher.SendAsync(new SetLibraryBatchMode(true, 0), new(context, Guid.NewGuid()), token));
                var clear = Guid.NewGuid();
                DesktopAccepted(await dispatcher.SendAsync(new SetTrackRating(StableItem, 41, null), new(context, clear), token));
                Assert.Null(DesktopAccepted(await desktop.ReadRegisteredNativeRatingOutboundAsync(scope, token)));
                var review = DesktopAccepted(await dispatcher.QueryAsync(new GetLibraryBatchReview(), context, token));
                DesktopAccepted(await dispatcher.SendAsync(new CommitLibraryBatch(new(review.Version, review.ReviewId!.Value), KeepModeEnabled: false),
                    new(context, Guid.NewGuid()), token));
                var authoredClear = Assert.IsType<NativeRatingDelivery>(DesktopAccepted(await desktop.ReadRegisteredNativeRatingOutboundAsync(scope, token)));
                Assert.Equal((clear, 1L, new NativeAcceptedTrackRating(4, 41), new NativeAcceptedTrackRating(null, 44)),
                    (authoredClear.Operation.OperationId, authoredClear.Position, authoredClear.Before, authoredClear.Accepted));
                var next = DesktopAccepted(await dispatcher.SendAsync(new SetTrackRating(StableItem, 44, 3), new(context, Guid.NewGuid()), token));
                Assert.Equal(45L, next.TrackRevision);
                submitted = new(scope.Access, authoredClear);
                first = DesktopAccepted(await send.SubmitRatingAsync(submitted, token));
                Assert.Equal((44L, 85L, (int?)null), (first.HostPosition, first.Accepted.AcceptedTrackRevision, first.Accepted.Rating));
                Assert.IsType<Outcome<RegisteredNativeRatingReceipt>.Invalid>(await receive.SubmitRatingAsync(submitted, token));
                Assert.Equal(first, DesktopAccepted(await send.SubmitRatingAsync(submitted, token)));
            }

            using (var desktop = LiteDbDesktopPlaylistStore.Open(authorFiles.Store, false))
            using (var peer = LiteDbDesktopPlaylistStore.Open(recipientFiles.Store, false))
            {
                var (routes, scope, _) = await RegisterNativeRatingOnApprovedBaselineAsync(desktop, Desktop, author, token);
                var (peerRoutes, peerScope, _) = await RegisterNativeRatingOnApprovedBaselineAsync(peer, OtherDesktop, recipient, token);
                var sender = Assert.IsType<BeetsMan.Desktop.Application.Replication.RegisteredNativeCatalogRefresh>(
                    DesktopAccepted(await CatchUpRegisteredAsync(desktop, author, send, Desktop, token)));
                Assert.Equal(44L, sender.State.Cursor);
                Assert.Equal(3, DesktopAccepted(await routes.QueryAsync(new GetTrackRating(StableItem), context, token)).Rating);
                var queued = Assert.IsType<NativeRatingDelivery>(DesktopAccepted(await desktop.ReadRegisteredNativeRatingOutboundAsync(scope, token)));
                Assert.Equal((2L, submitted.Rating.Operation.OperationId), (queued.Position, queued.PredecessorOperationId));

                var observedClear = DesktopAccepted(await receive.ReadAsync(new(peerScope.Access, 43), token));
                Assert.Equal(first, observedClear.Rating!.Receipt);
                Assert.Equal(44L, DesktopAccepted(await peer.AdvanceRegisteredNativePositionAsync(peerScope, observedClear, token)).Cursor);
                var peerContext = new RequestContext(Guid.NewGuid(), OtherDesktop);
                Assert.Null(DesktopAccepted(await peerRoutes.QueryAsync(new GetTrackRating(StableItem), peerContext, token)).Rating);

                sender = Assert.IsType<BeetsMan.Desktop.Application.Replication.RegisteredNativeCatalogRefresh>(
                    DesktopAccepted(await CatchUpRegisteredAsync(desktop, author, send, Desktop, token)));
                var updated = Assert.IsType<BeetsMan.Desktop.Application.Replication.RegisteredNativeCatalogRefresh>(
                    DesktopAccepted(await CatchUpRegisteredAsync(peer, recipient, receive, OtherDesktop, token)));
                Assert.Equal((45L, 45L), (sender.State.Cursor, updated.State.Cursor));
                Assert.Equal(new TrackRatingState(StableItem, 3, 86), DesktopAccepted(await routes.QueryAsync(new GetTrackRating(StableItem), context, token)));
                Assert.Equal(new TrackRatingState(StableItem, 3, 86), DesktopAccepted(await peerRoutes.QueryAsync(new GetTrackRating(StableItem), peerContext, token)));
                Assert.Null(DesktopAccepted(await peer.ReadRegisteredNativeRatingOutboundAsync(peerScope, token)));
                Assert.Equal((0, 0, 0), (source.Writes, author.Writes, recipient.Writes));
                var notifications = (IHostCatalogReplication)host;
                Assert.Equal(new[] { 44L, 45L }, Result(await notifications.ReadCatalogNotificationsAsync(
                    Library, new(Library, OtherDesktop), 5, token)).PendingRevisions);
                Assert.Empty(Result(await notifications.ReadCatalogNotificationsAsync(Library, Caller, 5, token)).PendingRevisions);
                Assert.Empty(Result(await notifications.ReadCatalogNotificationsAsync(Library, new(Library, outsideEnrollment), 5, token)).PendingRevisions);
                var newSnapshot = Result(await capture.ReadAsync(Library, Guid.NewGuid(), Caller, Read(left, 0), token));
                Assert.Equal(45L, newSnapshot.StartingCheckpoint);
            }
            Assert.Equal(files.Originals, SourceFingerprints(files.Locations));
        }
        finally { root.Delete(recursive: true); }
    }

    /// <summary>Builds the existing star and library batch commands against the actual accepted Registered native selection.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-003#ac-track-rating ensures the app never uses remote metadata writer or stale projected track rows for native stars.</remarks>
    private static async Task<(RequestDispatcher Routes, RegisteredNativeEditAuthority Authority, NativeTrackRatingTarget Target)>
        RegisterNativeRatingOnApprovedBaselineAsync(LiteDbDesktopPlaylistStore desktop, Guid instance, RegisteredMetadataOwner worker, CancellationToken token,
            NativeWorkspaceRows? observed = null)
    {
        var selected = DesktopAccepted(await desktop.ReadRegisteredNativeEditAuthorityAsync(Library, instance, token))!;
        var binding = selected.Binding;
        var target = observed?.RatingTargets[StableItem] ??
            new NativeTrackRatingTarget(Library, binding.LocalCatalogId, StableItem, worker.Item.NativeKey, worker.Item.IdentityDigest);
        var scope = new LibraryBatchScope(Library, instance);
        var reader = new LiteDbCatalogReader(desktop, Library, binding.MusicRoot, () => true, batchScope: scope);
        reader.ActivateNativeCatalog(observed ?? new(binding, new LocalCatalogMedia(binding.MusicRoot), [], [], [],
            new Dictionary<Guid, NativeTrackRatingTarget> { [StableItem] = target }, []), selected.Access.Enrollment.AgreementId, selected.Access.SnapshotId);
        var legacy = new MetadataLegacyDenied();
        var batch = new LibraryBatchHandlers(scope, desktop, legacy, nativePublisher: new NativeLocalBatchPublisher(desktop, worker, legacy));
        var builder = new RequestDispatcher.Builder();
        batch.Register(builder);
        new TrackRatingHandlers(scope, desktop, desktop, batch, native: new SelectedNativeTrackRatings(desktop, reader, scope)).Register(builder);
        return (builder.Build(), selected, target);
    }
}
