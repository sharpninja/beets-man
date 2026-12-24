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
using LiteDB;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class RegisteredNativeReplicaBaselineIntegrationTests
{
    private static readonly Guid OtherRatingItem = Guid.NewGuid();

    /// <summary>Retains both exact rating editions and the original position before any accepted Registered conflict decision.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation and FR-LIBRARY-003#ac-track-rating use independent owning inputs and local receipt recovery.</remarks>
    [Theory]
    [InlineData(true, false, RegisteredNativeAppConflictChoice.KeepHost)]
    [InlineData(true, false, RegisteredNativeAppConflictChoice.KeepLocal)]
    [InlineData(false, false, RegisteredNativeAppConflictChoice.KeepLocal)]
    [InlineData(false, true, RegisteredNativeAppConflictChoice.KeepHost)]
    [InlineData(false, true, RegisteredNativeAppConflictChoice.KeepLocal)]
    public async Task RegisteredNativeRatingRetainsAnExactDurableHoldBeforeAnySettlement(bool authorConflict, bool absent, RegisteredNativeAppConflictChoice choice)
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-registered-rating-hold-");
        try
        {
            var files = Prepare(root.FullName);
            var inspected = await new ObservedCatalog(files.Locations).ExecuteAsync(new(NativeWorkerOperation.Inspect, files.Locations), token);
            var metadata = Assert.IsType<NativeCatalogInspection>(inspected.Inspection);
            var second = Assert.Single(metadata.Items) with
            {
                NativeKey = 32, Title = "Independent rating owner", Album = "", AlbumArtist = "", AlbumNativeKey = null,
                RelativeAudioPath = null, IdentityDigest = Identity(32), Fields = []
            };
            using (var seed = new LiteDatabase(files.Database))
                seed.GetCollection<BsonDocument>("native_entity_keys").Insert(Key(OtherRatingItem, NativeEntityKind.Item, second.NativeKey));
            var hostOwner = new RegisteredMetadataOwner(metadata with { Items = [.. metadata.Items, second] });
            var leftOwner = new RegisteredMetadataOwner(nativeKeyStart: 200);
            var rightOwner = new RegisteredMetadataOwner(nativeKeyStart: 400);
            var leftFiles = RegisteredDesktopFiles.Create(root.FullName, Desktop);
            var rightFiles = RegisteredDesktopFiles.Create(root.FullName, OtherDesktop);
            using var hostStore = LiteDbHostPlaylistStore.Open(files.Database, false, new Clock());
            var leftConsent = await ApproveRegisteredMetadataAsync(hostStore, Desktop, Agreement, token);
            var rightConsent = await ApproveRegisteredMetadataAsync(hostStore, OtherDesktop, Guid.NewGuid(), token);
            using var certificate = LoopbackHttpsFixture.CreateCertificate();
            var setup = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
            setup.Logging.ClearProviders();
            setup.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, listener => listener.UseHttps(certificate)));
            var capture = new HostNativeReplicaBaseline(Library, files.Locations, files.Stage, hostOwner, hostStore);
            setup.Services.AddSingleton<IHostAccessTokenVerifier>(new Verifier());
            setup.Services.AddSingleton<IHostNativeReplicaEnrollment>(hostStore);
            setup.Services.AddSingleton(capture);
            setup.Services.AddSingleton(new HostRegisteredNativeReplicaAudio(Library, files.Locations.MusicRoot, capture, hostStore));
            setup.Services.AddSingleton(new HostRegisteredNativeEdits(Library, files.Locations, hostOwner, hostStore));
            await using var web = setup.Build();
            web.MapNativeReplicaEnrollment();
            web.MapRegisteredNativeBaseline();
            web.MapRegisteredNativeEdits();
            await web.StartAsync(token);
            var address = new Uri(web.Urls.Single());
            using var observedWire = new CountRatingResolutionRequests(LoopbackHttpsFixture.CreateClientHandler(certificate));
            using var client = new HttpClient(observedWire, disposeHandler: false);
            using var lossyClient = new HttpClient(new DropRatingResolutionResponse(LoopbackHttpsFixture.CreateClientHandler(certificate)));
            var leftWire = new HttpRegisteredNativeEditsHost(client, address, Library, Desktop, new MetadataToken(Desktop));
            var rightWire = new HttpRegisteredNativeEditsHost(client, address, Library, OtherDesktop, new MetadataToken(OtherDesktop));
            var lossyWire = new HttpRegisteredNativeEditsHost(lossyClient, address, Library, Desktop, new MetadataToken(Desktop));
            await InstallRegisteredMetadataBaselineAsync(leftFiles, leftOwner, client, address, leftConsent, token);
            await InstallRegisteredMetadataBaselineAsync(rightFiles, rightOwner, client, address, rightConsent, token);
            if (absent)
            {
                using var local = new LiteDatabase(leftFiles.Store);
                var key = new BsonDocument { ["LibraryId"] = Library, ["StableTrackId"] = StableItem };
                Assert.True(local.GetCollection<BsonDocument>("accepted_track_ratings").Delete(key));
            }

            NativeTrackRatingTarget leftTarget;
            NativeAcceptedTrackRating? localBefore;
            var leftOperation = Guid.NewGuid();
            var rightOperation = Guid.NewGuid();
            var otherOperation = Guid.NewGuid();
            var decision = Guid.NewGuid();
            var context = new RequestContext(Guid.NewGuid(), Desktop);
            NativeRatingDelivery? nextApproval = null;
            using (var left = LiteDbDesktopPlaylistStore.Open(leftFiles.Store, false))
            using (var right = LiteDbDesktopPlaylistStore.Open(rightFiles.Store, false))
            {
                var (leftRoutes, leftScope, target) = await RegisterRatingConflictCatalogAsync(left, Desktop, leftOwner, token);
                var (rightRoutes, _, _) = await RegisterRatingConflictCatalogAsync(right, OtherDesktop, rightOwner, token);
                leftTarget = target;
                var localRating = (INativeTrackRatingStore)left;
                var leftCurrent = DesktopAccepted(await localRating.ReadNativeTrackRatingAsync(target, token));
                if (authorConflict)
                    DesktopAccepted(await leftRoutes.SendAsync(new SetTrackRating(StableItem, leftCurrent.CurrentTrackRevision, null),
                        new(new(Guid.NewGuid(), Desktop), leftOperation), token));
                else if (!absent)
                    DesktopAccepted(await localRating.SetNativeTrackRatingAsync(new(target, Desktop, leftOperation, leftCurrent.CurrentTrackRevision, null), token));
                localBefore = DesktopAccepted(await localRating.ReadNativeTrackRatingAsync(target, token)).Accepted;
                Assert.Equal(absent, localBefore is null);
                Assert.Null(localBefore?.Rating);
                if (authorConflict)
                {
                    var unrelated = DesktopAccepted(await leftRoutes.QueryAsync(new GetTrackRating(OtherRatingItem), context, token));
                    DesktopAccepted(await leftRoutes.SendAsync(new SetTrackRating(OtherRatingItem, unrelated.TrackRevision, 2), new(context, otherOperation), token));
                    nextApproval = DesktopAccepted(await left.ReadAsync(database =>
                    {
                        var queued = Assert.Single(database.GetCollection<BsonDocument>("pending_operations").Find(Query.EQ("OperationId", otherOperation)),
                            row => row["RatingDelivery"].IsString);
                        var approvedOther = Assert.IsType<NativeRatingDelivery>(JsonSerializer.Deserialize(queued["RatingDelivery"].AsString,
                            NativeRatingDeliveryJson.Default.NativeRatingDelivery));
                        return new Outcome<NativeRatingDelivery>.Success(approvedOther);
                    }, token));
                    Assert.Equal((otherOperation, OtherRatingItem, 2L), (nextApproval.Operation.OperationId, nextApproval.StableTrackId, nextApproval.Position));
                    Assert.IsType<Outcome<RegisteredNativeRatingReceipt>.Conflict>(await leftWire.SubmitRatingAsync(new(leftScope.Access, nextApproval), token));
                }

                var otherRequest = new RequestContext(Guid.NewGuid(), OtherDesktop);
                var rightCurrent = DesktopAccepted(await rightRoutes.QueryAsync(new GetTrackRating(StableItem), otherRequest, token));
                DesktopAccepted(await rightRoutes.SendAsync(new SetTrackRating(StableItem, rightCurrent.TrackRevision, 5), new(otherRequest, rightOperation), token));
                var published = Assert.IsType<RegisteredNativeCatalogRefresh>(DesktopAccepted(await CatchUpRegisteredAsync(right, rightOwner, rightWire, OtherDesktop, token)));
                Assert.Equal(44L, published.State.Cursor);
                Assert.IsType<Outcome<RegisteredNativeCatalogRefresh?>.Conflict>(await CatchUpRegisteredAsync(left, leftOwner, leftWire, Desktop, token));
                Assert.Equal(43L, DesktopAccepted(await left.ReadReplicaAsync(Library, Desktop, token)).Cursor);
            }

            ResolveRegisteredNativeRatingConflict approved;
            using (var reopened = LiteDbDesktopPlaylistStore.Open(leftFiles.Store, false))
            {
                Assert.Equal(localBefore, DesktopAccepted(await ((INativeTrackRatingStore)reopened).ReadNativeTrackRatingAsync(leftTarget, token)).Accepted);
                var held = DesktopAccepted(await reopened.ReadAsync(database => new Outcome<BsonDocument[]>.Success(database.GetCollection<BsonDocument>("pending_operations")
                    .Find(Query.EQ("CommandType", "RegisteredNativeRatingConflict")).ToArray()), token));
                var exact = Assert.Single(held);
                Assert.Equal(Library, exact["LibraryId"].AsGuid);
                Assert.Equal(Agreement, exact["AgreementId"].AsGuid);
                Assert.Equal(Desktop, exact["OriginInstanceId"].AsGuid);
                Assert.Equal(StableItem, exact["StableEntityId"].AsGuid);
                Assert.Equal("Held", exact["State"].AsString);
                Assert.Equal(43L, DesktopAccepted(await reopened.ReadReplicaAsync(Library, Desktop, token)).Cursor);

                var commands = RatingConflictRoutes(reopened, leftOwner, lossyWire);
                var reviewed = Assert.IsType<RegisteredNativeRatingConflictReview>(DesktopAccepted(await commands.QueryAsync(
                    new GetRegisteredNativeRatingConflict(Library, Desktop), context, token)));
                Assert.Equal(localBefore, reviewed.Local.Accepted);
                Assert.Equal(localBefore, reviewed.ObservedWhenHeld.Accepted);
                Assert.Equal(5, reviewed.Host?.Host.Accepted?.Rating);
                Assert.Equal(44L, reviewed.Original.IncomingPosition);
                Assert.Equal(rightOperation, reviewed.Original.IncomingOperationId);
                Assert.Equal(authorConflict ? leftOperation : (Guid?)null, reviewed.Original.Author?.Operation.OperationId);
                Assert.IsType<Outcome<RegisteredNativeRatingSettlement>.Conflict>(await commands.SendAsync(new ResolveRegisteredNativeRatingConflict(
                    reviewed with { Local = reviewed.Local with { ItemRevision = reviewed.Local.ItemRevision + 1 } }, choice), new(context, Guid.NewGuid()), token));
                approved = new(reviewed, choice);
                Assert.IsType<Outcome<RegisteredNativeRatingSettlement>.DependencyFailure>(await commands.SendAsync(approved, new(context, decision), token));
                Assert.Equal(43L, DesktopAccepted(await reopened.ReadReplicaAsync(Library, Desktop, token)).Cursor);
                Assert.Equal(localBefore, DesktopAccepted(await ((INativeTrackRatingStore)reopened).ReadNativeTrackRatingAsync(leftTarget, token)).Accepted);
            }

            using (var reopened = LiteDbDesktopPlaylistStore.Open(leftFiles.Store, false))
            using (var right = LiteDbDesktopPlaylistStore.Open(rightFiles.Store, false))
            {
                var (_, authority, _) = await RegisterRatingConflictCatalogAsync(reopened, Desktop, leftOwner, token);
                var (rightRoutes, _, rightTarget) = await RegisterRatingConflictCatalogAsync(right, OtherDesktop, rightOwner, token);
                var commands = RatingConflictRoutes(reopened, leftOwner, leftWire);
                var pending = Assert.IsType<RegisteredNativeRatingConflictReview>(DesktopAccepted(await commands.QueryAsync(
                    new GetRegisteredNativeRatingConflict(Library, Desktop), context, token)));
                Assert.True(pending.IsAwaitingHost);
                Assert.Equal(new PreparedRegisteredRatingChoice(decision, choice), pending.PreparedDecision);
                var formerScope = pending with { Scope = pending.Scope with { SnapshotId = Guid.NewGuid() } };
                var replaced = pending with { PreparedDecision = new(Guid.NewGuid(), choice) };
                foreach (var stale in new[] { formerScope, replaced })
                    Assert.IsType<Outcome<RegisteredNativeRatingSettlement>.Conflict>(
                        await commands.SendAsync(new ResolveRegisteredNativeRatingConflict(stale, choice), new(context, decision), token));
                Assert.Equal(0, observedWire.Resolutions);
                Assert.Equal(43L, DesktopAccepted(await reopened.ReadReplicaAsync(Library, Desktop, token)).Cursor);
                RegisteredNativeRatingSettlement? exactProof = null;
                if (authorConflict)
                {
                    exactProof = DesktopAccepted(await commands.SendAsync(new ResolveRegisteredNativeRatingConflict(pending, choice), new(context, decision), token));
                    Assert.Equal(1, observedWire.Resolutions);
                    var superseded = Assert.IsType<NativeRatingDelivery>(approved.Expected.Original.Author);
                    Assert.Equal(leftOperation, superseded.Operation.OperationId);
                    Assert.IsType<Outcome<RegisteredNativeRatingReceipt>.Conflict>(await leftWire.SubmitRatingAsync(new(authority.Access, superseded), token));
                    Assert.Equal(nextApproval, DesktopAccepted(await reopened.ReadRegisteredNativeRatingOutboundAsync(authority, token)));
                }
                var leftResult = Assert.IsType<RegisteredNativeCatalogRefresh>(DesktopAccepted(await CatchUpRegisteredAsync(reopened, leftOwner, leftWire, Desktop, token)));
                Assert.Equal(1, observedWire.Resolutions);
                var proof = exactProof ?? DesktopAccepted(await commands.SendAsync(approved, new(context, decision), token));
                Assert.Equal(1, observedWire.Resolutions);
                var rightResult = Assert.IsType<RegisteredNativeCatalogRefresh>(DesktopAccepted(await CatchUpRegisteredAsync(right, rightOwner, rightWire, OtherDesktop, token)));
                var resolutionPosition = choice == RegisteredNativeAppConflictChoice.KeepLocal ? 45L : 44L;
                var expectedPosition = resolutionPosition + (authorConflict ? 1L : 0L);
                Assert.Equal((expectedPosition, expectedPosition), (leftResult.State.Cursor, rightResult.State.Cursor));
                Assert.Equal(decision, proof.Decision.OperationId);
                Assert.Equal(resolutionPosition, proof.HostPosition);
                Assert.Equal(choice == RegisteredNativeAppConflictChoice.KeepLocal && absent, proof.Accepted.Accepted is null);
                Assert.Equal(choice == RegisteredNativeAppConflictChoice.KeepHost ? 5 : (int?)null, proof.Accepted.Accepted?.Rating);
                Assert.Equal(proof.Accepted.Accepted, DesktopAccepted(await ((INativeTrackRatingStore)reopened).ReadNativeTrackRatingAsync(leftTarget, token)).Accepted);
                Assert.Equal(proof.Accepted.Accepted, DesktopAccepted(await ((INativeTrackRatingStore)right).ReadNativeTrackRatingAsync(rightTarget, token)).Accepted);
                if (authorConflict)
                {
                    var other = DesktopAccepted(await rightWire.ReadAsync(new(
                        DesktopAccepted(await right.ReadRegisteredNativeEditAuthorityAsync(Library, OtherDesktop, token))!.Access, expectedPosition - 1), token));
                    var separate = Assert.IsType<RegisteredNativeRatingPublication>(other.Rating);
                    Assert.Equal((otherOperation, OtherRatingItem, 2L), (separate.Receipt.Operation.OperationId, separate.Receipt.StableTrackId, separate.Receipt.AuthorPosition));
                    Assert.Equal(2, DesktopAccepted(await rightRoutes.QueryAsync(new GetTrackRating(OtherRatingItem), new(Guid.NewGuid(), OtherDesktop), token)).Rating);
                }
                Assert.Null(DesktopAccepted(await commands.QueryAsync(new GetRegisteredNativeRatingConflict(Library, Desktop), context, token)));
                Assert.Null(DesktopAccepted(await reopened.ReadRegisteredNativeRatingOutboundAsync(authority with { Position = expectedPosition }, token)));
            }
            Assert.Equal(files.Originals, SourceFingerprints(files.Locations));
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task<(RequestDispatcher Routes, RegisteredNativeEditAuthority Authority, NativeTrackRatingTarget Target)>
        RegisterRatingConflictCatalogAsync(LiteDbDesktopPlaylistStore store, Guid instance, RegisteredMetadataOwner worker, CancellationToken token)
    {
        var owner = Assert.IsType<RegisteredNativeEditAuthority>(DesktopAccepted(await store.ReadRegisteredNativeEditAuthorityAsync(Library, instance, token)));
        var observed = DesktopAccepted(await new NativeWorkspaceCatalog(store, worker).ReadAsync(owner.Binding, token, allowNewMappings: false));
        return await RegisterNativeRatingOnApprovedBaselineAsync(store, instance, worker, token, observed);
    }

    private static RequestDispatcher RatingConflictRoutes(LiteDbDesktopPlaylistStore store, RegisteredMetadataOwner owner, HttpRegisteredNativeEditsHost host)
    {
        var routes = new RequestDispatcher.Builder();
        new RegisteredNativeRatingConflictHandlers(Library, Desktop, new RegisteredNativeMetadataReconciler(Library, Desktop, store, host, owner)).Register(routes);
        return routes.Build();
    }

    private sealed class DropRatingResolutionResponse(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private bool disconnected;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = await base.SendAsync(request, token);
            if (!disconnected && response.IsSuccessStatusCode && request.RequestUri?.AbsolutePath.EndsWith("/rating/resolve", StringComparison.Ordinal) == true)
            {
                disconnected = true;
                response.Dispose();
                throw new HttpRequestException("Fixture disconnected after the Host committed its rating choice.");
            }
            return response;
        }
    }

    private sealed class CountRatingResolutionRequests(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private int resolutions;
        internal int Resolutions => Volatile.Read(ref resolutions);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri?.AbsolutePath.EndsWith("/rating/resolve", StringComparison.Ordinal) == true)
                Interlocked.Increment(ref resolutions);
            return base.SendAsync(request, token);
        }
    }
}
