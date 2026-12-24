using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Desktop.Bootstrap;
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
using static BeetsMan.Testing.NativeReplicaAssertions;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class RegisteredNativeReplicaBaselineIntegrationTests
{
    private const string PendingRelativePath = "Album/track-1.flac";
    private const string PendingItemTitle = "Pending item";
    private const string PendingAlbumTitle = "Pending album";
    private const string PendingAudioDigest = "3E7D0616FE3DFA6195DA3C907FC2BADA48427255D0BCDF94478430B2C7C1F8F8";
    private static readonly byte[] VerifiedPendingAudio = [0x46, 0x4c, 0x41, 0x43, 0x30, 0x31];
    private static readonly byte[] CorruptPendingAudio = [0x46, 0x4c, 0x41, 0x43, 0x30, 0x32];

    /// <summary>Opens the actual receiving beets file before media arrives and runs playback against independently verified audio.</summary>
    /// <remarks>2026-12-05: Bind both recorded Item/Album and singleton cases for FR-LIBRARYREPLICA-001#ac-native-pending-track through stock beets and authenticated HTTPS.</remarks>
    [Theory]
    [Trait("Category", "NativeDesktop")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StockRegisteredPendingItemAndAlbumExistBeforeVerifiedAudio(bool hasAlbum)
    {
        var token = TestContext.Current.CancellationToken;
        var scratch = Directory.CreateTempSubdirectory("beets-registered-stock-pending-");
        try
        {
            var sourceFiles = Prepare(scratch.FullName);
            var sourceWorker = new StockRepointOwner();
            var source = await SeedStockPendingSourceAsync(scratch.FullName, sourceFiles.Database, sourceFiles.Locations.MusicRoot,
                sourceWorker, hasAlbum, token);
            var originalSource = SourceFingerprints(source);
            var target = RegisteredDesktopFiles.Create(scratch.FullName, Desktop);
            using var store = LiteDbHostPlaylistStore.Open(sourceFiles.Database, false, new Clock());
            var approved = await ApproveRegisteredMetadataAsync(store, Desktop, Agreement, token);
            using var certificate = LoopbackHttpsFixture.CreateCertificate();
            var app = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
            app.Logging.ClearProviders();
            app.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, settings => settings.UseHttps(certificate)));
            var capture = new HostNativeReplicaBaseline(Library, source, sourceFiles.Stage, sourceWorker, store);
            app.Services.AddSingleton<IHostAccessTokenVerifier>(new Verifier());
            app.Services.AddSingleton<IHostNativeReplicaEnrollment>(store);
            app.Services.AddSingleton(capture);
            app.Services.AddSingleton(new HostRegisteredNativeReplicaAudio(Library, source.MusicRoot, capture, store));
            await using var web = app.Build();
            web.MapNativeReplicaEnrollment();
            web.MapRegisteredNativeBaseline();
            await web.StartAsync(token);
            var endpoint = new Uri(web.Urls.Single());
            using var handler = new CorruptFirstPendingRange(LoopbackHttpsFixture.CreateClientHandler(certificate));
            using var client = new HttpClient(handler, disposeHandler: false);
            var receiver = new StockPendingWorker();
            await InstallRegisteredMetadataBaselineAsync(target, receiver, client, endpoint, approved, token);
            await VerifyStockPendingReceiverAsync(target, receiver, client, endpoint, approved, handler, hasAlbum, token);
            Assert.Equal(originalSource, SourceFingerprints(source));
        }
        finally { scratch.Delete(recursive: true); }
    }

    private static async Task VerifyStockPendingReceiverAsync(RegisteredDesktopFiles target, StockPendingWorker receiving,
        HttpClient client, Uri endpoint, NativeReplicaEnrollmentSnapshot approved, CorruptFirstPendingRange corruption, bool hasAlbum,
        CancellationToken token)
    {
        using var desktop = LiteDbDesktopPlaylistStore.Open(target.Store, false);
        var authority = Assert.IsType<RegisteredNativeEditAuthority>(
            DesktopAccepted(await desktop.ReadRegisteredNativeEditAuthorityAsync(Library, Desktop, token)));
        var binding = authority.Binding;
        var locations = Locations(authority);
        var repository = (INativeLibraryBindingStore)desktop;
        var mappedItem = Assert.IsType<NativeEntityKey>(DesktopAccepted(await repository.ReadNativeEntityKeyAsync(
            Library, binding.LocalCatalogId, NativeEntityKind.Item, StableItem, token)));
        var mappedAlbum = DesktopAccepted(await repository.ReadNativeEntityKeyAsync(
            Library, binding.LocalCatalogId, NativeEntityKind.Album, StableAlbum, token));
        Assert.Equal(hasAlbum, mappedAlbum is not null);
        Assert.Empty(Directory.EnumerateFiles(target.Music, "*", SearchOption.AllDirectories));
        var bytesBeforeMedia = Sha(locations.CatalogPath);
        var independent = new StockRepointOwner();
        var snapshot = await independent.InspectAsync(locations, token);
        var native = Assert.Single(snapshot.Items);
        var album = hasAlbum ? Assert.Single(snapshot.Albums) : null;
        if (!hasAlbum)
            Assert.Empty(snapshot.Albums);
        Assert.Equal((mappedItem.NativeKey, mappedItem.NativeIdentityDigest, mappedAlbum?.NativeKey, PendingRelativePath),
            (native.NativeKey, native.IdentityDigest, native.AlbumNativeKey, native.RelativeAudioPath));
        Assert.Equal(mappedAlbum?.NativeIdentityDigest, album?.IdentityDigest);

        var reader = new LiteDbCatalogReader(desktop, Library, target.Music, () => true);
        using var configuration = new NativeDesktopConfiguration(new(desktop.StoreId, Library, desktop.StoreId, target.Music),
            desktop, independent, reader, Desktop);
        var activation = DesktopAccepted(await configuration.OpenAsync(token));
        Assert.True(activation.Active);
        Assert.Equal(binding, activation.Binding);
        var output = new PendingPlayback(reader);
        var session = Guid.NewGuid();
        var entry = new QueueEntry(Guid.NewGuid(), StableItem);
        var player = new PlaybackSessionHandlers(new(session, 0, new(0, [entry], false), PlaybackCapabilities.Transport, TransportStatus.Stopped),
            DeckId.A, output);
        var identity = new RequestContext(Guid.NewGuid(), Desktop);
        var before = await TryPendingPlaybackAsync(reader, player, output, new(session, entry.EntryId), identity, token);

        var secret = new MetadataToken(Desktop);
        var media = new RegisteredNativeReplicaAudioWorkspace(desktop,
            new HttpRegisteredNativeReplicaEnrollmentHost(client, endpoint, Library, Desktop, secret),
            new HttpRegisteredNativeReplicaAudioHost(client, endpoint, Library, Desktop, secret), target.Stage);
        var download = new RegisteredNativeReplicaAudioHandlers(Library, Desktop, media);
        var command = new StartRegisteredNativeReplicaAudio(approved, authority.Access.SnapshotId, binding.LocalCatalogId);
        var context = new CommandContext(identity, Guid.NewGuid());
        var destination = Path.Combine(target.Music, "Album", "track-1.flac");
        var rejected = Assert.IsType<Outcome<RegisteredNativeReplicaAudioProgress>.DependencyFailure>(
            await download.HandleAsync(command, context, token));
        Assert.Equal("native-replica-audio-range-mismatch", rejected.Code);
        Assert.Equal(1, corruption.ReplacedRanges);
        Assert.False(File.Exists(destination));
        var corrupt = await TryPendingPlaybackAsync(reader, player, output, new(session, entry.EntryId), identity, token);
        var earlierDispatches = output.Paths.Count;

        var finished = DesktopAccepted(await download.HandleAsync(command, context, token));
        Assert.True(finished.AudioComplete);
        var published = Assert.Single(finished.Files);
        Assert.Equal(NativeReplicaMediaStatus.Complete, published.Status);
        var played = await TryPendingPlaybackAsync(reader, player, output, new(session, entry.EntryId), identity, token);
        Assert.Equal(destination, Assert.Single(output.Paths));
        Assert.Equal(VerifiedPendingAudio, await File.ReadAllBytesAsync(destination, token));
        var finalCatalog = await independent.InspectAsync(locations, token);
        Assert.Equal(native.IdentityDigest, Assert.Single(finalCatalog.Items).IdentityDigest);
        Assert.Equal(bytesBeforeMedia, Sha(locations.CatalogPath));
        var provisioned = Assert.Single(receiving.Accepted);
        Assert.Equal(binding.LocalCatalogId, provisioned.LocalCatalogId);
        var appliedItem = Assert.Single(provisioned.Records, row => row.Kind == NativeEntityKind.Item);
        var appliedAlbum = provisioned.Records.SingleOrDefault(row => row.Kind == NativeEntityKind.Album);
        Assert.Equal((StableItem, mappedItem.NativeIdentityDigest), (appliedItem.StableEntityId, appliedItem.IdentityDigest));
        Assert.Equal(mappedAlbum?.StableEntityId, appliedAlbum?.StableEntityId);
        var catalog = binding.LocalCatalogId.ToString("D");
        var stable = StableItem.ToString("D");
        var placeholders = DesktopAccepted(await desktop.ReadAsync(db =>
            new Outcome<int>.Success(db.GetCollection<BsonDocument>("catalog_tracks").Count()), token));
        MetadataMayPrecedeAudio(new(catalog, stable, checked((int)native.NativeKey), checked((int?)native.AlbumNativeKey),
                before, corrupt, played, Sha(destination), [new(provisioned.LocalCatalogId.ToString("D"),
                    appliedItem.StableEntityId.ToString("D"), checked((int)appliedItem.NativeKey), checked((int?)appliedAlbum?.NativeKey))],
                native.Title, album?.Title, placeholders, earlierDispatches, output.Paths.Count - earlierDispatches),
            catalog, stable, PendingAudioDigest, checked((int)mappedItem.NativeKey), checked((int?)mappedAlbum?.NativeKey));
    }

    private static async Task<NativeLibraryLocations> SeedStockPendingSourceAsync(string root, string store, string music, StockRepointOwner worker,
        bool hasAlbum, CancellationToken token)
    {
        var stage = Directory.CreateDirectory(Path.Combine(root, "stock-pending-source")).FullName;
        var key = new NativeReplicaOperationKey(Library, Guid.NewGuid(), Operator, Guid.NewGuid());
        var locations = new NativeLibraryLocations(Path.Combine(stage, "beets.yaml"), NativeReplicaProvisioning.CatalogPath(stage, key, Library), music);
        await WriteRepointConfigAsync(locations, "album/$track", token);
        var entry = new NativeReplicaBaselineEntry(StableItem, hasAlbum ? StableAlbum : null,
            new(NativeEntityKind.Item, 2, PendingItemTitle, "Artist", hasAlbum ? PendingAlbumTitle : string.Empty,
                hasAlbum ? "Artist" : string.Empty, hasAlbum ? 14 : null, PendingRelativePath, "Rock", 2026, 1, 1, 1,
                new string('B', 64), []));
        var album = new NativeReplicaBaselineEntry(StableAlbum, null, new(NativeEntityKind.Album, 14, PendingAlbumTitle, "Artist", PendingAlbumTitle, "Artist",
            null, null, "Rock", 2026, 0, 0, 0, new string('A', 64), []));
        var intent = new NativeReplicaProvisioningIntent(1, key, Library, new string('D', 64), 43, stage, locations,
            hasAlbum ? [album, entry] : [entry]);
        _ = await worker.RequireAsync(new(NativeWorkerOperation.ProvisionReplicaBaseline, locations,
            Baseline: new(intent, NativeReplicaProvisioning.ComputeDigest(intent))), token);
        var native = await worker.InspectAsync(locations, token);
        using var app = new LiteDatabase(store);
        var mappings = app.GetCollection<BsonDocument>("native_entity_keys");
        var observedItem = Assert.Single(native.Items);
        Update(StableItem, observedItem);
        if (hasAlbum)
            Update(StableAlbum, Assert.Single(native.Albums));
        else
            Assert.True(mappings.Delete(Key(StableAlbum, NativeEntityKind.Album, 14)["_id"]));
        Assert.Equal(PendingAudioDigest, Sha(Path.Combine(music, "Album", "track-1.flac")));
        return locations;

        void Update(Guid stable, NativeEntityRecord record)
        {
            var row = Key(stable, record.Kind, record.NativeKey);
            row["NativeIdentityDigest"] = record.IdentityDigest;
            Assert.True(mappings.Update(row));
        }
    }

    private static async Task<string> TryPendingPlaybackAsync(LiteDbCatalogReader reader, PlaybackSessionHandlers player,
        PendingPlayback output, PlayQueueEntry play, RequestContext identity, CancellationToken token)
    {
        var before = output.Paths.Count;
        var state = await player.HandleAsync(play, new(identity, Guid.NewGuid()), token);
        var media = DesktopAccepted(await reader.ResolveTrackAsync(StableItem, token));
        if (media.Availability == TrackAvailability.Pending)
        {
            Assert.Null(media.FullPath);
            Assert.IsType<Outcome<PlaybackState>.Invalid>(state);
            Assert.Equal(before, output.Paths.Count);
            return "pending";
        }
        Assert.Equal(TrackAvailability.Downloaded, media.Availability);
        Assert.Equal(StableItem, DesktopAccepted(state).ActiveTrackId);
        Assert.Equal(TransportStatus.Playing, DesktopAccepted(state).Status);
        Assert.Equal(before + 1, output.Paths.Count);
        return "playable";
    }

    private sealed class StockPendingWorker : INativeLibraryWorker
    {
        private readonly StockRepointOwner actual = new();
        internal List<NativeReplicaBaselineReadback> Accepted { get; } = [];

        public async Task<NativeWorkerReply> ExecuteAsync(NativeWorkerRequest request, CancellationToken token)
        {
            var reply = await actual.ExecuteAsync(request, token);
            if (request.Operation == NativeWorkerOperation.ProvisionReplicaBaseline && reply is { Status: NativeWorkerStatus.Success, Baseline: { } result })
                Accepted.Add(result);
            return reply;
        }
    }

    private sealed class CorruptFirstPendingRange(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        internal int ReplacedRanges { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = await base.SendAsync(request, token);
            if (ReplacedRanges != 0 || !response.IsSuccessStatusCode ||
                request.RequestUri?.AbsolutePath.EndsWith("/range", StringComparison.Ordinal) != true)
                return response;
            var json = RegisteredNativeReplicaAudioJson.Default;
            var accepted = Assert.IsType<NativeReplicaMediaRange>(await response.Content.ReadFromJsonAsync(json.NativeReplicaMediaRange, token));
            Assert.Equal(VerifiedPendingAudio, accepted.Bytes);
            Assert.Equal(PendingAudioDigest, accepted.Sha256);
            ReplacedRanges++;
            response.Content.Dispose();
            response.Content = JsonContent.Create(accepted with { Bytes = [.. CorruptPendingAudio] }, json.NativeReplicaMediaRange);
            return response;
        }
    }

    private sealed class PendingPlayback(LiteDbCatalogReader reader) : IPlaybackTransportTarget
    {
        private DeckState? current;
        internal List<string> Paths { get; } = [];

        public async Task<Outcome<DeckState>> ChangeAsync(DeckId deck, Guid track, TimeSpan? position, TransportStatus status, CancellationToken token)
        {
            if (position is not { } at)
                return await ReadAsync(deck, track, token);
            var media = DesktopAccepted(await reader.ResolveTrackAsync(track, token));
            if (media is not (TrackAvailability.Downloaded, { } path))
                return new Outcome<DeckState>.Invalid([new("track-not-available")]);
            Paths.Add(path);
            return new Outcome<DeckState>.Success(current = new(deck, track, at, TimeSpan.FromSeconds(1), status, true, 1));
        }

        public Task<Outcome<DeckState>> ReadAsync(DeckId deck, Guid track, CancellationToken token) =>
            Task.FromResult<Outcome<DeckState>>(current is { } state
                ? new Outcome<DeckState>.Success(state) : new Outcome<DeckState>.Invalid([new("deck-not-loaded")]));

        public Task<Outcome<DeckState>> SeekAsync(DeckId deck, Guid track, TimeSpan position, CancellationToken token) =>
            Task.FromResult<Outcome<DeckState>>(new Outcome<DeckState>.Invalid([new("seek-outside-fixture")]));
    }
}
