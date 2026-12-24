using System.Collections.Immutable;
using System.Net;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Adapters.Persistence;
using BeetsMan.Host.Api;
using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Host.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class RegisteredNativeReplicaBaselineIntegrationTests
{
    /// <summary>Binds normal favorite review and actual playback history checkpointing to the approved native HTTPS replica owners.</summary>
    /// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind retains private stages and exact records through restart and revoked exchange.</remarks>
    [Fact]
    public async Task RegisteredNativeFavoriteAndObservedPlaybackReplayExactScopedListenerRecords()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-registered-native-listener-");
        try
        {
            var files = Prepare(root.FullName);
            var inspected = await new ObservedCatalog(files.Locations).ExecuteAsync(new(NativeWorkerOperation.Inspect, files.Locations), token);
            var source = new RegisteredMetadataOwner(inspected.Inspection!);
            var author = new RegisteredMetadataOwner(nativeKeyStart: 200);
            var receiver = new RegisteredMetadataOwner(nativeKeyStart: 400);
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
            var outbound = new HttpRegisteredNativeEditsHost(client, endpoint, Library, Desktop, new MetadataToken(Desktop));
            var inbound = new HttpRegisteredNativeEditsHost(client, endpoint, Library, OtherDesktop, new MetadataToken(OtherDesktop));
            await InstallRegisteredMetadataBaselineAsync(authorFiles, author, client, endpoint, left, token);
            await InstallRegisteredMetadataBaselineAsync(recipientFiles, receiver, client, endpoint, right, token);

            var request = new RequestContext(Guid.NewGuid(), Desktop);
            var favoriteOperation = Guid.NewGuid();
            var played = new RecordPlay(Guid.NewGuid(), StableItem, ReviewTime.AddMinutes(5));
            var entry = new QueueEntry(Guid.NewGuid(), StableItem);
            var session = new PlaybackCheckpoint(Guid.NewGuid(), 1, 1, [entry], entry.EntryId, TimeSpan.Zero, false, RepeatMode.Off,
                ActivePlay: new(played.PlayId, played.TrackId, entry.EntryId), WasPlaying: true);
            SubmitRegisteredNativeListener submitted;
            RegisteredNativeListenerReceipt first;
            using (var desktop = LiteDbDesktopPlaylistStore.Open(authorFiles.Store, false))
            {
                var (dispatcher, authority) = await RegisterSelectedNativeListenerAsync(desktop, Desktop, author, token);
                var inactive = new RegisteredNativeListenerRecords(desktop, new LiteDbCatalogReader(desktop, Library, authority.Binding.MusicRoot, () => true));
                Assert.IsType<Outcome<FavoriteState>.Conflict>(await inactive.StageFavoriteAsync(new(Library, Desktop), Guid.NewGuid(),
                    new SetFavorite(StableItem, true, 0), token));
                DesktopAccepted(await dispatcher.SendAsync(new SetLibraryBatchMode(true, 0), new(request, Guid.NewGuid()), token));
                var proposed = new SetFavorite(StableItem, true, 0);
                Assert.True(DesktopAccepted(await dispatcher.SendAsync(proposed, new(request, Guid.NewGuid()), token)).PendingSync);
                Assert.True(DesktopAccepted(await dispatcher.QueryAsync(new GetFavorite(StableItem), request, token)).IsFavorite);
                Assert.Null(DesktopAccepted(await desktop.ReadRegisteredNativeListenerOutboundAsync(authority, token)));
                var review = DesktopAccepted(await dispatcher.QueryAsync(new GetLibraryBatchReview(), request, token));
                DesktopAccepted(await dispatcher.SendAsync(new RevertLibraryBatch(review.Version), new(request, Guid.NewGuid()), token));
                Assert.False(DesktopAccepted(await dispatcher.QueryAsync(new GetFavorite(StableItem), request, token)).IsFavorite);
                DesktopAccepted(await dispatcher.SendAsync(proposed, new(request, favoriteOperation), token));
                review = DesktopAccepted(await dispatcher.QueryAsync(new GetLibraryBatchReview(), request, token));
                DesktopAccepted(await dispatcher.SendAsync(new CommitLibraryBatch(new(review.Version, review.ReviewId!.Value), KeepModeEnabled: false),
                    new(request, Guid.NewGuid()), token));
                Assert.True(DesktopAccepted(await dispatcher.QueryAsync(new GetFavorite(StableItem), request, token)).IsFavorite);
                var playScope = new LibraryRecordScope(Library, Desktop);
                Assert.Equal(session, DesktopAccepted(await desktop.SaveCheckpointWithPlayAsync(session, 0, playScope, played, token)));
                Assert.Equal(session, DesktopAccepted(await desktop.SaveCheckpointWithPlayAsync(session, 0, playScope, played, token)));
                Assert.Single(DesktopAccepted(await dispatcher.QueryAsync(new GetListeningHistory(10), request, token)));
                var exact = Assert.IsType<RegisteredNativeListenerDelivery>(DesktopAccepted(await desktop.ReadRegisteredNativeListenerOutboundAsync(authority, token)));
                Assert.Equal(favoriteOperation, exact.Operation.OperationId);
                submitted = new(authority.Access, exact);
                first = DesktopAccepted(await outbound.SubmitListenerAsync(submitted, token));
                Assert.IsType<Outcome<RegisteredNativeListenerReceipt>.Invalid>(await inbound.SubmitListenerAsync(submitted, token));
            }
            using (var desktop = LiteDbDesktopPlaylistStore.Open(authorFiles.Store, false))
            using (var peer = LiteDbDesktopPlaylistStore.Open(recipientFiles.Store, false))
            {
                Assert.Equal(first, DesktopAccepted(await outbound.SubmitListenerAsync(submitted, token)));
                await CatchUpRegisteredAsync(desktop, author, outbound, Desktop, token);
                var (peerDispatcher, peerAuthority) = await RegisterSelectedNativeListenerAsync(peer, OtherDesktop, receiver, token);
                Assert.IsType<RegisteredNativeCatalogRefresh>(DesktopAccepted(await CatchUpRegisteredAsync(peer, receiver, inbound, OtherDesktop, token)));
                var peerRequest = new RequestContext(Guid.NewGuid(), OtherDesktop);
                Assert.True(DesktopAccepted(await peerDispatcher.QueryAsync(new GetFavorite(StableItem), peerRequest, token)).IsFavorite);
                Assert.Empty(DesktopAccepted(await peerDispatcher.QueryAsync(new GetListeningHistory(10), peerRequest, token)));
                Assert.IsType<RegisteredNativeCatalogRefresh>(DesktopAccepted(await CatchUpRegisteredAsync(desktop, author, outbound, Desktop, token)));
                Assert.IsType<RegisteredNativeCatalogRefresh>(DesktopAccepted(await CatchUpRegisteredAsync(peer, receiver, inbound, OtherDesktop, token)));
                var history = Assert.Single(DesktopAccepted(await peerDispatcher.QueryAsync(new GetListeningHistory(10), peerRequest, token)));
                Assert.Equal((played.PlayId, StableItem, played.PlayedAtUtc), (history.PlayId, history.TrackId, history.PlayedAtUtc));
                Assert.Null(DesktopAccepted(await peer.ReadRegisteredNativeListenerOutboundAsync(peerAuthority, token)));
                Assert.Equal(45L, DesktopAccepted(await peer.ReadReplicaAsync(Library, OtherDesktop, token)).Cursor);
                Result(await ((IHostNativeReplicaEnrollment)host).RevokeAsync(Library, Agreement, Caller,
                    new(Guid.NewGuid(), left.AgreementRevision, left.ScopeDigest), token));
                Assert.IsType<Outcome<RegisteredNativeListenerReceipt>.Invalid>(await outbound.SubmitListenerAsync(submitted, token));
                Assert.IsType<HostOutcome<LibraryRecordReceipt>.Forbidden>(await ((IHostLibraryRecordStore)host).PublishRecordAsync(Library, Caller,
                    new(Desktop, Guid.NewGuid(), new LibraryRecordIntent.Favorite(StableItem, false, 44)), token));
                Assert.Single(DesktopAccepted(await peerDispatcher.QueryAsync(new GetListeningHistory(10), peerRequest, token)));
            }
            Assert.Equal((0, 0, 0), (source.Writes, author.Writes, receiver.Writes));
            Assert.Equal(files.Originals, SourceFingerprints(files.Locations));
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task<(RequestDispatcher Dispatcher, RegisteredNativeEditAuthority Authority)> RegisterSelectedNativeListenerAsync(
        LiteDbDesktopPlaylistStore store, Guid instance, RegisteredMetadataOwner worker, CancellationToken token, HttpRegisteredNativeEditsHost? transport = null)
    {
        var selection = DesktopAccepted(await store.ReadRegisteredNativeEditAuthorityAsync(Library, instance, token))!;
        var binding = selection.Binding;
        var reader = new LiteDbCatalogReader(store, Library, binding.MusicRoot, () => true);
        reader.ActivateNativeCatalog(new(binding, new LocalCatalogMedia(binding.MusicRoot), [], [], [],
            new Dictionary<Guid, NativeTrackRatingTarget>(), []), selection.Access.Enrollment.AgreementId, selection.Access.SnapshotId);
        var scope = new LibraryBatchScope(Library, instance);
        var denied = new MetadataLegacyDenied();
        var batch = new LibraryBatchHandlers(scope, store, denied, nativePublisher: new NativeLocalBatchPublisher(store, worker, denied));
        var builder = new RequestDispatcher.Builder();
        batch.Register(builder);
        if (transport is not null)
            new RegisteredNativeFavoriteConflictHandlers(Library, instance,
                new RegisteredNativeMetadataReconciler(Library, instance, store, transport, worker)).Register(builder);
        new LibraryListenerHandlers(new(Library, instance), new RegisteredNativeListenerRecords(store, reader), batch, () => reader.HasRegisteredNativeSelection)
            .RegisterListenerCommands(builder);
        return (builder.Build(), selection);
    }
}

