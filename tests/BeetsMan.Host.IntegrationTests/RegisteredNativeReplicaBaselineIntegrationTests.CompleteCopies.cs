using System.Collections.Immutable;
using System.Net;
using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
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
    private static readonly Guid SingletonTrack = Guid.Parse("3d35a9f4-83cc-4220-be87-eb09e315cb49");
    private const string FirstCopyPath = "artist/track-1.flac";
    private const string SecondCopyPath = "artist/track-2.flac";
    private static readonly byte[] FirstCopyBytes = [11, 12, 13];
    private static readonly byte[] SecondCopyBytes = [21, 22, 23];
    private static readonly byte[] PrivateCopyBytes = [90, 91, 92];

    /// <summary>Reopens and edits two stock Registered desktops offline before reconciling both authored streams.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-full-replica binds the approved album, singleton, audio and listener records to real owner stores and HTTPS.</remarks>
    /// <remarks>2026-12-26: FR-LIBRARYREPLICA-001#ac-full-replica compares offline playback paths as native absolute paths while preserving portable paths in the independent catalog assertions.</remarks>
    [Fact]
    public async Task RegisteredCompleteWritableCopiesBindApprovedOfflineScenario()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        var token = deadline.Token;
        var root = Directory.CreateTempSubdirectory("beets-registered-complete-copies-");
        try
        {
            var files = Prepare(root.FullName);
            var privateMusic = Directory.CreateDirectory(Path.Combine(root.FullName, "foreign-music")).FullName;
            var privateFile = Path.Combine(privateMusic, "private.flac");
            await File.WriteAllBytesAsync(privateFile, PrivateCopyBytes, token);
            var original = new StockRepointOwner();
            var source = await SeedCompleteRegisteredCatalogAsync(root.FullName, files.Database, files.Locations.MusicRoot, original, token);
            var left = RegisteredDesktopFiles.Create(root.FullName, Desktop);
            var right = RegisteredDesktopFiles.Create(root.FullName, OtherDesktop);
            using var host = LiteDbHostPlaylistStore.Open(files.Database, false, new Clock());
            var leftApproval = await ApproveRegisteredMetadataAsync(host, Desktop, Agreement, token);
            var rightApproval = await ApproveRegisteredMetadataAsync(host, OtherDesktop, Guid.NewGuid(), token);
            using var certificate = LoopbackHttpsFixture.CreateCertificate();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, options => options.UseHttps(certificate)));
            var baseline = new HostNativeReplicaBaseline(Library, source, files.Stage, original, host);
            builder.Services.AddSingleton<IHostAccessTokenVerifier>(new Verifier());
            builder.Services.AddSingleton<IHostNativeReplicaEnrollment>(host);
            builder.Services.AddSingleton(baseline);
            builder.Services.AddSingleton(new HostRegisteredNativeReplicaAudio(Library, source.MusicRoot, baseline, host));
            builder.Services.AddSingleton(new HostRegisteredNativeEdits(Library, source, original, host));
            await using var web = builder.Build();
            web.MapNativeReplicaEnrollment();
            web.MapRegisteredNativeBaseline();
            web.MapRegisteredNativeEdits();
            await web.StartAsync(token);
            var endpoint = new Uri(web.Urls.Single());
            using var client = new HttpClient(LoopbackHttpsFixture.CreateClientHandler(certificate));

            var leftBaseline = await InstallCompleteRegisteredCopyAsync(left, Desktop, leftApproval, client, endpoint, token);
            var rightBaseline = await InstallCompleteRegisteredCopyAsync(right, OtherDesktop, rightApproval, client, endpoint, token);
            Assert.NotEqual(leftBaseline.LocalCatalog, rightBaseline.LocalCatalog);
            var leftOffline = await EditCompleteRegisteredCopyOfflineAsync(left, Desktop, StableItem, "Track one from source", token);
            var rightOffline = await EditCompleteRegisteredCopyOfflineAsync(right, OtherDesktop, SingletonTrack, "Track two from receiver", token);
            var playlist = Assert.IsType<PlaylistSavedReceipt>(rightOffline.Playlist);
            Assert.Null(Result(await host.ReadPlaylistAsync(Library, playlist.PlaylistId, token)));

            using var leftStore = LiteDbDesktopPlaylistStore.Open(left.Store, false);
            using var rightStore = LiteDbDesktopPlaylistStore.Open(right.Store, false);
            var leftOwner = await OpenCompleteRegisteredOwnerAsync(leftStore, left, Desktop, token);
            var rightOwner = await OpenCompleteRegisteredOwnerAsync(rightStore, right, OtherDesktop, token);
            var deliveryLabels = await ObserveCompleteRegisteredDeliveriesAsync(certificate, endpoint, leftStore, leftOwner,
                rightStore, rightOwner, rightOffline.PlayId, playlist.PlaylistId, token);

            var favorite = DesktopAccepted(await rightOwner.Routes.QueryAsync(new GetFavorite(StableItem), rightOwner.Request, token));
            var listening = Assert.Single(DesktopAccepted(await leftOwner.Routes.QueryAsync(new GetListeningHistory(10), leftOwner.Request, token)));
            var remotePlaylist = DesktopAccepted(await leftOwner.Playlists.ReadAsync(playlist.PlaylistId, token));
            Assert.True(favorite.IsFavorite);
            Assert.Equal(rightOffline.PlayId, listening.PlayId);
            Assert.Equal(new[] { SingletonTrack, StableItem, SingletonTrack }, remotePlaylist.Entries.Select(entry => entry.TrackId));
            Assert.Equal(rightOffline.PlaylistEntries, remotePlaylist.Entries.Select(entry => entry.EntryId));
            Assert.Equal(new Guid?[] { null, StableAlbum, null }, remotePlaylist.Entries.Select(entry => entry.AlbumContextId));

            var finalLeft = await CompleteNativeTitlesAsync(leftOwner, token);
            var finalRight = await CompleteNativeTitlesAsync(rightOwner, token);
            var finalHost = await original.InspectAsync(source, token);
            Assert.Equal(finalLeft, finalHost.Items.OrderBy(record => record.RelativeAudioPath, StringComparer.Ordinal).Select(record => record.Title));
            Assert.Equal(leftBaseline.Digests, CopyAudioDigests(left.Music));
            Assert.Equal(rightBaseline.Digests, CopyAudioDigests(right.Music));
            var legacyRows = leftOffline.NativeShadowRows + rightOffline.NativeShadowRows;
            var privateHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(privateFile, token)));
            CompleteWritableCopies(new("registered-host", [leftOffline.Inventory, rightOffline.Inventory],
                    deliveryLabels, finalLeft,
                    [$"private.flac:{privateHash}"], leftOffline.RemoteRequests + rightOffline.RemoteRequests, legacyRows,
                    leftOffline.TitleAccepted, rightOffline.TitleAccepted, leftOffline.HostWriteAccepted || rightOffline.HostWriteAccepted,
                    finalRight, string.Join(',', remotePlaylist.Entries.Select(entry => CompleteTrackName(entry.TrackId))),
                    favorite.IsFavorite ? "track-1" : string.Empty, CompleteTrackName(listening.TrackId),
                    [leftOffline.Output, rightOffline.Output], leftOffline.UnapprovedEditDenied && rightOffline.UnapprovedEditDenied),
                "registered-host", [leftBaseline.Copy, rightBaseline.Copy],
                ["desktop-title", "desktop-favorite", "receiver-title", "host-playlist-order", "host-history"],
                ["Track one from source", "Track two from receiver"],
                [$"private.flac:{Convert.ToHexString(SHA256.HashData(PrivateCopyBytes))}"],
                [new("source-a", "track-1", Path.GetFullPath(FirstCopyPath, left.Music)),
                    new("receiver", "track-2", Path.GetFullPath(SecondCopyPath, right.Music))]);
        }
        finally { root.Delete(recursive: true); }
    }

    private static string CompleteTrackName(Guid track) => track == StableItem ? "track-1" : track == SingletonTrack ? "track-2" : "foreign";

    private static string[] CopyAudioDigests(string music) => new[] { FirstCopyPath, SecondCopyPath }
        .Select(path => Sha(Path.Combine(music, path))).ToArray();

    private sealed record CompleteBaseline(DesktopReplica Copy, string LocalCatalog, string[] Digests);

    private sealed record CompleteOffline(DesktopReplica Inventory, ReplicaPlaybackCall Output, bool TitleAccepted,
        bool UnapprovedEditDenied, bool HostWriteAccepted, int RemoteRequests, int NativeShadowRows, Guid PlayId,
        PlaylistSavedReceipt? Playlist, Guid[] PlaylistEntries);

    private static async Task<CompleteBaseline> InstallCompleteRegisteredCopyAsync(RegisteredDesktopFiles files, Guid instance,
        NativeReplicaEnrollmentSnapshot approved, HttpClient client, Uri endpoint, CancellationToken token)
    {
        var worker = new StockRepointOwner();
        await InstallRegisteredMetadataBaselineAsync(files, worker, client, endpoint, approved, token);
        using var desktop = LiteDbDesktopPlaylistStore.Open(files.Store, false);
        var authority = Assert.IsType<RegisteredNativeEditAuthority>(DesktopAccepted(await desktop.ReadRegisteredNativeEditAuthorityAsync(Library, instance, token)));
        var binding = authority.Binding;
        var physical = Locations(authority);
        Assert.Empty(Directory.EnumerateFiles(files.Music, "*", SearchOption.AllDirectories));
        var access = new MetadataToken(instance);
        var audio = new RegisteredNativeReplicaAudioWorkspace(desktop, new HttpRegisteredNativeReplicaEnrollmentHost(client, endpoint, Library, instance, access),
            new HttpRegisteredNativeReplicaAudioHost(client, endpoint, Library, instance, access), files.Stage);
        var download = new RegisteredNativeReplicaAudioHandlers(Library, instance, audio);
        DesktopAccepted(await download.HandleAsync(new StartRegisteredNativeReplicaAudio(approved, authority.Access.SnapshotId, binding.LocalCatalogId),
            new(new(Guid.NewGuid(), instance), Guid.NewGuid()), token));

        var ids = DesktopAccepted(await ((INativeLibraryBindingStore)desktop).ReadNativeEntityKeysAsync(Library, binding.LocalCatalogId, token));
        var album = Assert.Single(ids, key => key.EntityKind == NativeEntityKind.Album && key.StableEntityId == StableAlbum);
        var first = Assert.Single(ids, key => key.EntityKind == NativeEntityKind.Item && key.StableEntityId == StableItem);
        var second = Assert.Single(ids, key => key.EntityKind == NativeEntityKind.Item && key.StableEntityId == SingletonTrack);
        Assert.Equal(3, ids.Length);
        var opened = await worker.InspectAsync(physical, token);
        Assert.Equal(2, opened.Items.Length);
        Assert.Equal(album.NativeKey, Assert.Single(opened.Albums).NativeKey);
        var albumKey = checked((int)album.NativeKey);
        var exactDigests = new[] { FirstCopyBytes, SecondCopyBytes }.Select(bytes => Convert.ToHexString(SHA256.HashData(bytes))).ToArray();
        Assert.Equal(exactDigests, CopyAudioDigests(files.Music));
        var catalogKey = binding.LocalCatalogId.ToString();
        var expected = new DesktopReplica(CompleteDeviceName(instance), files.Music, catalogKey, true,
            [new("track-1", checked((int)first.NativeKey), FirstCopyPath, exactDigests[0], "Track one", albumKey),
                new("track-2", checked((int)second.NativeKey), SecondCopyPath, exactDigests[1], "Track two")],
            [new("album-1", albumKey, "First record", "Independent artist", 1984)], ["track-1", "track-2"]);
        return new(expected, catalogKey, exactDigests);
    }

    private static async Task<CompleteOffline> EditCompleteRegisteredCopyOfflineAsync(RegisteredDesktopFiles files, Guid instance,
        Guid editTrack, string title, CancellationToken token)
    {
        CompleteOffline result;
        using var disconnected = new CompleteCopyDisconnectedHost();
        using var client = new HttpClient(disconnected);
        using (var desktop = LiteDbDesktopPlaylistStore.Open(files.Store, false))
        {
            var owner = await OpenCompleteRegisteredOwnerAsync(desktop, files, instance, token, client);
            var routes = owner.Routes;
            var request = owner.Request;
            var binding = owner.Binding;
            var inventory = await ObserveCompleteNativeCopyAsync(owner, instance, token);
            var output = new PendingPlayback(owner.Reader);
            var entry = new QueueEntry(Guid.NewGuid(), editTrack);
            var session = Guid.NewGuid();
            var player = new PlaybackSessionHandlers(new(session, 0, new(0, [entry], false), PlaybackCapabilities.Transport, TransportStatus.Stopped),
                DeckId.A, output);
            var playing = DesktopAccepted(await player.HandleAsync(new PlayQueueEntry(session, entry.EntryId), Command(), token));
            Assert.Equal(editTrack, playing.ActiveTrackId);
            Assert.Equal(TransportStatus.Playing, playing.Status);
            var playable = new ReplicaPlaybackCall(CompleteDeviceName(instance), CompleteTrackName(editTrack), Assert.Single(output.Paths));

            DesktopAccepted(await routes.SendAsync(new SetLibraryBatchMode(true, 0), Command(), token));
            var original = DesktopAccepted(await routes.QueryAsync(new GetTrackTags(editTrack), request, token));
            var proposed = new EditTrackTags(editTrack, ImmutableDictionary<string, string?>.Empty.Add("title", title), original.CatalogRevision);
            Assert.NotNull(DesktopAccepted(await routes.SendAsync(proposed, Command(), token)).LocalBatch);
            var review = DesktopAccepted(await routes.QueryAsync(new GetLibraryBatchReview(), request, token));
            var denied = await routes.SendAsync(new CommitLibraryBatch(new(review.Version, Guid.NewGuid())), Command(), token);
            Assert.IsType<Outcome<LibraryBatchCommitReceipt>.Conflict>(denied);
            Assert.Equal(inventory.Tracks.Select(item => item.Title), await CompleteNativeTitlesAsync(owner, token));
            DesktopAccepted(await routes.SendAsync(new CommitLibraryBatch(new(review.Version, review.ReviewId!.Value), KeepModeEnabled: false), Command(), token));
            var owned = DesktopAccepted(await desktop.ReadRegisteredNativeEditOutboundAsync(owner.Authority, token));
            Assert.NotNull(owned);
            Assert.Equal((editTrack, title), (owned.Approval.Intent.StableEntityId, owned.Readback.Record?.Title));
            var titleAccepted = (await CompleteNativeTitlesAsync(owner, token)).Contains(title, StringComparer.Ordinal);

            PlaylistSavedReceipt? playlist = null;
            Guid[] playlistEntries = [];
            var playId = Guid.NewGuid();
            if (instance == Desktop)
            {
                DesktopAccepted(await routes.SendAsync(new SetFavorite(StableItem, true, 0), Command(), token));
                Assert.True(DesktopAccepted(await routes.QueryAsync(new GetFavorite(StableItem), request, token)).IsFavorite);
            }
            else
            {
                var playlistSession = new PlaylistDraftSource.QueueSnapshot(session, 1, [SingletonTrack, StableItem, SingletonTrack])
                    { AlbumContexts = [null, StableAlbum, null] };
                var draft = DesktopAccepted(await routes.SendAsync(new CreatePlaylistDraft(playlistSession), Command(), token));
                playlist = DesktopAccepted(await routes.SendAsync(new SavePlaylist(draft.DraftId, "Offline ordered copy", draft.Revision, null), Command(), token));
                playlistEntries = draft.Entries.Select(item => item.EntryId).ToArray();
                var observed = new RecordPlay(playId, SingletonTrack, ReviewTime.AddMinutes(5));
                var checkpoint = new PlaybackCheckpoint(session, 1, 1, [entry], entry.EntryId, TimeSpan.Zero, false, RepeatMode.Off,
                    ActivePlay: new(observed.PlayId, observed.TrackId, entry.EntryId), WasPlaying: true);
                Assert.Equal(checkpoint, DesktopAccepted(await desktop.SaveCheckpointWithPlayAsync(checkpoint, 0,
                    new LibraryRecordScope(Library, instance), observed, token)));
            }

            var hostOnly = await routes.SendAsync(new InitializeHostLibrary(Library,
                    new(binding.CatalogPath, binding.MusicRoot, "$title", ImmutableDictionary<string, string>.Empty, [], binding.ConfigPath), 0),
                Command(), token);
            Assert.Equal("beets-library-host-unavailable", Assert.IsType<Outcome<HostLibraryState>.DependencyFailure>(hostOnly).Code);
            result = new(inventory, playable, titleAccepted, denied is not Outcome<LibraryBatchCommitReceipt>.Success,
                hostOnly is Outcome<HostLibraryState>.Success, disconnected.Requests, 0, playId, playlist, playlistEntries);

            CommandContext Command() => new(request, Guid.NewGuid());
        }
        using var reopened = new LiteDatabase(files.Store);
        return result with { NativeShadowRows = reopened.GetCollection<BsonDocument>("catalog_tracks").Count() };
    }

    /// <summary>Reads the stock replica and checks each playable file against its portable catalog entry.</summary>
    /// <remarks>2026-12-26: FR-LIBRARYREPLICA-001#ac-full-replica and TEST-LIBRARYREPLICA-001#ac-mock-then-bind check the catalog relative path and its resolved native playback path independently before reading the digest.</remarks>
    private static async Task<DesktopReplica> ObserveCompleteNativeCopyAsync(CompleteRegisteredOwner owner, Guid instance, CancellationToken token)
    {
        var observed = await owner.Worker.InspectAsync(Locations(owner.Authority), token);
        var album = Assert.Single(observed.Albums);
        var tracks = new List<NativeTrack>();
        var playable = new List<string>();
        foreach (var track in new[] { StableItem, SingletonTrack })
        {
            var media = DesktopAccepted(await owner.Reader.ResolveTrackAsync(track, token));
            var expectedPath = track == StableItem ? FirstCopyPath : SecondCopyPath;
            var record = Assert.Single(observed.Items, row => row.RelativeAudioPath == expectedPath);
            var name = CompleteTrackName(track);
            var path = Assert.IsType<string>(media.FullPath);
            // TEST-LIBRARYREPLICA-001: The catalog check above expects the portable path; the reader returns a native full path.
            Assert.Equal(Path.GetFullPath(expectedPath, owner.Binding.MusicRoot), path);
            if (media.Availability == TrackAvailability.Downloaded) playable.Add(name);
            tracks.Add(new(name, checked((int)record.NativeKey), record.RelativeAudioPath!, Sha(path), record.Title,
                record.AlbumNativeKey is { } reference ? checked((int)reference) : null));
        }
        using var ownedCatalog = File.Open(owner.Binding.CatalogPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        return new(CompleteDeviceName(instance), owner.Binding.MusicRoot, owner.Binding.LocalCatalogId.ToString(), ownedCatalog.CanWrite,
            [.. tracks], [new("album-1", checked((int)album.NativeKey), album.Title, album.Artist, album.Year)], [.. playable]);
    }

    private static async Task<CompleteRegisteredOwner> OpenCompleteRegisteredOwnerAsync(LiteDbDesktopPlaylistStore desktop,
        RegisteredDesktopFiles files, Guid instance, CancellationToken token, HttpClient? disconnectedClient = null)
    {
        var authority = Assert.IsType<RegisteredNativeEditAuthority>(
            DesktopAccepted(await desktop.ReadRegisteredNativeEditAuthorityAsync(Library, instance, token)));
        var scope = new LibraryBatchScope(Library, instance);
        var worker = new StockRepointOwner();
        var reader = new LiteDbCatalogReader(desktop, Library, files.Music, () => true, batchScope: scope);
        using var activation = new NativeDesktopConfiguration(new(desktop.StoreId, Library, desktop.StoreId, files.Music), desktop, worker, reader, instance);
        Assert.Equal(authority.Binding, DesktopAccepted(await activation.OpenAsync(token)).Binding);
        var fallback = new MetadataLegacyDenied();
        var batch = new LibraryBatchHandlers(scope, desktop, fallback, nativePublisher: new NativeLocalBatchPublisher(desktop, worker, fallback));
        var legacy = new LegacyPlaylistsDenied();
        var playlists = new RegisteredNativeCatalogPlaylists(desktop, Library, instance, legacy, legacy,
            scope => reader.UsesNativeSelection(scope.LocalCatalogId, scope.AgreementId, scope.SnapshotId));
        var listeners = new LibraryListenerHandlers(new(Library, instance), new RegisteredNativeListenerRecords(desktop, reader), batch,
            () => reader.HasRegisteredNativeSelection);
        var dispatcher = new RequestDispatcher.Builder();
        batch.Register(dispatcher);
        new PlaylistWorkspaceHandlers(playlists, playlists, playlists, playlists, instance, batch).Register(dispatcher);
        listeners.RegisterListenerCommands(dispatcher);
        new HostLibrarySetupHandlers(Library, instance, null).Register(dispatcher);
        if (disconnectedClient is not null)
        {
            var disconnected = new HttpImportIntakeHost(disconnectedClient, new Uri("https://registered-desktop-offline.invalid/"), Library, new MetadataToken(instance));
            new ImportIntakeHandlers(Library, null, disconnected, batch, reader,
                new RegisteredNativeTrackCommands(desktop, reader, worker, scope, batch)).Register(dispatcher);
        }
        return new(dispatcher.Build(), worker, reader, authority, playlists, new(Guid.NewGuid(), instance));
    }

    private sealed record CompleteRegisteredOwner(RequestDispatcher Routes, StockRepointOwner Worker, LiteDbCatalogReader Reader,
        RegisteredNativeEditAuthority Authority, RegisteredNativeCatalogPlaylists Playlists, RequestContext Request)
    {
        internal NativeLibraryBinding Binding => Authority.Binding;
    }

    private sealed class CompleteCopyDisconnectedHost : HttpMessageHandler
    {
        internal int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromException<HttpResponseMessage>(new HttpRequestException("The desktop is offline in this fixture."));
        }
    }

    private static string CompleteDeviceName(Guid instance) => instance == Desktop ? "source-a" : "receiver";

    private static async Task<string[]> CompleteNativeTitlesAsync(CompleteRegisteredOwner owner, CancellationToken token) =>
        [.. (await owner.Worker.InspectAsync(Locations(owner.Authority), token)).Items.OrderBy(record => record.RelativeAudioPath, StringComparer.Ordinal)
            .Select(record => record.Title)];

    private static async Task CatchUpCompleteCopyAsync(LiteDbDesktopPlaylistStore desktop, INativeLibraryWorker worker,
        HttpRegisteredNativeEditsHost transport, Guid instance, CancellationToken token)
    {
        for (var step = 0; step < 5; step++)
            DesktopAccepted(await CatchUpRegisteredAsync(desktop, worker, transport, instance, token));
    }

    private static async Task<NativeLibraryLocations> SeedCompleteRegisteredCatalogAsync(string root, string hostDb, string music,
        StockRepointOwner worker, CancellationToken token)
    {
        File.Delete(Path.Combine(music, "Album", "track-1.flac"));
        var artist = Directory.CreateDirectory(Path.Combine(music, "artist"));
        await File.WriteAllBytesAsync(Path.Combine(artist.FullName, "track-1.flac"), FirstCopyBytes, token);
        await File.WriteAllBytesAsync(Path.Combine(artist.FullName, "track-2.flac"), SecondCopyBytes, token);
        var stage = Directory.CreateDirectory(Path.Combine(root, "complete-source-catalog")).FullName;
        var key = new NativeReplicaOperationKey(Library, Guid.NewGuid(), Operator, Guid.NewGuid());
        var locations = new NativeLibraryLocations(Path.Combine(stage, "beets.yaml"), NativeReplicaProvisioning.CatalogPath(stage, key, Library), music);
        await WriteRepointConfigAsync(locations, "artist/$track", token);
        NativeReplicaBaselineEntry[] records =
        [
            new(StableAlbum, null, new(NativeEntityKind.Album, 101, "First record", "Independent artist", "First record", "Independent artist",
                null, null, "Rock", 1984, 0, 0, 0, new string('A', 64), [])),
            new(StableItem, StableAlbum, new(NativeEntityKind.Item, 11, "Track one", "Independent artist", "First record", "Independent artist",
                101, FirstCopyPath, "Rock", 1984, 1, 1, 90, new string('B', 64), [])),
            new(SingletonTrack, null, new(NativeEntityKind.Item, 19, "Track two", "Independent artist", "", "", null,
                SecondCopyPath, "Rock", 1985, 2, 1, 90, new string('C', 64), []))
        ];
        var intent = new NativeReplicaProvisioningIntent(1, key, Library, new string('D', 64), 43, stage, locations, records);
        var actual = Assert.IsType<NativeReplicaBaselineReadback>((await worker.RequireAsync(new(NativeWorkerOperation.ProvisionReplicaBaseline, locations,
            Baseline: new(intent, NativeReplicaProvisioning.ComputeDigest(intent))), token)).Baseline);
        using var store = new LiteDatabase(hostDb);
        var keys = store.GetCollection<BsonDocument>("native_entity_keys");
        foreach (var item in actual.Records)
        {
            var row = Key(item.StableEntityId, item.Kind, item.NativeKey);
            row["NativeIdentityDigest"] = item.IdentityDigest;
            keys.Upsert(row);
        }
        return locations;
    }
}
