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
    /// <summary>Exercises both explicitly reviewed metadata choices through the actual independently owned repositories and HTTPS endpoints.</summary>
    /// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind covers distinct author/Host receipts, actual owning recovery, an unrelated ordered effect and metadata-only removal.</remarks>
    [Theory]
    [InlineData(RegisteredNativeMetadataConflictLocation.HostAuthor, RegisteredNativeAppConflictChoice.KeepHost, false, false)]
    [InlineData(RegisteredNativeMetadataConflictLocation.HostAuthor, RegisteredNativeAppConflictChoice.KeepLocal, false, false)]
    [InlineData(RegisteredNativeMetadataConflictLocation.HostAuthor, RegisteredNativeAppConflictChoice.KeepHost, true, false)]
    [InlineData(RegisteredNativeMetadataConflictLocation.HostAuthor, RegisteredNativeAppConflictChoice.KeepLocal, true, false)]
    [InlineData(RegisteredNativeMetadataConflictLocation.DesktopRecipient, RegisteredNativeAppConflictChoice.KeepHost, false, false)]
    [InlineData(RegisteredNativeMetadataConflictLocation.DesktopRecipient, RegisteredNativeAppConflictChoice.KeepLocal, false, false)]
    [InlineData(RegisteredNativeMetadataConflictLocation.DesktopRecipient, RegisteredNativeAppConflictChoice.KeepHost, true, false)]
    [InlineData(RegisteredNativeMetadataConflictLocation.DesktopRecipient, RegisteredNativeAppConflictChoice.KeepLocal, true, false)]
    [InlineData(RegisteredNativeMetadataConflictLocation.DesktopRecipient, RegisteredNativeAppConflictChoice.KeepHost, false, true)]
    [InlineData(RegisteredNativeMetadataConflictLocation.DesktopRecipient, RegisteredNativeAppConflictChoice.KeepLocal, false, true)]
    public async Task RegisteredMetadataSettlementOwnersConvergeOnExactApprovedEdition(RegisteredNativeMetadataConflictLocation location,
        RegisteredNativeAppConflictChoice choice, bool remove, bool laterEdition)
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-registered-metadata-settlement-");
        try
        {
            var files = Prepare(root.FullName);
            var stock = await new ObservedCatalog(files.Locations).ExecuteAsync(new(NativeWorkerOperation.Inspect, files.Locations), token);
            var hostOwner = new RegisteredMetadataOwner(stock.Inspection!, allowRestoration: true);
            var authorOwner = new RegisteredMetadataOwner(nativeKeyStart: 200, allowRestoration: true);
            var recipientOwner = new RegisteredMetadataOwner(nativeKeyStart: 400, allowRestoration: true);
            var authorFiles = RegisteredDesktopFiles.Create(root.FullName, Desktop);
            var recipientFiles = RegisteredDesktopFiles.Create(root.FullName, OtherDesktop);
            var hostConflicted = location == RegisteredNativeMetadataConflictLocation.HostAuthor;
            var localOnly = !hostConflicted && choice == RegisteredNativeAppConflictChoice.KeepHost;
            using var hostStore = LiteDbHostPlaylistStore.Open(files.Database, false, new Clock());
            var authorEnrollment = await ApproveRegisteredMetadataAsync(hostStore, Desktop, Agreement, token);
            var recipientEnrollment = await ApproveRegisteredMetadataAsync(hostStore, OtherDesktop, Guid.NewGuid(), token);
            var capture = new HostNativeReplicaBaseline(Library, files.Locations, files.Stage, hostOwner, hostStore);
            using var certificate = LoopbackHttpsFixture.CreateCertificate();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, listener => listener.UseHttps(certificate)));
            builder.Services.AddSingleton<IHostAccessTokenVerifier>(new Verifier());
            builder.Services.AddSingleton<IHostNativeReplicaEnrollment>(hostStore);
            builder.Services.AddSingleton(capture);
            builder.Services.AddSingleton(new HostRegisteredNativeReplicaAudio(Library, files.Locations.MusicRoot, capture, hostStore));
            builder.Services.AddSingleton(new HostRegisteredNativeEdits(Library, files.Locations, hostOwner, hostStore));
            await using var web = builder.Build();
            web.MapNativeReplicaEnrollment();
            web.MapRegisteredNativeBaseline();
            web.MapRegisteredNativeEdits();
            await web.StartAsync(token);
            var endpoint = new Uri(web.Urls.Single());
            using var authorClient = new HttpClient(new DropMetadataSettlementReply(LoopbackHttpsFixture.CreateClientHandler(certificate), hostConflicted));
            using var recipientClient = new HttpClient(new DropMetadataSettlementReply(LoopbackHttpsFixture.CreateClientHandler(certificate), !localOnly && !hostConflicted));
            var authorTransport = new HttpRegisteredNativeEditsHost(authorClient, endpoint, Library, Desktop, new MetadataToken(Desktop));
            var recipientTransport = new HttpRegisteredNativeEditsHost(recipientClient, endpoint, Library, OtherDesktop, new MetadataToken(OtherDesktop));
            await InstallRegisteredMetadataBaselineAsync(authorFiles, authorOwner, authorClient, endpoint, authorEnrollment, token);
            await InstallRegisteredMetadataBaselineAsync(recipientFiles, recipientOwner, recipientClient, endpoint, recipientEnrollment, token);
            var sourceAudio = Path.Combine(files.Locations.MusicRoot, "Album", "track-1.flac");
            var untouchedAudio = await File.ReadAllBytesAsync(sourceAudio, token);
            var operation = Guid.NewGuid();
            SubmitRegisteredNativeEdit submitted;
            using (var author = LiteDbDesktopPlaylistStore.Open(authorFiles.Store, false))
            {
                var scope = DesktopAccepted(await author.ReadRegisteredNativeEditAuthorityAsync(Library, Desktop, token))!;
                await ApproveRegisteredMetadataEditAsync(author, authorOwner, scope, operation, token, remove);
                submitted = new(scope.Access, DesktopAccepted(await author.ReadRegisteredNativeEditOutboundAsync(scope, token))!);
                if (hostConflicted)
                    hostOwner.ObserveCompetingTitle("Host competing edition");
                else
                    recipientOwner.ObserveCompetingTitle("Desktop competing edition");
                var original = await CatchUpRegisteredAsync(author, authorOwner, authorTransport, Desktop, token);
                if (hostConflicted)
                    Assert.IsType<Outcome<RegisteredNativeCatalogRefresh?>.Conflict>(original);
                else
                    Assert.Equal(44, Assert.IsType<RegisteredNativeCatalogRefresh>(DesktopAccepted(original)).State.Cursor);
            }
            var ordinary = Result(await new HostPlaylistWriter(hostStore).SaveAsync(Library, Caller, new(Desktop, Guid.NewGuid(),
                new(PlaylistSaveSourceKind.Draft, Guid.NewGuid()), null, null, "Unrelated ordered effect", []), token));
            Assert.Equal(hostConflicted ? 44 : 45, ordinary.FeedRevision);
            var acting = hostConflicted ? Desktop : OtherDesktop;
            var applyingWorker = hostConflicted ? authorOwner : recipientOwner;
            var actingFiles = hostConflicted ? authorFiles : recipientFiles;
            var transport = hostConflicted ? authorTransport : recipientTransport;
            var latestBeforeResolution = ordinary.FeedRevision;
            RegisteredNativeMetadataSettlementReview approved;
            using (var desktop = LiteDbDesktopPlaylistStore.Open(actingFiles.Store, false))
            {
                var reconciler = new RegisteredNativeMetadataReconciler(Library, acting, desktop, transport, applyingWorker);
                if (!hostConflicted)
                    Assert.IsType<Outcome<RegisteredNativeCatalogRefresh?>.Conflict>(await CatchUpRegisteredAsync(desktop, applyingWorker, transport, acting, token));
                var held = DesktopAccepted(await reconciler.ReadConflictsAsync(token));
                var id = (hostConflicted ? Assert.IsType<RegisteredNativeEditConflict>(held.Host) : Assert.Single(held.Local)).ConflictId;
                var handlers = new RegisteredNativeMetadataSettlementHandlers(Library, acting, reconciler).Register(new RequestDispatcher.Builder()).Build();
                var context = new RequestContext(Guid.NewGuid(), acting);
                approved = DesktopAccepted(await handlers.QueryAsync(new ReviewRegisteredNativeMetadataSettlement(Library, acting, location, id), context, token));
                Assert.Equal(operation, approved.Token.Original.OperationId);
                Assert.Equal(hostConflicted ? 1L : (long?)null, approved.Token.AuthorPosition);
                Assert.Equal(hostConflicted ? (long?)null : 44L, approved.Token.HostPosition);
                if (laterEdition)
                {
                    var later = Guid.NewGuid();
                    using (var author = LiteDbDesktopPlaylistStore.Open(authorFiles.Store, false))
                    {
                        var scope = DesktopAccepted(await author.ReadRegisteredNativeEditAuthorityAsync(Library, Desktop, token))!;
                        await ApproveRegisteredMetadataEditAsync(author, authorOwner, scope, later, token, title: "Later verified Host edition");
                        var progress = Assert.IsType<RegisteredNativeCatalogRefresh>(DesktopAccepted(
                            await CatchUpRegisteredAsync(author, authorOwner, authorTransport, Desktop, token)));
                        latestBeforeResolution = progress.State.Cursor;
                        Assert.Equal(46, latestBeforeResolution);
                    }
                    var outdated = await handlers.SendAsync(new SettleRegisteredNativeMetadataConflict(approved, choice), new(context, Guid.NewGuid()), token);
                    Assert.IsType<Outcome<RegisteredNativeMetadataSettlementResult>.Conflict>(outdated);
                    Assert.Equal(43, DesktopAccepted(await desktop.ReadReplicaAsync(Library, acting, token)).Cursor);
                    Assert.Equal("Desktop competing edition", recipientOwner.Item.Title);
                    approved = DesktopAccepted(await handlers.QueryAsync(new ReviewRegisteredNativeMetadataSettlement(Library, acting, location, id), context, token));
                    Assert.Equal(44L, approved.Token.HostPosition);
                    var lineage = Assert.IsType<RegisteredNativeMetadataLineage>(approved.Token.Lineage);
                    Assert.Equal(approved.HostSourceProof, lineage.OriginalPublicationDigest);
                    Assert.Equal("Later verified Host edition", approved.Token.Host.Record!.Title);
                    var descendant = Assert.Single(lineage.Later);
                    Assert.Equal((46L, later), (descendant.HostPosition, descendant.OperationId));
                    var alteredProof = lineage with { Later = [descendant with { PublicationDigest = new string('E', 64) }] };
                    var changed = approved with { Token = approved.Token with { Lineage = alteredProof } };
                    Assert.IsType<Outcome<RegisteredNativeMetadataSettlementResult>.Conflict>(await handlers.SendAsync(
                        new SettleRegisteredNativeMetadataConflict(changed, choice), new(context, Guid.NewGuid()), token));
                }
                var malformed = approved with { Token = approved.Token with { ConflictId = Guid.NewGuid() } };
                Assert.IsType<Outcome<RegisteredNativeMetadataSettlementResult>.Conflict>(await handlers.SendAsync(
                    new SettleRegisteredNativeMetadataConflict(malformed, choice), new(context, Guid.NewGuid()), token));
                var foreignEdition = approved with { Token = approved.Token with { Desktop = approved.Token.Desktop with
                    { NativeRevision = approved.Token.Desktop.NativeRevision + 1 } } };
                Assert.IsType<Outcome<RegisteredNativeMetadataSettlementResult>.Conflict>(await handlers.SendAsync(
                    new SettleRegisteredNativeMetadataConflict(foreignEdition, choice), new(context, Guid.NewGuid()), token));
                var requested = await handlers.SendAsync(new SettleRegisteredNativeMetadataConflict(approved, choice), new(context, Guid.NewGuid()), token);
                if (localOnly)
                    Assert.IsType<Outcome<RegisteredNativeMetadataSettlementResult>.Success>(requested);
                else
                    Assert.IsType<Outcome<RegisteredNativeMetadataSettlementResult>.DependencyFailure>(requested);
            }

            RegisteredNativeMetadataSettlementResult resolved;
            using (var desktop = LiteDbDesktopPlaylistStore.Open(actingFiles.Store, false))
            {
                var routes = new RegisteredNativeMetadataSettlementHandlers(Library, acting,
                    new RegisteredNativeMetadataReconciler(Library, acting, desktop, transport, applyingWorker)).Register(new RequestDispatcher.Builder()).Build();
                var command = new SettleRegisteredNativeMetadataConflict(approved, choice);
                resolved = DesktopAccepted(await routes.SendAsync(command, new(new(Guid.NewGuid(), acting), Guid.NewGuid()), token));
                var repeated = DesktopAccepted(await routes.SendAsync(command, new(new(Guid.NewGuid(), acting), Guid.NewGuid()), token));
                Assert.Equal(resolved.ResolutionOperationId, repeated.ResolutionOperationId);
                Assert.Equal(resolved.Host?.RequestDigest, repeated.Host?.RequestDigest);
                Assert.Equal(hostConflicted ? (long?)null : 44L, resolved.DesktopThrough);
                Assert.Equal(hostConflicted ? 1L : (long?)null, resolved.Host?.SettledAuthorPosition);
                Assert.Equal(localOnly || hostConflicted ? (long?)null : 44L, resolved.Host?.SettledHostPosition);
                if (laterEdition)
                {
                    var exact = recipientOwner.Item.Title;
                    recipientOwner.ObserveCompetingTitle("Independent later Desktop value");
                    Assert.IsType<Outcome<RegisteredNativeCatalogRefresh?>.Conflict>(await CatchUpRegisteredAsync(desktop, recipientOwner, recipientTransport, acting, token));
                    Assert.Equal(45, DesktopAccepted(await desktop.ReadReplicaAsync(Library, acting, token)).Cursor);
                    Assert.Equal("Independent later Desktop value", recipientOwner.Item.Title);
                    recipientOwner.ObserveCompetingTitle(exact);
                }
                if (hostConflicted)
                {
                    var scope = DesktopAccepted(await desktop.ReadRegisteredNativeEditAuthorityAsync(Library, acting, token))!;
                    Assert.Null(DesktopAccepted(await desktop.ReadRegisteredNativeEditOutboundAsync(scope, token)));
                    var original = DesktopAccepted(await ((INativeEditOutbox)desktop).ReadNativeEditDeliveryAsync(Library, Agreement, Desktop, Operator, 1, token));
                    Assert.NotNull(original);
                    Assert.Null(original.AcknowledgedNativeRevision);
                    Assert.Equal(submitted.Edit.Approval.ApprovedIntentDigest, original.Approval.ApprovedIntentDigest);
                    Assert.IsType<Outcome<RegisteredNativeEditReceipt>.Conflict>(await authorTransport.SubmitAsync(submitted, token));
                }
            }

            using (var author = LiteDbDesktopPlaylistStore.Open(authorFiles.Store, false))
            using (var recipient = LiteDbDesktopPlaylistStore.Open(recipientFiles.Store, false))
            {
                var scope = DesktopAccepted(await recipient.ReadRegisteredNativeEditAuthorityAsync(Library, OtherDesktop, token))!;
                var unrelated = DesktopAccepted(await recipientTransport.ReadAsync(new(scope.Access, ordinary.FeedRevision - 1), token));
                Assert.NotNull(unrelated.Ordinary);
                Assert.Equal(ordinary.FeedRevision, unrelated.ThroughPosition);
                var successor = DesktopAccepted(await recipientTransport.ReadAsync(new(scope.Access, latestBeforeResolution), token));
                if (localOnly)
                {
                    Assert.Null(successor.MetadataSettlement);
                    Assert.Equal(latestBeforeResolution, successor.HeadPosition);
                }
                else
                {
                    var publication = Assert.IsType<RegisteredNativeMetadataSettlementPublication>(successor.MetadataSettlement);
                    Assert.Equal(resolved.ResolutionOperationId, publication.OperationId);
                    Assert.Equal(resolved.Host!.RequestDigest, publication.RequestDigest);
                    Assert.Equal(latestBeforeResolution + 1, publication.HostPosition);
                    Assert.Null(publication.HostApproval?.Intent.FileEffect);
                }
                var authorCatchUp = await CatchUpRegisteredAsync(author, authorOwner, authorTransport, Desktop, token);
                var recipientCatchUp = await CatchUpRegisteredAsync(recipient, recipientOwner, recipientTransport, OtherDesktop, token);
                Assert.True(authorCatchUp is Outcome<RegisteredNativeCatalogRefresh?>.Success, authorCatchUp.ToString());
                Assert.True(recipientCatchUp is Outcome<RegisteredNativeCatalogRefresh?>.Success, recipientCatchUp.ToString());
                var authorFinal = Assert.IsType<RegisteredNativeCatalogRefresh>(DesktopAccepted(authorCatchUp));
                var recipientFinal = Assert.IsType<RegisteredNativeCatalogRefresh>(DesktopAccepted(recipientCatchUp));
                Assert.Equal(localOnly ? latestBeforeResolution : latestBeforeResolution + 1, authorFinal.State.Cursor);
                Assert.Equal(authorFinal.State.Cursor, recipientFinal.State.Cursor);
                Assert.Equal(hostOwner.HasItem, authorOwner.HasItem);
                Assert.Equal(hostOwner.HasItem, recipientOwner.HasItem);
                if (hostOwner.HasItem)
                {
                    Assert.Equal(hostOwner.Item.Title, authorOwner.Item.Title);
                    Assert.Equal(hostOwner.Item.Title, recipientOwner.Item.Title);
                    if (remove)
                        Assert.True(hostConflicted ? authorOwner.Item.NativeKey > 201 : hostOwner.Item.NativeKey > 31);
                }
                Assert.Equal(untouchedAudio, await File.ReadAllBytesAsync(sourceAudio, token));
            }
            await web.StopAsync(token);
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed class DropMetadataSettlementReply(HttpMessageHandler inner, bool enabled) : DelegatingHandler(inner)
    {
        private bool lost;

        /// <summary>Drops only the first completed metadata settlement after the real Host has durably acknowledged it.</summary>
        /// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind exercises exact restart replay without sending a fabricated receipt.</remarks>
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var result = await base.SendAsync(request, token);
            if (enabled && !lost && result.IsSuccessStatusCode && request.RequestUri?.AbsolutePath.EndsWith("/native-replica-edits/settle", StringComparison.Ordinal) == true)
            {
                lost = true;
                result.Dispose();
                throw new HttpRequestException("Fixture interrupted an already committed metadata settlement response.");
            }
            return result;
        }
    }
}
