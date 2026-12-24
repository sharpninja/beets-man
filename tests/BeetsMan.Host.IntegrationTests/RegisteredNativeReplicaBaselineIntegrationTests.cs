using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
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

/// <summary>Binds complete registered native metadata capture to the real Host enrollment, storage and HTTPS endpoint.</summary>
/// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind verifies exact approved native source scope, retained bytes and checkpoint.</remarks>
public sealed partial class RegisteredNativeReplicaBaselineIntegrationTests
{
    private static readonly Guid Library = Guid.NewGuid();
    private static readonly Guid Desktop = Guid.NewGuid();
    private static readonly Guid OtherDesktop = Guid.NewGuid();
    private static readonly Guid Operator = Guid.NewGuid();
    private static readonly Guid Agreement = Guid.NewGuid();
    private static readonly Guid Snapshot = Guid.NewGuid();
    private static readonly Guid StableItem = Guid.NewGuid();
    private static readonly Guid StableAlbum = Guid.NewGuid();
    private static readonly Guid SavedPlaylist = Guid.NewGuid();
    private static readonly DateTimeOffset ReviewTime = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly AuthenticatedHostInstance Caller = new(Library, Desktop);

    /// <summary>Reopens authenticated ranges against the exact original manifest while preserving native source files.</summary>
    [Fact]
    public async Task RegisteredBaselineReplaysOriginalRangesAndStopsAfterRevocation()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-native-registered-baseline-");
        try
        {
            var files = Prepare(root.FullName);
            var worker = new ObservedCatalog(files.Locations);
            var terms = new NativeReplicaEnrollmentTerms(1, Library, Agreement, Desktop, Operator, Library, 4, true, true);
            NativeReplicaEnrollmentSnapshot approved;
            RegisteredNativeReplicaBaselineChunk first;
            using (var host = LiteDbHostPlaylistStore.Open(files.Database, false, new Clock()))
            {
                IHostNativeReplicaEnrollment enrollment = host;
                var pending = Result(await enrollment.OfferAsync(Library, Agreement, Caller, new(terms, ReviewTime.AddHours(1), Guid.NewGuid()), token));
                var source = new HostNativeReplicaBaseline(Library, files.Locations, files.Stage, worker, host);
                Assert.IsType<HostOutcome<RegisteredNativeReplicaBaselineChunk>.Forbidden>(
                    await source.ReadAsync(Library, Snapshot, Caller, Read(pending, 0), token));
                Assert.Equal(0, worker.Calls);
                var operatorCaller = new AuthenticatedHostInstance(Library, Operator, true);
                var one = Result(await enrollment.DecideAsync(Library, Agreement, operatorCaller, Approve(pending), token));
                approved = Result(await enrollment.DecideAsync(Library, Agreement, Caller, Approve(one), token));

                worker.BeforeInspection = async cancellation =>
                {
                    var saved = await new HostPlaylistWriter(host).SaveAsync(Library, Caller, new(Desktop, Guid.NewGuid(),
                        new(PlaylistSaveSourceKind.Draft, Guid.NewGuid()), SavedPlaylist, 21, "Late night reviewed",
                        [new(Guid.NewGuid(), StableItem, StableAlbum), new(Guid.NewGuid(), StableItem)]), cancellation);
                    Result(saved);
                };
                var stale = Assert.IsType<HostOutcome<RegisteredNativeReplicaBaselineChunk>.Rejected>(
                    await source.ReadAsync(Library, Snapshot, Caller, Read(approved, 0), token));
                Assert.Equal("native-replica-source-changed", stale.Code);
                worker.BeforeInspection = null;

                using var certificate = LoopbackHttpsFixture.CreateCertificate();
                var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
                builder.Logging.ClearProviders();
                builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, listener => listener.UseHttps(certificate)));
                builder.Services.AddSingleton<IHostAccessTokenVerifier>(new Verifier());
                builder.Services.AddSingleton(source);
                builder.Services.AddSingleton(new HostRegisteredNativeReplicaAudio(Library, files.Locations.MusicRoot, source, host));
                await using var web = builder.Build();
                web.MapRegisteredNativeBaseline();
                await web.StartAsync(token);
                using var client = new HttpClient(LoopbackHttpsFixture.CreateClientHandler(certificate)) { BaseAddress = new(web.Urls.Single()) };
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "other");
                var route = RegisteredNativeReplicaBaselineRoute.Path(Library, Snapshot);
                using var forbidden = await client.PostAsJsonAsync(route, Read(approved, 0), RegisteredNativeReplicaBaselineJson.Default.RegisteredNativeReplicaBaselineRead, token);
                Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
                Assert.Equal(1, worker.Calls);

                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "desktop");
                using var response = await client.PostAsJsonAsync(route, Read(approved, 0), RegisteredNativeReplicaBaselineJson.Default.RegisteredNativeReplicaBaselineRead, token);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                first = Assert.IsType<RegisteredNativeReplicaBaselineChunk>(await response.Content.ReadFromJsonAsync(
                    RegisteredNativeReplicaBaselineJson.Default.RegisteredNativeReplicaBaselineChunk, token));
                Assert.Equal((Library, Agreement, Operator, Snapshot), (first.Scope.LibraryId, first.Scope.AgreementId,
                    first.Scope.OriginInstanceId, first.Scope.OperationId));
                Assert.Equal(44, first.StartingCheckpoint);
                Assert.Equal(RegisteredNativeReplicaBaselineRoute.MaximumChunkBytes, first.Bytes.Length);
                Assert.Equal(Desktop, first.RecipientInstanceId);
            }

            using (var host = LiteDbHostPlaylistStore.Open(files.Database, false, new Clock()))
            {
                worker.RejectFurtherCalls = true;
                var reopened = new HostNativeReplicaBaseline(Library, files.Locations, files.Stage, worker, host);
                var tail = Result(await reopened.ReadAsync(Library, Snapshot, Caller, Read(approved, first.Bytes.Length), token));
                Assert.Equal(first.ManifestDigest, tail.ManifestDigest);
                Assert.Equal(first.TotalBytes, first.Bytes.Length + tail.Bytes.Length);
                Assert.Equal(first.Bytes, Result(await reopened.ReadAsync(Library, Snapshot, Caller, Read(approved, 0), token)).Bytes);
                byte[] complete = [.. first.Bytes, .. tail.Bytes];
                Assert.Equal(first.ManifestDigest, Convert.ToHexString(SHA256.HashData(complete)));
                var manifest = Assert.IsType<NativeReplicaBaselineManifest>(JsonSerializer.Deserialize(complete,
                    NativeReplicaBaselineJson.Default.NativeReplicaBaselineManifest));
                Assert.True(NativeReplicaBaselineProtocol.IsValid(manifest));
                Assert.Equal(first.ManifestDigest, NativeReplicaBaselineProtocol.Digest(manifest));
                Assert.Equal(2, manifest.Records.Length);
                var item = Assert.Single(manifest.Records, entry => entry.Record.Kind == NativeEntityKind.Item);
                Assert.Equal((StableItem, StableAlbum, "Album/track-1.flac"), (item.StableEntityId, item.StableAlbumId, item.Record.RelativeAudioPath));
                var playlist = Assert.IsType<ReplicaPlaylist>(Assert.Single(manifest.ListenerRecords,
                    entry => entry.Change.Kind == CatalogEntityKind.Playlist).Change.Entity);
                Assert.Equal("Late night reviewed", playlist.Name);
                Assert.Equal(2, playlist.Entries.Length);
                Assert.Equal(StableAlbum, playlist.Entries[0].AlbumContextId);
                Assert.Null(playlist.Entries[1].AlbumContextId);
                Assert.All(playlist.Entries, entry => Assert.Equal(StableItem, entry.TrackId));
                var rating = Assert.IsType<ReplicaNativeTrackRating>(Assert.Single(manifest.ListenerRecords,
                    entry => entry.Change.Kind == CatalogEntityKind.TrackRating).Change.Entity);
                Assert.Equal(new NativeAcceptedTrackRating(4, 41), rating.Accepted);

                IHostNativeReplicaEnrollment enrollment = host;
                Result(await enrollment.RevokeAsync(Library, Agreement, Caller,
                    new(Guid.NewGuid(), approved.AgreementRevision, approved.ScopeDigest), token));
                Assert.IsType<HostOutcome<RegisteredNativeReplicaBaselineChunk>.Forbidden>(
                    await reopened.ReadAsync(Library, Snapshot, Caller, Read(approved, first.Bytes.Length), token));
                Assert.Equal(2, worker.Calls);
            }
            Assert.Equal(files.Originals, SourceFingerprints(files.Locations));
        }
        finally { root.Delete(recursive: true); }
    }

    private static (string Database, string Stage, NativeLibraryLocations Locations, string[] Originals) Prepare(string root)
    {
        var database = Path.Combine(root, "host.db");
        var stage = Directory.CreateDirectory(Path.Combine(root, "private")).FullName;
        var music = Directory.CreateDirectory(Path.Combine(root, "music")).FullName;
        Directory.CreateDirectory(Path.Combine(music, "Album"));
        var locations = new NativeLibraryLocations(Path.Combine(root, "native.yaml"), Path.Combine(root, "beets.db"), music);
        File.WriteAllText(locations.ConfigurationPath, "existing beets configuration");
        File.WriteAllText(locations.CatalogPath, "existing native metadata");
        File.WriteAllBytes(Path.Combine(music, "Album", "track-1.flac"), [0x46, 0x4c, 0x41, 0x43, 0x30, 0x31]);
        using (LiteDbHostPlaylistStore.Open(database, true, new Clock())) { }
        using var app = new LiteDatabase(database);
        foreach (var desktop in new[] { Desktop, OtherDesktop })
            app.GetCollection<BsonDocument>("registered_instances").Insert(new BsonDocument
                { ["_id"] = desktop, ["LibraryId"] = Library, ["Role"] = "Desktop", ["Status"] = "Active" });
        app.GetCollection<BsonDocument>("revision_heads").Insert(new BsonDocument
            { ["_id"] = Library, ["CurrentRevision"] = 43L, ["MinRetainedRevision"] = 0L });
        app.GetCollection<BsonDocument>("saved_playlists").Insert(new BsonDocument
            { ["_id"] = SavedPlaylist, ["LibraryId"] = Library, ["Name"] = "Late night", ["Revision"] = 21L, ["Entries"] = new BsonArray() });
        app.GetCollection<BsonDocument>("saved_playlists").Insert(new BsonDocument
            { ["_id"] = Guid.NewGuid(), ["LibraryId"] = Guid.NewGuid(), ["Name"] = "foreign", ["Revision"] = 1L, ["Entries"] = new BsonArray() });
        var keys = app.GetCollection<BsonDocument>("native_entity_keys");
        keys.Insert(Key(StableAlbum, NativeEntityKind.Album, 21));
        keys.Insert(Key(StableItem, NativeEntityKind.Item, 31));
        app.GetCollection<BsonDocument>("accepted_track_ratings").Insert(new BsonDocument
        {
            ["_id"] = new BsonDocument { ["LibraryId"] = Library, ["StableTrackId"] = StableItem },
            ["Rating"] = 4, ["AcceptedTrackRevision"] = 41L
        });
        return (database, stage, locations, SourceFingerprints(locations));
    }

    private static BsonDocument Key(Guid id, NativeEntityKind kind, long native) => new()
    {
        ["_id"] = new BsonDocument { ["LibraryId"] = Library, ["EntityKind"] = kind.ToString(), ["StableEntityId"] = id },
        ["LibraryId"] = Library, ["EntityKind"] = kind.ToString(), ["StableEntityId"] = id, ["NativeKey"] = native,
        ["PublishedRevision"] = 41L, ["NativeIdentityDigest"] = Identity(native)
    };

    private static string[] SourceFingerprints(NativeLibraryLocations locations) =>
        [.. new[] { locations.ConfigurationPath, locations.CatalogPath, Path.Combine(locations.MusicRoot, "Album", "track-1.flac") }
            .Select(path => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))))];

    private static RegisteredNativeReplicaBaselineRead Read(NativeReplicaEnrollmentSnapshot approval, long offset) =>
        new(approval.Terms.AgreementId, approval.AgreementRevision, approval.ScopeDigest, offset);

    private static NativeReplicaEnrollmentDecision Approve(NativeReplicaEnrollmentSnapshot snapshot) =>
        new(Guid.NewGuid(), snapshot.AgreementRevision, snapshot.ScopeDigest, true);

    private static string Identity(long native) => native.ToString("X64", System.Globalization.CultureInfo.InvariantCulture);
    private static T Result<T>(HostOutcome<T> outcome) => Assert.IsType<HostOutcome<T>.Success>(outcome).Value;

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ReviewTime;
    }

    private sealed class Verifier : IHostAccessTokenVerifier
    {
        public ValueTask<AuthenticatedHostInstance?> VerifyAsync(string bearerToken, CancellationToken cancellationToken) =>
            ValueTask.FromResult<AuthenticatedHostInstance?>(bearerToken switch
            {
                "desktop" => Caller,
                "other" => new(Library, OtherDesktop),
                _ => null
            });
    }

    private sealed class ObservedCatalog(NativeLibraryLocations locations, string itemTitle = "Track one") : INativeLibraryWorker
    {
        public int Calls { get; private set; }
        public bool RejectFurtherCalls { get; set; }
        public Func<CancellationToken, Task>? BeforeInspection { get; set; }

        public async Task<NativeWorkerReply> ExecuteAsync(NativeWorkerRequest request, CancellationToken cancellationToken)
        {
            Assert.False(RejectFurtherCalls);
            Assert.Equal(NativeWorkerOperation.Inspect, request.Operation);
            Assert.Equal(locations, request.Locations);
            Assert.Null(request.Approval);
            Calls++;
            if (BeforeInspection is { } advance)
                await advance(cancellationToken);
            var album = new NativeEntityRecord(NativeEntityKind.Album, 21, "Album", "Artist", "Album", "Artist",
                null, null, "Rock", 2026, 0, 0, 0, Identity(21), []);
            var item = new NativeEntityRecord(NativeEntityKind.Item, 31, itemTitle, "Artist", "Album", "Artist",
                21, "Album/track-1.flac", "Rock", 2026, 1, 1, 90, Identity(31),
                [new("comments", NativeFieldKind.Text, new string('a', RegisteredNativeReplicaBaselineRoute.MaximumChunkBytes + 40))]);
            return new(NativeWorkerStatus.Success, Inspection: new(new("2.14.1", "3.13", Identity(1), true, true),
                new([], locations.MusicRoot, [], "copy", "MusicBrainz"), [album], [item]));
        }
    }
}
