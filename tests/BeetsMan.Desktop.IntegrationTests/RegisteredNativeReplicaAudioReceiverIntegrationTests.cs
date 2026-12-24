using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Host.Contracts.V1;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class RegisteredNativeReplicaBaselineReceiverIntegrationTests
{
    /// <summary>Publishes registered audio only after the exact staged metadata and file bytes independently verify.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume and ac-native-pending-track preserve the starting metadata checkpoint while file acquisition resumes.</remarks>
    [Fact]
    public async Task RegisteredAudioResumesItsDurablePrefixAndRetainsVerifiedFilesOnRevocation()
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("beets-registered-audio-receiver-");
        try
        {
            var database = Path.Combine(folder.FullName, "desktop.db");
            var stage = Directory.CreateDirectory(Path.Combine(folder.FullName, "private")).FullName;
            var receiving = Directory.CreateDirectory(Path.Combine(folder.FullName, "music")).FullName;
            const string relative = "album/track-1.flac";
            var destination = Path.Combine(receiving, "album", "track-1.flac");
            var terms = new NativeReplicaEnrollmentTerms(1, Library, Agreement, Desktop, Operator, Library, 4, true, true);
            var enrollment = new NativeReplicaEnrollmentSnapshot(terms, NativeReplicaEnrollmentProtocol.ComputeScopeDigest(terms), 3,
                NativeReplicaEnrollmentState.Active, new DateTimeOffset(2026, 12, 5, 13, 0, 0, TimeSpan.Zero), true, true);
            var manifest = Manifest(enrollment);
            var baselineSource = new BaselineTransport(manifest);
            using var baselineClient = new HttpClient(baselineSource);
            var native = new NativeWorker();
            var command = new StartRegisteredNativeReplicaAudio(enrollment, Snapshot, Catalog);
            var bytes = Enumerable.Range(0, NativeReplicaMedia.RangeBytes + 55).Select(index => (byte)(index % 253)).ToArray();

            using var audioTransport = new AudioTransport(bytes, StableItem, relative);
            using var audioClient = new HttpClient(audioTransport);
            using (var store = LiteDbDesktopPlaylistStore.Open(database, true))
            {
                var denied = await AudioDispatcher(store, audioClient, enrollment, stage).SendAsync(command, Context(), token);
                Assert.IsType<Outcome<RegisteredNativeReplicaAudioProgress>.Conflict>(denied);
                Assert.Empty(audioTransport.RangeOffsets);
                Assert.Equal(0, audioTransport.ManifestRequests);
                var approvedRoot = Accepted(await store.ApproveReceivingRootAsync(receiving, token));
                var baselineCommand = new StartRegisteredNativeReplicaBaseline(enrollment, Catalog, approvedRoot.Id);
                var reader = new LiteDbCatalogReader(store, Library, receiving, () => true);
                using var configuration = new NativeDesktopConfiguration(new(store.StoreId, Library, store.StoreId, receiving),
                    store, native, reader, Desktop);
                Assert.False(Accepted(await configuration.OpenAsync(token)).Active);
                var dispatcher = Dispatcher(store, baselineClient, native, enrollment, stage, configuration.OpenAsync);
                Assert.IsType<Outcome<RegisteredNativeReplicaBaselineReceipt>.DependencyFailure>(
                    await dispatcher.SendAsync(baselineCommand, Context(), token));
                var published = Accepted(await dispatcher.SendAsync(baselineCommand, Context(), token));
                Assert.Equal(Checkpoint, published.StartingCheckpoint);
                Assert.Equal((TrackAvailability.Pending, (string?)null), Accepted(await reader.ResolveTrackAsync(StableItem, token)));
                Assert.Null(Accepted(await store.ReadSelectedRegisteredNativeReplicaAsync(Library, Guid.NewGuid(), token)));
                audioTransport.Scope = new(manifest.Scope, Catalog, published.ManifestDigest, published.ApprovalDigest);
                var binding = Assert.IsType<NativeLibraryBinding>(Accepted(
                    await ((INativeLibraryBindingStore)store).ReadNativeLibraryBindingAsync(Catalog, token)));
                Assert.Equal((TrackAvailability.Pending, (string?)null), store.ReadRegisteredNativeMediaAvailability(binding, StableItem, relative, true));

                audioTransport.OfferWrongPath = true;
                var mismatched = Assert.IsType<Outcome<RegisteredNativeReplicaAudioProgress>.Conflict>(
                    await AudioDispatcher(store, audioClient, enrollment, stage).SendAsync(command, Context(), token));
                Assert.Equal("native-replica-audio-membership-changed", mismatched.Code);
                Assert.Empty(audioTransport.RangeOffsets);
                audioTransport.OfferWrongPath = false;
                Assert.IsType<Outcome<RegisteredNativeReplicaAudioProgress>.DependencyFailure>(
                    await AudioDispatcher(store, audioClient, enrollment, stage).SendAsync(command, Context(), token));
                Assert.Equal(new long[] { 0, NativeReplicaMedia.RangeBytes }, audioTransport.RangeOffsets);
                Assert.False(File.Exists(destination));
                Assert.Equal((TrackAvailability.Pending, (string?)null), store.ReadRegisteredNativeMediaAvailability(binding, StableItem, relative, true));
            }

            using (var store = LiteDbDesktopPlaylistStore.Open(database, false))
            {
                var progress = Accepted(await AudioDispatcher(store, audioClient, enrollment, stage).SendAsync(command, Context(), token));
                Assert.True(progress.AudioComplete);
                Assert.Equal(NativeReplicaMediaStatus.Complete, Assert.Single(progress.Files).Status);
                Assert.Equal(new long[] { 0, NativeReplicaMedia.RangeBytes, NativeReplicaMedia.RangeBytes }, audioTransport.RangeOffsets);
                Assert.Equal(bytes, await File.ReadAllBytesAsync(destination, token));
                var binding = Assert.IsType<NativeLibraryBinding>(Accepted(
                    await ((INativeLibraryBindingStore)store).ReadNativeLibraryBindingAsync(Catalog, token)));
                Assert.Equal((TrackAvailability.Downloaded, destination), store.ReadRegisteredNativeMediaAvailability(binding, StableItem, relative, true));
                var altered = bytes.ToArray();
                altered[^1] ^= 0xff;
                await File.WriteAllBytesAsync(destination, altered, token);
                Assert.Equal((TrackAvailability.Unavailable, (string?)null), store.ReadRegisteredNativeMediaAvailability(binding, StableItem, relative, true));
                var competing = Accepted(await AudioDispatcher(store, audioClient, enrollment, stage).SendAsync(command, Context(), token));
                Assert.False(competing.AudioComplete);
                Assert.Equal(NativeReplicaMediaStatus.Conflict, Assert.Single(competing.Files).Status);
                Assert.Equal(altered, await File.ReadAllBytesAsync(destination, token));
                await File.WriteAllBytesAsync(destination, bytes, token);
                var resident = Accepted(await AudioDispatcher(store, audioClient, enrollment, stage).SendAsync(command, Context(), token));
                Assert.True(resident.AudioComplete);
                Assert.Equal(NativeReplicaMediaStatus.Reused, Assert.Single(resident.Files).Status);

                var revoked = enrollment with { State = NativeReplicaEnrollmentState.Revoked, AgreementRevision = enrollment.AgreementRevision + 1 };
                var before = audioTransport.ManifestRequests;
                Assert.IsType<Outcome<RegisteredNativeReplicaAudioProgress>.Invalid>(
                    await AudioDispatcher(store, audioClient, revoked, stage).SendAsync(command, Context(), token));
                Assert.Equal(before, audioTransport.ManifestRequests);
                Assert.Equal((TrackAvailability.Downloaded, destination), store.ReadRegisteredNativeMediaAvailability(binding, StableItem, relative, true));
                Assert.Equal(bytes, await File.ReadAllBytesAsync(destination, token));
                var reopenedReader = new LiteDbCatalogReader(store, Library, receiving, () => true);
                using var reopenedConfiguration = new NativeDesktopConfiguration(new(store.StoreId, Library, store.StoreId, receiving),
                    store, native, reopenedReader, Desktop);
                var reopened = Accepted(await reopenedConfiguration.OpenAsync(token));
                Assert.True(reopened.Active);
                Assert.Equal(Catalog, reopened.Binding?.LocalCatalogId);
                var routes = new RequestDispatcher.Builder();
                reopenedConfiguration.Register(routes);
                var queries = routes.Build();
                var context = new RequestContext(Guid.NewGuid(), Desktop);
                Assert.Equal(reopened.Binding, Accepted(await queries.QueryAsync(new GetNativeLibraryBinding(), context, token)));
                Assert.Equal(receiving, Accepted(await queries.QueryAsync(new GetNativeLibraryEffectiveSettings(), context, token)).MusicRoot);
                Assert.Equal((TrackAvailability.Downloaded, destination), Accepted(await reopenedReader.ResolveTrackAsync(StableItem, token)));
            }
            using var persisted = new LiteDB.LiteDatabase(database);
            var checkpoint = persisted.GetCollection<LiteDB.BsonDocument>("sync_checkpoints").FindById($"{Library:N}/catalog");
            Assert.Equal(Checkpoint, checkpoint["AppliedRevision"].AsInt64);
            Assert.Equal(Snapshot, checkpoint["LastSnapshotId"].AsGuid);
        }
        finally { folder.Delete(recursive: true); }
    }

    private static RequestDispatcher AudioDispatcher(LiteDbDesktopPlaylistStore store, HttpClient client,
        NativeReplicaEnrollmentSnapshot enrollment, string stage)
    {
        var source = new HttpRegisteredNativeReplicaAudioHost(client, new Uri("https://registered-host.test/"), Library, Desktop, new FixedToken());
        var workspace = new RegisteredNativeReplicaAudioWorkspace(store, new CheckedEnrollment(enrollment), source, stage);
        return new RegisteredNativeReplicaAudioHandlers(Library, Desktop, workspace).Register(new RequestDispatcher.Builder()).Build();
    }

    private sealed class AudioTransport(byte[] contents, Guid track, string expectedPath) : HttpMessageHandler
    {
        public NativeReplicaMediaScope? Scope { get; set; }
        public bool OfferWrongPath { get; set; }
        private bool interrupted;
        public List<long> RangeOffsets { get; } = [];
        public int ManifestRequests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal("desktop-key", request.Headers.Authorization?.Parameter);
            var scope = Assert.IsType<NativeReplicaMediaScope>(Scope);
            var path = OfferWrongPath ? "wrong/track-1.flac" : expectedPath;
            var file = new NativeReplicaMediaFile(NativeReplicaMedia.FileId(scope, path), path, contents.Length,
                Convert.ToHexString(SHA256.HashData(contents)), [track]);
            var manifest = new NativeReplicaMediaManifest(1, scope, [file]);
            var approved = new NativeApprovedReplicaMedia(manifest, NativeReplicaMedia.ComputeDigest(manifest));
            var json = RegisteredNativeReplicaAudioJson.Default;
            var endpoint = request.RequestUri?.AbsolutePath;
            if (endpoint == "/" + RegisteredNativeReplicaAudioRoutes.ManifestPath(Library, Snapshot))
            {
                ManifestRequests++;
                var received = await request.Content!.ReadFromJsonAsync(json.RegisteredNativeReplicaAudioRequest, token);
                Assert.Equal(scope, received?.Scope);
                return new(HttpStatusCode.OK) { RequestMessage = request, Content = JsonContent.Create(approved, json.NativeApprovedReplicaMedia) };
            }

            Assert.Equal("/" + RegisteredNativeReplicaAudioRoutes.RangePath(Library, Snapshot, file.FileId), endpoint);
            var range = Assert.IsType<RegisteredNativeReplicaAudioRangeRead>(
                await request.Content!.ReadFromJsonAsync(json.RegisteredNativeReplicaAudioRangeRead, token));
            Assert.Equal(scope, range.Authority.Scope);
            Assert.Equal(approved.ApprovedManifestDigest, range.ApprovedManifestDigest);
            RangeOffsets.Add(range.Offset);
            if (range.Offset > 0 && !interrupted)
            {
                interrupted = true;
                throw new HttpRequestException("Fixture interrupted after the first durable audio range.");
            }
            var count = Math.Min(contents.Length - (int)range.Offset, NativeReplicaMedia.RangeBytes);
            var bytes = contents.AsSpan((int)range.Offset, count).ToArray();
            var reply = new NativeReplicaMediaRange(new(scope, approved.ApprovedManifestDigest, file.FileId), range.Offset, [.. bytes],
                Convert.ToHexString(SHA256.HashData(bytes)));
            return new(HttpStatusCode.OK) { RequestMessage = request, Content = JsonContent.Create(reply, json.NativeReplicaMediaRange) };
        }
    }
}
