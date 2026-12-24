using System.Net;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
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
    /// <summary>Verifies both explicit favorite decisions through normal CQRS, retained LiteDB owners and authenticated Host exchange.</summary>
    /// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind reopens the exact explicit approval after losing the first successful reply.</remarks>
    [Theory]
    [InlineData(RegisteredNativeAppConflictChoice.KeepHost)]
    [InlineData(RegisteredNativeAppConflictChoice.KeepLocal)]
    public async Task RegisteredFavoriteConflictVerifiesBothOwnersAndRecoversApprovedChoice(RegisteredNativeAppConflictChoice choice)
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-registered-native-favorite-review-");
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
            using var interrupted = new HttpClient(new DropFirstFavoriteResolution(LoopbackHttpsFixture.CreateClientHandler(certificate)));
            var outgoing = new HttpRegisteredNativeEditsHost(client, endpoint, Library, Desktop, new MetadataToken(Desktop));
            var lossy = new HttpRegisteredNativeEditsHost(interrupted, endpoint, Library, Desktop, new MetadataToken(Desktop));
            var remote = new HttpRegisteredNativeEditsHost(client, endpoint, Library, OtherDesktop, new MetadataToken(OtherDesktop));
            await InstallRegisteredMetadataBaselineAsync(authorFiles, author, client, endpoint, left, token);
            await InstallRegisteredMetadataBaselineAsync(recipientFiles, receiver, client, endpoint, right, token);

            var caller = new RequestContext(Guid.NewGuid(), Desktop);
            var peerCaller = new RequestContext(Guid.NewGuid(), OtherDesktop);
            var original = Guid.NewGuid();
            var rival = Guid.NewGuid();
            var resolution = Guid.NewGuid();
            ResolveRegisteredNativeFavoriteConflict approved;
            using var peer = LiteDbDesktopPlaylistStore.Open(recipientFiles.Store, false);
            var (peerCommands, _) = await RegisterSelectedNativeListenerAsync(peer, OtherDesktop, receiver, token);
            using (var desktop = LiteDbDesktopPlaylistStore.Open(authorFiles.Store, false))
            {
                var (commands, before) = await RegisterSelectedNativeListenerAsync(desktop, Desktop, author, token, lossy);
                Assert.False(DesktopAccepted(await commands.SendAsync(new SetFavorite(StableItem, false, 0), new(caller, original), token)).IsFavorite);
                Assert.True(DesktopAccepted(await peerCommands.SendAsync(new SetFavorite(StableItem, true, 0), new(peerCaller, rival), token)).IsFavorite);
                var hostPublished = Assert.IsType<RegisteredNativeCatalogRefresh>(DesktopAccepted(await CatchUpRegisteredAsync(peer, receiver, remote, OtherDesktop, token)));
                Assert.Equal(44L, hostPublished.State.Cursor);
                Assert.IsType<Outcome<RegisteredNativeCatalogRefresh?>.Conflict>(await CatchUpRegisteredAsync(desktop, author, outgoing, Desktop, token));
                Assert.Equal(43L, DesktopAccepted(await desktop.ReadReplicaAsync(Library, Desktop, token)).Cursor);
                var expected = Assert.IsType<RegisteredNativeFavoriteConflict>(DesktopAccepted(await commands.QueryAsync(
                    new GetRegisteredNativeFavoriteConflict(Library, Desktop), caller, token)));
                Assert.Equal((original, rival, OtherDesktop, 44L, true, false), (expected.LocalOperation.OperationId,
                    expected.HostOperationId, expected.HostOriginInstanceId, expected.HostPosition, expected.HostIsFavorite, expected.LocalIsFavorite));
                Assert.Equal(before.Access.SnapshotId, expected.SnapshotId);
                Assert.IsType<Outcome<RegisteredNativeFavoriteResolutionReceipt>.Conflict>(await commands.SendAsync(
                    new ResolveRegisteredNativeFavoriteConflict(expected with { HostOperationId = Guid.NewGuid() }, choice), new(caller, Guid.NewGuid()), token));
                approved = new(expected, choice);
                Assert.IsType<Outcome<RegisteredNativeFavoriteResolutionReceipt>.DependencyFailure>(await commands.SendAsync(approved, new(caller, resolution), token));
                Assert.Equal(43L, DesktopAccepted(await desktop.ReadReplicaAsync(Library, Desktop, token)).Cursor);
                Assert.False(DesktopAccepted(await commands.QueryAsync(new GetFavorite(StableItem), caller, token)).IsFavorite);
            }
            using (var desktop = LiteDbDesktopPlaylistStore.Open(authorFiles.Store, false))
            {
                var (commands, authority) = await RegisterSelectedNativeListenerAsync(desktop, Desktop, author, token, outgoing);
                var recovered = Assert.IsType<RegisteredNativeCatalogRefresh>(DesktopAccepted(await CatchUpRegisteredAsync(desktop, author, outgoing, Desktop, token)));
                var expectFavorite = choice == RegisteredNativeAppConflictChoice.KeepHost;
                var verifiedPosition = expectFavorite ? 44L : 45L;
                Assert.Equal(verifiedPosition, recovered.State.Cursor);
                var replay = DesktopAccepted(await commands.SendAsync(approved, new(caller, Guid.NewGuid()), token));
                Assert.Equal((resolution, expectFavorite), (replay.ResolutionOperationId, replay.IsFavorite));
                Assert.Equal(expectFavorite, DesktopAccepted(await commands.QueryAsync(new GetFavorite(StableItem), caller, token)).IsFavorite);
                Assert.Null(DesktopAccepted(await desktop.ReadRegisteredNativeListenerOutboundAsync(authority, token)));
                Assert.Null(DesktopAccepted(await commands.QueryAsync(new GetRegisteredNativeFavoriteConflict(Library, Desktop), caller, token)));
                Assert.IsType<Outcome<RegisteredNativeFavoriteResolutionReceipt>.Conflict>(await commands.SendAsync(approved with {
                    Choice = expectFavorite ? RegisteredNativeAppConflictChoice.KeepLocal : RegisteredNativeAppConflictChoice.KeepHost
                }, new(caller, Guid.NewGuid()), token));
                Assert.Equal(verifiedPosition, Assert.IsType<RegisteredNativeCatalogRefresh>(DesktopAccepted(
                    await CatchUpRegisteredAsync(peer, receiver, remote, OtherDesktop, token))).State.Cursor);
                Assert.Equal(expectFavorite, DesktopAccepted(await peerCommands.QueryAsync(new GetFavorite(StableItem), peerCaller, token)).IsFavorite);
            }
            Assert.Equal((0, 0, 0), (source.Writes, author.Writes, receiver.Writes));
            Assert.Equal(files.Originals, SourceFingerprints(files.Locations));
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed class DropFirstFavoriteResolution(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private bool dropped;

        /// <summary>Disconnects only after the server completed its first approved favorite resolution.</summary>
        /// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind distinguishes Host response loss from a rejected or unapplied request.</remarks>
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = await base.SendAsync(request, token);
            if (!dropped && response.IsSuccessStatusCode &&
                request.RequestUri?.AbsolutePath.EndsWith("/native-replica-edits/listener/conflict", StringComparison.Ordinal) == true)
            {
                dropped = true;
                response.Dispose();
                throw new HttpRequestException("Fixture interrupted the first successful favorite resolution response.");
            }
            return response;
        }
    }
}
