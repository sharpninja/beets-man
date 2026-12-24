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

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class RegisteredNativeReplicaBaselineIntegrationTests
{
    /// <summary>Reopens and settles a foreign Registered playlist group with no author outbox on the receiving Desktop.</summary>
    /// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind binds both choices, scoped rejection, unrelated receipt replay, ordered Album context and real local and Host persistence.</remarks>
    [Theory]
    [InlineData(RegisteredNativeAppConflictChoice.KeepHost)]
    [InlineData(RegisteredNativeAppConflictChoice.KeepLocal)]
    public async Task RegisteredRecipientPlaylistConflictRecoversAWholeGroupWithoutAnAuthorSlot(RegisteredNativeAppConflictChoice choice)
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-registered-playlist-recipient-conflict-");
        try
        {
            var files = Prepare(root.FullName);
            var inspected = await new ObservedCatalog(files.Locations).ExecuteAsync(new(NativeWorkerOperation.Inspect, files.Locations), token);
            var source = new RegisteredMetadataOwner(inspected.Inspection!);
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
            using var dropped = new HttpClient(new LoseSuccessfulRecipientPlaylistReply(LoopbackHttpsFixture.CreateClientHandler(certificate)));
            var authorWire = new HttpRegisteredNativeEditsHost(client, endpoint, Library, Desktop, new MetadataToken(Desktop));
            var recipientWire = new HttpRegisteredNativeEditsHost(client, endpoint, Library, OtherDesktop, new MetadataToken(OtherDesktop));
            var losing = new HttpRegisteredNativeEditsHost(dropped, endpoint, Library, OtherDesktop, new MetadataToken(OtherDesktop));
            await InstallRegisteredMetadataBaselineAsync(authorFiles, author, client, endpoint, left, token);
            var writer = new HostPlaylistWriter(host);
            PlaylistEntryData[] repeated = [new(Guid.NewGuid(), StableItem, StableAlbum), new(Guid.NewGuid(), StableItem)];
            var existing = Result(await writer.SaveAsync(Library, Caller, HostSave("Before A", SavedPlaylist, 21, repeated), token));
            var second = Result(await writer.SaveAsync(Library, Caller, HostSave("Before B", null, null, [new(Guid.NewGuid(), StableItem)]), token));
            await InstallRegisteredMetadataBaselineAsync(recipientFiles, recipient, client, endpoint, right, token, second.FeedRevision);
            var session = Guid.NewGuid();
            var sourceContext = new RequestContext(Guid.NewGuid(), Desktop);
            var recipientContext = new RequestContext(Guid.NewGuid(), OtherDesktop);
            CommandContext SourceCommand() => new(sourceContext, Guid.NewGuid());
            using (var desktop = LiteDbDesktopPlaylistStore.Open(authorFiles.Store, false))
            {
                DesktopAccepted(await CatchUpRegisteredAsync(desktop, author, authorWire, Desktop, token));
                var (routes, _, _) = await OpenRegisteredPlaylistRoutes(desktop, Desktop, session, author, token);
                DesktopAccepted(await routes.SendAsync(new SetLibraryBatchMode(true, 0), SourceCommand(), token));
                foreach (var edition in new[] { existing, second })
                {
                    var draft = DesktopAccepted(await routes.SendAsync(new CreatePlaylistDraft(
                        new PlaylistDraftSource.SavedPlaylist(edition.PlaylistId, edition.PlaylistRevision)), SourceCommand(), token));
                    DesktopAccepted(await routes.SendAsync(new SavePlaylist(draft.DraftId, $"From author {edition.PlaylistId:N}", draft.Revision,
                        edition.PlaylistRevision), SourceCommand(), token));
                }
                var review = DesktopAccepted(await routes.QueryAsync(new GetLibraryBatchReview(), sourceContext, token));
                DesktopAccepted(await routes.SendAsync(new CommitLibraryBatch(new(review.Version, review.ReviewId!.Value), KeepModeEnabled: false),
                    SourceCommand(), token));
                Assert.Equal(second.FeedRevision + 1, DesktopAccepted(await CatchUpRegisteredAsync(desktop, author, authorWire, Desktop, token))!.State.Cursor);
            }
            const string localA = "Retained local A";
            const string localB = "Retained local B";
            using (var independent = new LiteDatabase(recipientFiles.Store))
            {
                var playlists = independent.GetCollection<BsonDocument>("catalog_playlists");
                foreach (var (id, name) in new[] { (SavedPlaylist, localA), (second.PlaylistId, localB) })
                {
                    var edition = playlists.FindById(id);
                    edition["Name"] = name;
                    Assert.True(playlists.Update(edition));
                }
            }

            var unrelated = Result(await writer.SaveAsync(Library, Caller, HostSave("Unrelated", null, null, []), token));
            var altered = Result(await writer.SaveAsync(Library, Caller, HostSave("Later exact Host A", SavedPlaylist,
                existing.PlaylistRevision + 1, repeated), token));
            var keepLocal = choice == RegisteredNativeAppConflictChoice.KeepLocal;
            var approval = new CommandContext(recipientContext, Guid.NewGuid());
            ResolveRegisteredNativePlaylistRecipientCompetition command;
            using (var desktop = LiteDbDesktopPlaylistStore.Open(recipientFiles.Store, false))
            {
                var (_, authority, owner) = await OpenRegisteredPlaylistRoutes(desktop, OtherDesktop, session, recipient, token);
                Assert.Null(DesktopAccepted(await desktop.ReadRegisteredNativePlaylistOutboundAsync(authority, token)));
                Assert.IsType<Outcome<RegisteredNativeCatalogRefresh?>.Conflict>(
                    await CatchUpRegisteredAsync(desktop, recipient, recipientWire, OtherDesktop, token));
                Assert.Equal(second.FeedRevision, DesktopAccepted(await desktop.ReadRegisteredNativeEditAuthorityAsync(Library, OtherDesktop, token))!.Position);
                Assert.Equal(localA, DesktopAccepted(await owner.ReadAsync(SavedPlaylist, token)).Name);
                var handler = new RegisteredNativePlaylistRecipientCompetitions(Library, OtherDesktop, desktop, losing, _ => true);
                var review = Assert.IsType<RegisteredNativePlaylistRecipientConflictReview>(
                    DesktopAccepted(await handler.HandleAsync(new GetRegisteredNativePlaylistRecipientConflict(), recipientContext, token)));
                Assert.Equal(2, review.Local.Length);
                Assert.Equal(second.FeedRevision + 1, review.Review.Original.HostPosition);
                Assert.Equal(altered.FeedRevision, review.Review.ObservedHostPosition);
                Assert.Equal("Later exact Host A", Assert.Single(review.Review.Host, item => item.PlaylistId == SavedPlaylist).Edition!.Name);
                var forged = review.Review.Host.Select(item => item with { Edition = item.Edition! with { Name = "Unapproved Host" } }).ToArray();
                Assert.IsType<Outcome<RegisteredNativePlaylistRecipientReceipt>.Conflict>(await handler.HandleAsync(
                    new ResolveRegisteredNativePlaylistRecipientCompetition(review with { Review = review.Review with { Host = forged } }, choice),
                    new CommandContext(recipientContext, Guid.NewGuid()), token));
                command = new(review, choice);
                Assert.IsType<Outcome<RegisteredNativePlaylistRecipientReceipt>.DependencyFailure>(await handler.HandleAsync(command, approval, token));
                Assert.Equal(localA, DesktopAccepted(await owner.ReadAsync(SavedPlaylist, token)).Name);
            }

            using (var desktop = LiteDbDesktopPlaylistStore.Open(recipientFiles.Store, false))
            using (var peer = LiteDbDesktopPlaylistStore.Open(authorFiles.Store, false))
            {
                var (_, authority, owner) = await OpenRegisteredPlaylistRoutes(desktop, OtherDesktop, session, recipient, token);
                var (_, _, mirror) = await OpenRegisteredPlaylistRoutes(peer, Desktop, session, author, token);
                Assert.Equal(second.FeedRevision, authority.Position);
                var request = Assert.IsType<ResolveRegisteredNativePlaylistRecipientConflict>(
                    DesktopAccepted(await desktop.ReadPreparedPlaylistRecipientDecisionAsync(authority, token)));
                Assert.Equal(approval.OperationId, request.DecisionId);
                Assert.Equal(command.Choice, request.Choice);
                var outcome = await CatchUpRegisteredAsync(desktop, recipient, recipientWire, OtherDesktop, token);
                var current = await desktop.ReadRegisteredNativeEditAuthorityAsync(Library, OtherDesktop, token);
                var local = await desktop.ReadReplicaAsync(Library, OtherDesktop, token);
                Assert.True(outcome is Outcome<RegisteredNativeCatalogRefresh?>.Success { Value: not null },
                    $"Recipient reconciliation returned {outcome}. Authority is {current}. Local checkpoint is {local}.");
                var repaired = DesktopAccepted(outcome)!;
                var copied = DesktopAccepted(await CatchUpRegisteredAsync(peer, author, authorWire, Desktop, token))!;
                Assert.Equal(altered.FeedRevision + (keepLocal ? 1 : 0), repaired.State.Cursor);
                Assert.Equal(repaired.State.Cursor, copied.State.Cursor);
                Assert.Null(DesktopAccepted(await desktop.ReadRegisteredNativePlaylistOutboundAsync(authority, token)));
                var accepted = DesktopAccepted(await owner.ReadAsync(SavedPlaylist, token));
                var mirrored = DesktopAccepted(await mirror.ReadAsync(SavedPlaylist, token));
                Assert.Equal(keepLocal ? localA : "Later exact Host A", accepted.Name);
                Assert.Equal(accepted.Name, mirrored.Name);
                Assert.Equal(keepLocal ? localB : $"From author {second.PlaylistId:N}", DesktopAccepted(await owner.ReadAsync(second.PlaylistId, token)).Name);
                Assert.Equal(repeated.Select(entry => (entry.EntryId, entry.TrackId, entry.AlbumContextId)),
                    accepted.Entries.Select(entry => (entry.EntryId, entry.TrackId, entry.AlbumContextId)));
                Assert.Equal(accepted.Entries.ToArray(), mirrored.Entries.ToArray());
                Assert.Equal("Unrelated", DesktopAccepted(await owner.ReadAsync(unrelated.PlaylistId, token)).Name);
                Assert.Equal((0, 0, 0), (source.Writes, recipient.Writes, author.Writes));
            }
            using var persisted = new LiteDatabase(recipientFiles.Store);
            var operations = persisted.GetCollection<BsonDocument>("pending_operations");
            var held = Assert.Single(operations.FindAll(), row => row["CommandType"].IsString &&
                row["CommandType"].AsString == "RegisteredNativePlaylistRecipientConflict");
            Assert.Equal("Reconciled", held["State"].AsString);
            Assert.Equal(files.Originals, SourceFingerprints(files.Locations));
        }
        finally { root.Delete(recursive: true); }

        static PlaylistSaveRequest HostSave(string name, Guid? id, long? revision, PlaylistEntryData[] entries) =>
            new(Caller.InstanceId, Guid.NewGuid(), new(PlaylistSaveSourceKind.Draft, Guid.NewGuid()), id, revision, name, [.. entries]);
    }

    private sealed class LoseSuccessfulRecipientPlaylistReply(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private bool dropped;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = await base.SendAsync(request, token);
            if (!dropped && response.IsSuccessStatusCode && request.RequestUri?.AbsolutePath.EndsWith("/playlists/recipient-resolve", StringComparison.Ordinal) == true)
            {
                dropped = true;
                response.Dispose();
                throw new HttpRequestException("The authenticated successful playlist choice response was interrupted.");
            }
            return response;
        }
    }
}
