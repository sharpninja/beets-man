using System.Net;
using System.Net.Http.Json;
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
using static BeetsMan.Desktop.Tests.PlaylistConflictResolutionAssertions;

namespace BeetsMan.Host.IntegrationTests;

/// <summary>Verifies the existing playlist conflict commands through real LiteDB and authenticated host publication.</summary>
/// <remarks>2026-11-27: Bind the mock approval and ordering checks for FR-RECORDS-001#ac-offline and TEST-RECORDS-002.</remarks>
public sealed class PlaylistConflictResolutionIntegrationTests
{
    /// <summary>Uses the same ordered comparison after restart for both reviewed decisions.</summary>
    [Theory]
    [InlineData(ReplicaResolution.KeepHost)]
    [InlineData(ReplicaResolution.ReapplyLocal)]
    public async Task OfflinePlaylistResolution_MatchesContract(ReplicaResolution choice)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("beets-playlist-conflict-");
        try
        {
            var library = Guid.NewGuid();
            var origin = Guid.NewGuid();
            var hostPath = Path.Combine(directory.FullName, "host.db");
            var localPath = Path.Combine(directory.FullName, "desktop.db");
            using (LiteDbHostPlaylistStore.Open(hostPath, true)) { }
            using (LiteDbDesktopPlaylistStore.Open(localPath, true)) { }
            var version = new PlaylistVersion(Playlist, 6);
            var local = new PlaylistDraft(Draft, 4, "Local set", [Second, First, Repeat], version);
            var pending = new PendingPlaylistSave(new(origin, Conflict), Draft, local.Revision, version, local.Name, local.Entries,
                PendingPlaylistSaveStatus.Pending);
            using (var db = new LiteDatabase(hostPath))
            {
                db.GetCollection<BsonDocument>("registered_instances").Insert(new BsonDocument
                    { ["_id"] = origin, ["LibraryId"] = library, ["Role"] = "Desktop", ["Status"] = "Active" });
                db.GetCollection<BsonDocument>("revision_heads").Insert(new BsonDocument
                    { ["_id"] = library, ["CurrentRevision"] = 7L, ["MinRetainedRevision"] = 7L });
                db.GetCollection<BsonDocument>("saved_playlists").Insert(new BsonDocument
                    { ["_id"] = Playlist, ["LibraryId"] = library, ["Revision"] = 7L, ["Name"] = "Host set", ["Entries"] = HostEntries() });
                foreach (var id in new[] { Harbor, Night })
                    db.GetCollection<BsonDocument>("catalog_tracks").Insert(new BsonDocument
                        { ["_id"] = id, ["LibraryId"] = library, ["Title"] = "Track", ["RelativePath"] = "track.flac", ["Revision"] = 7L });
            }
            using (var db = new LiteDatabase(localPath))
            {
                foreach (var id in new[] { Harbor, Night })
                    db.GetCollection<BsonDocument>("catalog_tracks").Insert(new BsonDocument
                        { ["_id"] = id, ["LibraryId"] = library, ["Title"] = "Track", ["RelativePath"] = "track.flac", ["SourceRevision"] = 7L });
                db.GetCollection<BsonDocument>("catalog_playlists").Insert(new BsonDocument
                    { ["_id"] = Playlist, ["LibraryId"] = library, ["PlaylistRevision"] = 7L, ["Name"] = "Host set", ["Entries"] = HostEntries() });
                db.GetCollection<BsonDocument>("sync_checkpoints").Insert(new BsonDocument
                    { ["_id"] = $"{library:N}/catalog", ["LibraryId"] = library, ["AppliedRevision"] = 7L });
            }
            using var host = LiteDbHostPlaylistStore.Open(hostPath, false);
            using var certificate = LoopbackHttpsFixture.CreateCertificate();
            var credentials = new Credentials(library, origin);
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, endpoint => endpoint.UseHttps(certificate)));
            builder.Services.AddSingleton<IHostAccessTokenVerifier>(credentials);
            builder.Services.AddSingleton(new HostPlaylistWriter(host));
            await using var app = builder.Build();
            app.MapPlaylistPublication();
            await app.StartAsync(token);
            using var transport = new PublicationCounter(LoopbackHttpsFixture.CreateClientHandler(certificate));
            using var client = new HttpClient(transport);
            var address = new Uri(app.Urls.Single());
            var request = new RequestContext(Guid.NewGuid(), origin);
            CommandContext Command(Guid? id = null) => new(request, id ?? Guid.NewGuid());
            var resolve = new ResolveReplicaConflict(Conflict, choice, 7);
            var save = new SavePlaylist(Draft, local.Name, local.Revision, version.Revision);
            ReplicaConflict before;
            ReplicaPlaylistComparison comparison;
            ReplicaConflictReceipt result;
            string staleCode;
            bool stalePreserved;
            using (var store = LiteDbDesktopPlaylistStore.Open(localPath, false))
            {
                var (router, playlists) = Compose(store);
                Success(await store.ExecuteAsync<bool>(repos =>
                {
                    repos.Drafts.Add(local);
                    repos.Operations.Add(pending);
                    return new Outcome<bool>.Success(true);
                }, token));
                await playlists.ReplayPendingSavesAsync(request, token);
                Assert.Equal(Conflict, Assert.Single(transport.Requests).OperationId);
                transport.Requests.Clear();
                Success(await router.SendAsync(new SetFavorite(Harbor, true, 0), Command(), token));
                before = Assert.Single(Success(await router.QueryAsync(new GetReplicationStatus(library, origin), request, token)).Conflicts);
                comparison = Assert.IsType<ReplicaPlaylistComparison>(before.Playlist);
                // 2026-11-27: SCR46 uses the original revision and scoped catalog captions for FR-RECORDS-001#ac-offline.
                Assert.Equal(version.Revision, before.PlaylistBaseRevision);
                Assert.Equal([Harbor, Night], comparison.Captions.Select(caption => caption.TrackId));
                Assert.All(comparison.Captions, caption => Assert.Equal("Track", caption.Title));
                staleCode = Assert.IsType<Outcome<ReplicaConflictReceipt>.Conflict>(await router.SendAsync(resolve with { ExpectedHostRevision = 6 },
                    Command(), token)).Code;
                stalePreserved = before == Assert.Single(Success(await router.QueryAsync(new GetReplicationStatus(library, origin), request, token)).Conflicts);
                result = Success(await router.SendAsync(resolve, Command(Resolution), token));
                // 2026-11-27: Verify SCR45 distinguishes the durable local intent from host publication for FR-RECORDS-001#ac-offline.
                if (choice == ReplicaResolution.ReapplyLocal)
                {
                    Assert.Equal(Resolution, result.ReplayOperationId);
                    var queued = Success(await router.QueryAsync(new GetReplicaPlaylistReplay(Conflict, Resolution), request, token));
                    Assert.Equal(PendingPlaylistSaveStatus.Pending, queued.Status);
                    Assert.Null(queued.Receipt);
                }
                Assert.Empty(transport.Requests);
            }
            using (var store = LiteDbDesktopPlaylistStore.Open(localPath, false))
            {
                var (router, playlists) = Compose(store);
                await playlists.ReplayPendingSavesAsync(request, token);
                var replay = Success(await router.SendAsync(resolve, Command(Resolution), token));
                if (choice == ReplicaResolution.ReapplyLocal)
                {
                    var stored = Success(await router.QueryAsync(new GetReplicaPlaylistReplay(Conflict, Resolution), request, token));
                    Assert.Equal(PendingPlaylistSaveStatus.Accepted, stored.Status);
                    Assert.Equal(8, Assert.IsType<PlaylistSavedReceipt>(stored.Receipt).Revision);
                    Assert.IsType<Outcome<ReplicaPlaylistReplay>.Invalid>(await router.QueryAsync(
                        new GetReplicaPlaylistReplay(Guid.NewGuid(), Resolution), request, token));
                }
                var changed = Assert.IsType<Outcome<ReplicaConflictReceipt>.Conflict>(await router.SendAsync(
                    resolve with { Resolution = choice == ReplicaResolution.KeepHost ? ReplicaResolution.ReapplyLocal : ReplicaResolution.KeepHost },
                    Command(Resolution), token)).Code;
                var oldSave = Assert.IsType<Outcome<PlaylistSavedReceipt>.Conflict>(await router.SendAsync(save, Command(Conflict), token)).Code;
                var state = Success(await router.QueryAsync(new GetReplicationStatus(library, origin), request, token));
                Assert.Equal(new ReplicaPendingEdit("Favorite"), Assert.Single(state.PendingEdits));
                var published = Assert.IsType<SavedHostPlaylist>(Assert.IsType<HostOutcome<SavedHostPlaylist?>.Success>(
                    await host.ReadPlaylistAsync(library, Playlist, token)).Value);
                var stillPrivate = Success(await router.QueryAsync(new GetPlaylistDraft(Draft), request, token));
                var outbound = transport.Requests.SingleOrDefault();
                Verify(choice, new(before.ConflictId, before.RecordId, comparison.DraftId, before.HostRevision, before.HostSummary, before.LocalSummary,
                    comparison.HostEntries, comparison.LocalEntries, staleCode, stalePreserved, result, replay, changed,
                    oldSave == "playlist-conflict-already-resolved", published.Revision, [.. published.Entries.Select(entry => new PlaylistEntry(entry.EntryId, entry.TrackId))],
                    stillPrivate.Entries, outbound?.OperationId, outbound?.ExpectedRevision, transport.Requests.Count, state.Conflicts.IsEmpty,
                    state.PendingCount == 1 && Success(await router.QueryAsync(new GetFavorite(Harbor), request, token)).PendingSync));
            }

            (RequestDispatcher Router, PlaylistWorkspaceHandlers Playlists) Compose(LiteDbDesktopPlaylistStore store)
            {
                var bus = new RequestDispatcher.Builder();
                var catalog = new LiteDbCatalogReader(store, library, directory.FullName, () => false);
                var writer = new HttpPlaylistPublicationHost(client, address, library, credentials);
                var playlists = new PlaylistWorkspaceHandlers(store, store, catalog, writer, origin);
                playlists.Register(bus);
                var listener = new LibraryRecordHandlers(new(library, origin), store,
                    new HttpLibraryRecordHost(client, address, library, origin, credentials));
                new CatalogReplicaHandlers(library, origin, new HttpCatalogReplicaHost(client, address, library, origin, credentials), store, listener).Register(bus);
                return (bus.Build(), playlists);
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    private static BsonArray HostEntries() => new(new[] { First, Second }.Select(entry =>
        (BsonValue)new BsonDocument { ["EntryId"] = entry.EntryId, ["TrackId"] = entry.TrackId }));

    private static T Success<T>(Outcome<T> outcome) => Assert.IsType<Outcome<T>.Success>(outcome).Value;

    /// <summary>Provides the test's registered HTTPS identity.</summary>
    private sealed class Credentials(Guid library, Guid origin) : IRegisteredHostTokenProvider, IHostAccessTokenVerifier
    {
        public ValueTask<string?> GetTokenAsync(Guid libraryId, Guid instance, CancellationToken token) =>
            ValueTask.FromResult(libraryId == library && instance == origin ? origin.ToString("N") : null);

        public ValueTask<AuthenticatedHostInstance?> VerifyAsync(string bearerToken, CancellationToken token) =>
            ValueTask.FromResult(bearerToken == origin.ToString("N") ? new AuthenticatedHostInstance(library, origin) : null);
    }

    /// <summary>Observes the actual typed request before it reaches the authenticating host.</summary>
    private sealed class PublicationCounter(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        internal List<PlaylistSaveRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post && request.Content is { } body)
                Requests.Add(Assert.IsType<PlaylistSaveRequest>(await body.ReadFromJsonAsync<PlaylistSaveRequest>(cancellationToken)));
            return await base.SendAsync(request, cancellationToken);
        }
    }
}
