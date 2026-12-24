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
    /// <summary>Settles the reviewed complete Registered playlist group and resumes both positions after a lost reply.</summary>
    /// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind binds both explicit outcomes and refuses a modified Host incumbent before either original cursor moves.</remarks>
    [Theory]
    [InlineData(RegisteredNativeAppConflictChoice.KeepHost)]
    [InlineData(RegisteredNativeAppConflictChoice.KeepLocal)]
    public async Task RegisteredPlaylistConflictSettlesWholeGroupAfterCloseAndKeepsLaterWork(RegisteredNativeAppConflictChoice choice)
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-registered-playlist-conflict-");
        try
        {
            var files = Prepare(root.FullName);
            var native = await new ObservedCatalog(files.Locations).ExecuteAsync(new(NativeWorkerOperation.Inspect, files.Locations), token);
            var source = new RegisteredMetadataOwner(native.Inspection!);
            var author = new RegisteredMetadataOwner(nativeKeyStart: 200);
            var recipient = new RegisteredMetadataOwner(nativeKeyStart: 400);
            var authorFiles = RegisteredDesktopFiles.Create(root.FullName, Desktop);
            var recipientFiles = RegisteredDesktopFiles.Create(root.FullName, OtherDesktop);
            using var hostStore = LiteDbHostPlaylistStore.Open(files.Database, false, new Clock());
            var left = await ApproveRegisteredMetadataAsync(hostStore, Desktop, Agreement, token);
            var right = await ApproveRegisteredMetadataAsync(hostStore, OtherDesktop, Guid.NewGuid(), token);
            using var certificate = LoopbackHttpsFixture.CreateCertificate();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, listener => listener.UseHttps(certificate)));
            var capture = new HostNativeReplicaBaseline(Library, files.Locations, files.Stage, source, hostStore);
            builder.Services.AddSingleton<IHostAccessTokenVerifier>(new Verifier());
            builder.Services.AddSingleton<IHostNativeReplicaEnrollment>(hostStore);
            builder.Services.AddSingleton(capture);
            builder.Services.AddSingleton(new HostRegisteredNativeReplicaAudio(Library, files.Locations.MusicRoot, capture, hostStore));
            builder.Services.AddSingleton(new HostRegisteredNativeEdits(Library, files.Locations, source, hostStore));
            await using var web = builder.Build();
            web.MapNativeReplicaEnrollment();
            web.MapRegisteredNativeBaseline();
            web.MapRegisteredNativeEdits();
            await web.StartAsync(token);
            var endpoint = new Uri(web.Urls.Single());
            using var client = new HttpClient(LoopbackHttpsFixture.CreateClientHandler(certificate));
            using var dropped = new HttpClient(new LoseFirstRegisteredPlaylistDecisionReply(LoopbackHttpsFixture.CreateClientHandler(certificate)));
            var wire = new HttpRegisteredNativeEditsHost(client, endpoint, Library, Desktop, new MetadataToken(Desktop));
            var losing = new HttpRegisteredNativeEditsHost(dropped, endpoint, Library, Desktop, new MetadataToken(Desktop));
            var otherWire = new HttpRegisteredNativeEditsHost(client, endpoint, Library, OtherDesktop, new MetadataToken(OtherDesktop));
            await InstallRegisteredMetadataBaselineAsync(authorFiles, author, client, endpoint, left, token);
            await InstallRegisteredMetadataBaselineAsync(recipientFiles, recipient, client, endpoint, right, token);

            var session = Guid.NewGuid();
            var context = new RequestContext(Guid.NewGuid(), Desktop);
            var approval = Command();
            ResolveRegisteredNativePlaylistConflict decision;
            Guid created;
            Guid successor;
            long baseline;
            long competingPosition;
            using (var desktop = LiteDbDesktopPlaylistStore.Open(authorFiles.Store, false))
            {
                var (routes, authority, owner) = await OpenRegisteredPlaylistRoutes(desktop, Desktop, session, author, token);
                baseline = authority.Position;
                var originalPlaylist = DesktopAccepted(await owner.ReadAsync(SavedPlaylist, token));
                var original = originalPlaylist.Version;
                var alternateHostEntries = originalPlaylist.Entries.Reverse().Select(entry =>
                    new PlaylistEntryData(entry.EntryId, entry.TrackId, entry.AlbumContextId)).ToArray();
                var competing = Result(await new HostPlaylistWriter(hostStore).SaveAsync(Library, Caller,
                    new(Desktop, Guid.NewGuid(), new(PlaylistSaveSourceKind.Draft, Guid.NewGuid()), SavedPlaylist,
                        original.Revision, "Host choice", [.. alternateHostEntries]), token));
                competingPosition = competing.FeedRevision;
                Assert.Equal(baseline + 1, competingPosition);

                DesktopAccepted(await routes.SendAsync(new SetLibraryBatchMode(true, 0), Command(), token));
                var existing = DesktopAccepted(await routes.SendAsync(new CreatePlaylistDraft(new PlaylistDraftSource.SavedPlaylist(SavedPlaylist, original.Revision)),
                    Command(), token));
                var added = DesktopAccepted(await routes.SendAsync(new CreatePlaylistDraft(new PlaylistDraftSource.Empty()), Command(), token));
                DesktopAccepted(await routes.SendAsync(new SavePlaylist(existing.DraftId, "Local choice", existing.Revision, original.Revision), Command(), token));
                var staged = DesktopAccepted(await routes.SendAsync(new SavePlaylist(added.DraftId, "Only in local group", added.Revision, null), Command(), token));
                var review = DesktopAccepted(await routes.QueryAsync(new GetLibraryBatchReview(), context, token));
                var applied = DesktopAccepted(await routes.SendAsync(new CommitLibraryBatch(new(review.Version, review.ReviewId!.Value),
                    KeepModeEnabled: false), Command(), token));
                created = Assert.Single(applied.Playlists, playlist => playlist.EntryOperationId == staged.LocalBatch!.OperationId).Version.PlaylistId;

                var later = DesktopAccepted(await routes.SendAsync(new CreatePlaylistDraft(new PlaylistDraftSource.Empty()), Command(), token));
                successor = DesktopAccepted(await routes.SendAsync(new SavePlaylist(later.DraftId, "Later offline save", later.Revision, null), Command(), token)).PlaylistId;
                Assert.IsType<Outcome<RegisteredNativeCatalogRefresh?>.Conflict>(await CatchUpRegisteredAsync(desktop, author, wire, Desktop, token));
                Assert.Equal(baseline, DesktopAccepted(await desktop.ReadRegisteredNativeEditAuthorityAsync(Library, Desktop, token))!.Position);
                var conflict = new RegisteredNativePlaylistCompetitions(Library, Desktop, desktop, losing, _ => true);
                var observed = Assert.IsType<RegisteredNativePlaylistConflictReview>(
                    DesktopAccepted(await conflict.HandleAsync(new GetRegisteredNativePlaylistConflict(), context, token)));
                Assert.Equal(2, observed.Host.Host.Length);
                Assert.Equal("Host choice", Assert.Single(observed.Host.Host, entry => entry.PlaylistId == SavedPlaylist).Edition!.Name);
                Assert.Null(Assert.Single(observed.Host.Host, entry => entry.PlaylistId == created).Edition);
                Assert.Equal("Local choice", Assert.Single(observed.Local.Local, entry => entry.PlaylistId == SavedPlaylist).Edition!.Name);

                var forged = observed.Host.Host.Select(entry => entry.Edition is null ? entry : entry with
                    { Edition = entry.Edition with { Name = "Forged view" } }).ToArray();
                Assert.IsType<Outcome<RegisteredNativePlaylistSettlement>.Conflict>(await conflict.HandleAsync(
                    new ResolveRegisteredNativePlaylistConflict(observed with { Host = observed.Host with { Host = forged } }, choice), Command(), token));
                Assert.Equal("Host choice", Result(await hostStore.ReadPlaylistAsync(Library, SavedPlaylist, token))!.Name);
                Assert.Null(Result(await hostStore.ReadPlaylistAsync(Library, created, token)));

                decision = new(observed, choice);
                Assert.IsType<Outcome<RegisteredNativePlaylistSettlement>.DependencyFailure>(await conflict.HandleAsync(decision, approval, token));
                Assert.Equal("Local choice", DesktopAccepted(await owner.ReadAsync(SavedPlaylist, token)).Name);
                Assert.Equal(baseline, DesktopAccepted(await desktop.ReadRegisteredNativeEditAuthorityAsync(Library, Desktop, token))!.Position);
            }

            var keepHost = choice == RegisteredNativeAppConflictChoice.KeepHost;
            using (var desktop = LiteDbDesktopPlaylistStore.Open(authorFiles.Store, false))
            using (var peer = LiteDbDesktopPlaylistStore.Open(recipientFiles.Store, false))
            {
                var (_, _, owner) = await OpenRegisteredPlaylistRoutes(desktop, Desktop, session, author, token);
                var (_, _, remote) = await OpenRegisteredPlaylistRoutes(peer, OtherDesktop, session, recipient, token);
                var recovered = Assert.IsType<RegisteredNativeCatalogRefresh>(
                    DesktopAccepted(await CatchUpRegisteredAsync(desktop, author, wire, Desktop, token)));
                Assert.Equal(competingPosition + (keepHost ? 0 : 1), recovered.State.Cursor);
                var conflict = new RegisteredNativePlaylistCompetitions(Library, Desktop, desktop, wire, _ => true);
                var replay = DesktopAccepted(await conflict.HandleAsync(decision, approval, token));
                Assert.Equal(approval.OperationId, replay.DecisionId);
                Assert.Equal(keepHost ? 0 : 2, replay.Published.Length);
                var after = Assert.IsType<RegisteredNativeCatalogRefresh>(DesktopAccepted(await CatchUpRegisteredAsync(desktop, author, wire, Desktop, token)));
                Assert.Equal(recovered.State.Cursor + 1, after.State.Cursor);
                var mirrored = Assert.IsType<RegisteredNativeCatalogRefresh>(DesktopAccepted(await CatchUpRegisteredAsync(peer, recipient, otherWire, OtherDesktop, token)));
                Assert.Equal(after.State.Cursor, mirrored.State.Cursor);
                var expectedName = keepHost ? "Host choice" : "Local choice";
                Assert.Equal(expectedName, DesktopAccepted(await owner.ReadAsync(SavedPlaylist, token)).Name);
                Assert.Equal(expectedName, DesktopAccepted(await remote.ReadAsync(SavedPlaylist, token)).Name);
                Assert.Equal(keepHost, Result(await hostStore.ReadPlaylistAsync(Library, created, token)) is null);
                Assert.Equal("Later offline save", DesktopAccepted(await remote.ReadAsync(successor, token)).Name);
                Assert.Equal((0, 0, 0), (source.Writes, author.Writes, recipient.Writes));
            }
            Assert.Equal(files.Originals, SourceFingerprints(files.Locations));

            CommandContext Command() => new(context, Guid.NewGuid());
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed class LoseFirstRegisteredPlaylistDecisionReply(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private bool lost;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = await base.SendAsync(request, token);
            if (!lost && response.IsSuccessStatusCode &&
                request.RequestUri?.AbsolutePath.EndsWith("/native-replica-edits/playlists/resolve", StringComparison.Ordinal) == true)
            {
                lost = true;
                response.Dispose();
                throw new HttpRequestException("Fixture interrupted the successful playlist resolution response.");
            }
            return response;
        }
    }
}
