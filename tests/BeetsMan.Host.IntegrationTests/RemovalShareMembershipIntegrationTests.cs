using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Host.Adapters.Persistence;
using BeetsMan.Host.Adapters.Syncthing;
using BeetsMan.Host.Api;
using BeetsMan.Host.Application;
using BeetsMan.Host.Bootstrap;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Host.Tests;
using LiteDB;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BeetsMan.Host.IntegrationTests;

/// <summary>Checks the SCR41 HTTPS preview against the actual registered directory, receiver API, and stored Android manifest.</summary>
/// <remarks>2026-11-27: Verify only the selected tracks' registered share membership for FR-BEETS-001#ac-edit and FR-FILESYNC-001#ac-mirror and ac-safety.</remarks>
public sealed class RemovalShareMembershipIntegrationTests
{
    private const string Harbor = "Inbox/Harbor Lights.flac";
    private const string Night = "Inbox/Night Crossing.flac";
    private const string Credential = "fixture-removal-share-inventory";

    /// <summary>Verifies matched, partial, and empty results while requiring the exact reviewed catalog version.</summary>
    [Theory]
    [InlineData("complete")]
    [InlineData("partial")]
    [InlineData("empty")]
    [Trait("Category", "Integration")]
    public async Task ReportsOnlyScopedSelectedAudioInRegisteredShares(string scenario)
    {
        const long revision = 184;
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-removal-shares-");
        try
        {
            var library = Guid.NewGuid();
            var origin = Guid.NewGuid();
            var studio = Guid.NewGuid();
            var phone = Guid.NewGuid();
            var offline = Guid.NewGuid();
            var first = Guid.NewGuid();
            var second = Guid.NewGuid();
            var unrelated = Guid.NewGuid();
            var pcRoot = Path.Combine(root.FullName, "receiver", "studio");
            var requestedPaths = new ConcurrentQueue<string>();
            await using var peer = StartReceiverFixture(pcRoot, requestedPaths, scenario);
            await peer.StartAsync(token);
            var receiver = new Uri(peer.Urls.Single());
            var music = Directory.CreateDirectory(Path.Combine(root.FullName, "music")).FullName;
            var path = Path.Combine(root.FullName, "library.db");
            using (LiteDbHostPlaylistStore.Open(path, allowCreate: true)) { }
            using (var db = new LiteDatabase(path))
            {
                var instances = db.GetCollection<BsonDocument>("registered_instances");
                instances.Insert(Desktop(origin, "Operator", "operator"));
                instances.Insert(Desktop(studio, "Studio PC mirror", "studio"));
                instances.Insert(Desktop(offline, "Unavailable copy", "offline"));
                var device = new RegisteredAndroidExport(library, phone, 3, "phone-export", "phone", new Uri(receiver, "/phone"), true);
                TestAndroidRegistration.Seed(db, device);
                var label = instances.FindById(phone);
                label["Name"] = "Pixel 6 export";
                instances.Update(label);
                db.GetCollection<BsonDocument>("revision_heads").Insert(new BsonDocument { ["_id"] = library, ["CurrentRevision"] = revision });
                var catalog = db.GetCollection<BsonDocument>("catalog_tracks");
                catalog.Insert(Track(first, 1, Harbor));
                catalog.Insert(Track(second, 2, Night));
                catalog.Insert(Track(unrelated, 3, "Inbox/Unrelated.flac"));
                var key = $"{library:N}/{phone:N}/{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(device.ShareId)))}";
                db.GetCollection<BsonDocument>("device_export_manifests").Insert(new BsonDocument { ["_id"] = key, ["Revision"] = 4 });
                var exported = db.GetCollection<BsonDocument>("device_export_owned_files");
                exported.Insert(Owned(key, "Playlist.m3u8", first, ExportContentKind.Playlist));
                exported.Insert(Owned(key, "Different Root/Unrelated.flac", unrelated, ExportContentKind.Audio));
                if (scenario != "empty")
                {
                    exported.Insert(Owned(key, "Different Root/Night Crossing.flac", second, ExportContentKind.Audio));
                    exported.Insert(Owned(key, "Another Root/Night Crossing.flac", second, ExportContentKind.Audio));
                }
            }

            using var certificate = LoopbackHttpsFixture.CreateCertificate();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
            var credentials = new FixtureCredentials(library, origin, studio);
            var mirror = new PcMirrorHostShare(studio, "pc-folder", new(receiver, "/studio"), pcRoot, new(receiver, "/sender"), "sender");
            var missing = new PcMirrorHostShare(offline, "offline-folder", new(receiver, "/offline"), Path.Combine(root.FullName, "receiver", "offline"),
                new(receiver, "/sender"), "sender");
            var options = new LibraryHostOptions(library, path, music, Path.Combine(root.FullName, "private"), Path.Combine(root.FullName, "work"), [],
                PcMirrors: scenario == "partial" ? [mirror, missing] : [mirror]);
            await using (var app = LibraryHostStartup.Build(builder, options, credentials, credentials, credentials))
            {
                await app.StartAsync(token);
                using var client = new HttpClient(LoopbackHttpsFixture.CreateClientHandler(certificate));
                var remote = new HttpLibraryMaintenanceHost(client, new Uri(app.Urls.Single()), library, credentials);
                var context = new RequestContext(Guid.NewGuid(), origin);
                var result = await remote.PreviewAsync(new GetRemovalPlan(library, [first, second], RemovalMode.CatalogOnly, revision), context, token);
                var plan = Assert.IsType<Outcome<RemovalPlan>.Success>(result).Value;
                Assert.Empty(plan.AudioPaths);
                Assert.True(plan.TrackIds.SequenceEqual([first, second]));
                var shares = Assert.IsType<RemovalShareMembership>(plan.ShareMembership);
                Assert.Equal(scenario != "partial", shares.Complete);
                if (scenario == "empty")
                    Assert.Empty(shares.Shares);
                else
                {
                    Assert.True(shares.Shares.Select(share => share.Name).SequenceEqual(["Pixel 6 export", "Studio PC mirror"]));
                    Assert.Equal(second, Assert.Single(shares.Shares[0].TrackIds));
                    Assert.Equal(first, Assert.Single(shares.Shares[1].TrackIds));
                    Assert.All(shares.Shares, share => Assert.NotEqual(Guid.Empty, share.ShareId));
                }
                Assert.True(requestedPaths.SequenceEqual([Harbor, Night]));
                var stale = await remote.PreviewAsync(new GetRemovalPlan(library, [first, second], RemovalMode.CatalogOnly, revision - 1), context, token);
                Assert.IsType<Outcome<RemovalPlan>.Conflict>(stale);
                Assert.Equal(2, requestedPaths.Count);
                await app.StopAsync(token);
            }
            using var readback = new LiteDatabase(path);
            Assert.Equal(3, readback.GetCollection<BsonDocument>("catalog_tracks").Count());
            Assert.Equal(0, readback.GetCollection<BsonDocument>("library_jobs").Count());

            BsonDocument Desktop(Guid id, string name, string native) => new()
                { ["_id"] = id, ["LibraryId"] = library, ["Role"] = "Desktop", ["Status"] = "Active", ["Name"] = name, ["SyncthingDeviceId"] = native };
            BsonDocument Track(Guid id, int native, string relative) => new()
                { ["_id"] = id, ["LibraryId"] = library, ["BeetsTrackId"] = native, ["Title"] = relative, ["RelativePath"] = relative, ["Revision"] = revision };
        }
        finally { root.Delete(recursive: true); }
    }

    private static BsonDocument Owned(string key, string relative, Guid source, ExportContentKind kind) => new()
    {
        ["_id"] = Guid.NewGuid(), ["ManifestKey"] = key, ["RelativePath"] = relative, ["SourceKind"] = (int)kind,
        ["SourceEntityId"] = source, ["ContentIdentity"] = new string('A', 64)
    };

    /// <summary>Supplies a scoped read-only receiver API with known local rather than global entries.</summary>
    private static WebApplication StartReceiverFixture(string root, ConcurrentQueue<string> paths, string scenario)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        app.MapGet("/studio/rest/system/status", () => Results.Json(new { myID = "studio" }));
        app.MapGet("/studio/rest/config/folders/pc-folder", () => Results.Json(new
        {
            id = "pc-folder", path = root, type = "receiveonly", paused = false,
            devices = new[] { new { deviceID = "studio" }, new { deviceID = "sender" } }
        }));
        app.MapGet("/studio/rest/db/status", (string folder) => folder != "pc-folder" ? Results.BadRequest() : Results.Json(new
            { state = "idle", sequence = 20, stateChanged = "2026-11-27T10:00:00Z", ignorePatterns = false }));
        app.MapGet("/studio/rest/db/file", (string folder, string file, HttpContext context) =>
        {
            if (folder != "pc-folder" || context.Request.Headers.Authorization != "Bearer " + Credential)
                return Results.Unauthorized();
            paths.Enqueue(file);
            return file == Harbor && scenario != "empty" ? Results.Json(new
            {
                local = new { name = file, type = "FILE_INFO_TYPE_FILE", deleted = false, invalid = false, ignored = false, mustRescan = false, localFlags = 0 }
            }) : Results.Text("No such object in the index\n", "text/plain", statusCode: 404);
        });
        return app;
    }

    /// <summary>Supplies distinct scoped test authorization for the host and its known receiver.</summary>
    private sealed class FixtureCredentials(Guid library, Guid origin, Guid studio) : IRegisteredHostTokenProvider, IHostAccessTokenVerifier,
        IRegisteredSyncthingTokenProvider, IHostSenderTokenProvider
    {
        public ValueTask<AuthenticatedHostInstance?> VerifyAsync(string bearerToken, CancellationToken token) =>
            ValueTask.FromResult(bearerToken == origin.ToString("N") ? new AuthenticatedHostInstance(library, origin) : null);

        ValueTask<string?> IRegisteredHostTokenProvider.GetTokenAsync(Guid libraryId, Guid instanceId, CancellationToken token) =>
            ValueTask.FromResult(libraryId == library && instanceId == origin ? origin.ToString("N") : null);

        ValueTask<string?> IRegisteredSyncthingTokenProvider.GetTokenAsync(Guid libraryId, Guid deviceId, CancellationToken token) =>
            ValueTask.FromResult(libraryId == library && deviceId == studio ? Credential : null);

        ValueTask<string?> IHostSenderTokenProvider.GetTokenAsync(Guid libraryId, string senderDeviceId, CancellationToken token) => ValueTask.FromResult<string?>(null);
    }
}
