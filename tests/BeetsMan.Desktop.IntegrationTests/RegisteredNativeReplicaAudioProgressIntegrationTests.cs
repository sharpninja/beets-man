using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using Xunit;
using static BeetsMan.Desktop.Tests.RegisteredAudioProgressEvidence;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class RegisteredNativeReplicaBaselineReceiverIntegrationTests
{
    private const string ProgressFirstPath = "album/track-1.flac";
    private const string ProgressSecondPath = "album/track-2.flac";
    private static readonly Guid SharedFirstFileItem = Guid.NewGuid();
    private static readonly Guid SecondFileItem = Guid.NewGuid();

    /// <summary>Reopens exact Registered audio progress with the accepted metadata and independently verified local file receipts.</summary>
    [Fact]
    public async Task RegisteredSetupReportsDistinctVerifiedAudioBeforeAndAfterReopen()
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("beets-registered-audio-progress-");
        try
        {
            var database = Path.Combine(folder.FullName, "desktop.db");
            var stage = Directory.CreateDirectory(Path.Combine(folder.FullName, "private")).FullName;
            var receiving = Directory.CreateDirectory(Path.Combine(folder.FullName, "music")).FullName;
            var terms = new NativeReplicaEnrollmentTerms(1, Library, Agreement, Desktop, Operator, Library, 4, true, true);
            var review = new NativeReplicaEnrollmentSnapshot(terms, NativeReplicaEnrollmentProtocol.ComputeScopeDigest(terms), 3,
                NativeReplicaEnrollmentState.Active, new DateTimeOffset(2099, 12, 5, 13, 0, 0, TimeSpan.Zero), true, true);
            var original = Manifest(review);
            var manifest = original with
            {
                Records = [.. original.Records, new(SharedFirstFileItem, StableAlbum, Record(NativeEntityKind.Item, 32, 21, ProgressFirstPath)
                    with { IdentityDigest = new('E', 64) }), new(SecondFileItem, StableAlbum, Record(NativeEntityKind.Item, 33, 21, ProgressSecondPath)
                    with { IdentityDigest = new('F', 64) })]
            };
            var baselineTransport = new BaselineTransport(manifest);
            using var baselineClient = new HttpClient(baselineTransport);
            var native = new NativeWorker();
            using var audio = new AudioProgressTransport();
            using var audioClient = new HttpClient(audio);
            var startAudio = new StartRegisteredNativeReplicaAudio(review, Snapshot, Catalog);
            RegisteredNativeReplicaBaselineReceipt baseline;
            AudioPhase initial;
            AudioProgressCase expected;
            using (var store = LiteDbDesktopPlaylistStore.Open(database, true))
            {
                var root = Accepted(await store.ApproveReceivingRootAsync(receiving, token));
                var command = new StartRegisteredNativeReplicaBaseline(review, Catalog, root.Id);
                var reader = new LiteDbCatalogReader(store, Library, receiving, () => true);
                using var configuration = new NativeDesktopConfiguration(new(store.StoreId, Library, store.StoreId, receiving),
                    store, native, reader, Desktop);
                Assert.False(Accepted(await configuration.OpenAsync(token)).Active);
                var routes = Dispatcher(store, baselineClient, native, review, stage, configuration.OpenAsync);
                Assert.IsType<Outcome<RegisteredNativeReplicaBaselineReceipt>.DependencyFailure>(await routes.SendAsync(command, Context(), token));
                baseline = Accepted(await routes.SendAsync(command, Context(), token));
                Assert.Equal((TrackAvailability.Pending, (string?)null), Accepted(await reader.ResolveTrackAsync(StableItem, token)));
                Assert.Equal((TrackAvailability.Pending, (string?)null), Accepted(await reader.ResolveTrackAsync(SecondFileItem, token)));
                audio.Attach(new(manifest.Scope, Catalog, baseline.ManifestDigest, baseline.ApprovalDigest));
                var approved = Assert.IsType<NativeApprovedReplicaMedia>(audio.Approved);
                expected = new(ProgressScope(baseline, review), approved.ApprovedManifestDigest,
                    approved.Manifest.Files[0].FileId, approved.Manifest.Files[1].FileId);
                var before = await ReadAudioProgressSetupAsync(store, review, token);
                Assert.Equal(baseline, before.Baseline);
                Assert.Equal(0, audio.ManifestRequests);
                Assert.Empty(audio.Ranges);
                initial = new(ProgressScope(before.Baseline!, review), before.Baseline == baseline, ProgressCount(before), []);
                Assert.IsType<Outcome<RegisteredNativeReplicaAudioProgress>.DependencyFailure>(
                    await AudioDispatcher(store, audioClient, review, stage).SendAsync(startAudio, Context(), token));
                Assert.Equal(new[] { expected.FirstFile, expected.SecondFile }, audio.Ranges);
            }

            AudioPhase incomplete;
            AudioPhase complete;
            using (var reopened = LiteDbDesktopPlaylistStore.Open(database, false))
            {
                var approved = Assert.IsType<NativeApprovedReplicaMedia>(audio.Approved);
                var requestCount = (audio.ManifestRequests, audio.Ranges.Count, baselineTransport.Offsets.Count);
                var restored = await ReadAudioProgressSetupAsync(reopened, review, token);
                Assert.Equal(requestCount, (audio.ManifestRequests, audio.Ranges.Count, baselineTransport.Offsets.Count));
                Assert.Equal(baseline, restored.Baseline);
                incomplete = new(ProgressScope(restored.Baseline!, review), restored.Baseline == baseline, ProgressCount(restored),
                    await ObserveAudioFilesAsync(reopened, expected, approved, receiving, token));

                var accepted = Accepted(await AudioDispatcher(reopened, audioClient, review, stage).SendAsync(startAudio, Context(), token));
                Assert.True(accepted.AudioComplete);
                Assert.Equal(new[] { expected.FirstFile, expected.SecondFile, expected.SecondFile }, audio.Ranges);
                Assert.Equal(expected.AudioManifestDigest, accepted.ManifestDigest);
                var finished = await ReadAudioProgressSetupAsync(reopened, review, token);
                complete = new(ProgressScope(finished.Baseline!, review), finished.Baseline == baseline, ProgressCount(finished),
                    await ObserveAudioFilesAsync(reopened, expected, approved, receiving, token));
            }
            AssertProgress(expected, initial, incomplete, complete);
        }
        finally { folder.Delete(recursive: true); }
    }

    private static AudioScope ProgressScope(RegisteredNativeReplicaBaselineReceipt baseline, NativeReplicaEnrollmentSnapshot review) =>
        new(baseline.LibraryId, baseline.AgreementId, review.Terms.DesktopInstanceId, review.Terms.OperatorInstanceId, baseline.SnapshotId,
            baseline.LocalCatalogId, baseline.ManifestDigest, baseline.ApprovalDigest);

    private static AudioCount? ProgressCount(RegisteredNativeReplicaSetup setup) => setup.Audio is { } progress
        ? new(progress.ManifestDigest, progress.VerifiedFiles, progress.ExpectedFiles) : null;

    private static async Task<RegisteredNativeReplicaSetup> ReadAudioProgressSetupAsync(LiteDbDesktopPlaylistStore store,
        NativeReplicaEnrollmentSnapshot review, CancellationToken token)
    {
        var route = new RegisteredNativeReplicaSetupHandler(Library, Desktop, store).Register(new RequestDispatcher.Builder()).Build();
        return Assert.IsType<RegisteredNativeReplicaSetup>(Accepted(await route.QueryAsync(
            new GetRegisteredNativeReplicaSetup(review), Context().Request, token)));
    }

    private static async Task<AudioFileObservation[]> ObserveAudioFilesAsync(LiteDbDesktopPlaylistStore store, AudioProgressCase expected,
        NativeApprovedReplicaMedia approved, string receiving, CancellationToken token)
    {
        var scope = expected.Scope;
        var binding = Assert.IsType<NativeLibraryBinding>(Accepted(await ((INativeLibraryBindingStore)store).ReadNativeLibraryBindingAsync(Catalog, token)));
        var files = new List<AudioFileObservation>();
        foreach (var file in approved.Manifest.Files)
        {
            var receipts = Accepted(await store.ReadAsync(database =>
            {
                var collection = database.GetCollection<BsonDocument>("registered_native_media_files");
                return new Outcome<BsonDocument?[]>.Success([.. file.StableItemIds.Select(item =>
                    collection.FindById(new BsonDocument { ["LibraryId"] = Library, ["LocalCatalogId"] = Catalog, ["StableItemId"] = item }))]);
            }, token));
            var durable = receipts.All(row => row is not null && row["FileId"].AsGuid == file.FileId &&
                row["ManifestDigest"].AsString == expected.AudioManifestDigest && row["Owner"]["LibraryId"].AsGuid == scope.LibraryId &&
                row["Owner"]["AgreementId"].AsGuid == scope.AgreementId && row["Owner"]["DesktopInstanceId"].AsGuid == scope.DesktopId &&
                row["Owner"]["SnapshotId"].AsGuid == scope.SnapshotId && row["Owner"]["LocalCatalogId"].AsGuid == scope.LocalCatalogId &&
                row["Length"].AsInt64 == file.Length && row["Sha256"].AsString == file.Sha256);
            var available = file.StableItemIds.All(item =>
                store.ReadRegisteredNativeMediaAvailability(binding, item, file.RelativePath, true)?.Availability == TrackAvailability.Downloaded);
            if (durable)
                Assert.Equal(file.Sha256, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(receiving, file.RelativePath), token))));
            else
            {
                Assert.False(File.Exists(Path.Combine(receiving, file.RelativePath)));
                Assert.All(receipts, receipt => Assert.Null(receipt));
            }
            files.Add(new(file.FileId, scope, approved.ApprovedManifestDigest, available, durable));
        }
        return [.. files];
    }

    private sealed class AudioProgressTransport : HttpMessageHandler
    {
        private static readonly byte[] First = [2, 4, 6, 8, 10, 12];
        private static readonly byte[] Second = [3, 6, 9, 12, 15, 18];
        private bool interrupted;
        internal NativeApprovedReplicaMedia? Approved { get; private set; }
        internal List<Guid> Ranges { get; } = [];
        internal int ManifestRequests { get; private set; }

        internal void Attach(NativeReplicaMediaScope scope)
        {
            var manifest = new NativeReplicaMediaManifest(1, scope,
            [
                File(scope, ProgressFirstPath, First, StableItem, SharedFirstFileItem),
                File(scope, ProgressSecondPath, Second, SecondFileItem)
            ]);
            Approved = new(manifest, NativeReplicaMedia.ComputeDigest(manifest));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal("desktop-key", request.Headers.Authorization?.Parameter);
            var approval = Assert.IsType<NativeApprovedReplicaMedia>(Approved);
            var json = RegisteredNativeReplicaAudioJson.Default;
            if (request.RequestUri?.AbsolutePath == "/" + RegisteredNativeReplicaAudioRoutes.ManifestPath(Library, Snapshot))
            {
                ManifestRequests++;
                var manifestRead = await request.Content!.ReadFromJsonAsync(json.RegisteredNativeReplicaAudioRequest, token);
                Assert.Equal(approval.Manifest.Scope, manifestRead?.Scope);
                return new(HttpStatusCode.OK) { RequestMessage = request, Content = JsonContent.Create(approval, json.NativeApprovedReplicaMedia) };
            }

            var range = Assert.IsType<RegisteredNativeReplicaAudioRangeRead>(
                await request.Content!.ReadFromJsonAsync(json.RegisteredNativeReplicaAudioRangeRead, token));
            var file = Assert.Single(approval.Manifest.Files,
                file => request.RequestUri?.AbsolutePath == "/" + RegisteredNativeReplicaAudioRoutes.RangePath(Library, Snapshot, file.FileId));
            Assert.Equal(approval.Manifest.Scope, range.Authority.Scope);
            Assert.Equal(approval.ApprovedManifestDigest, range.ApprovedManifestDigest);
            Assert.Equal(0L, range.Offset);
            Ranges.Add(file.FileId);
            var second = file.RelativePath == ProgressSecondPath;
            if (second && !interrupted)
            {
                interrupted = true;
                throw new HttpRequestException("Fixture disconnects after first whole file receipt, before the second file's first range.");
            }
            var bytes = second ? Second : First;
            var result = new NativeReplicaMediaRange(new(approval.Manifest.Scope, approval.ApprovedManifestDigest, file.FileId), 0,
                [.. bytes], Convert.ToHexString(SHA256.HashData(bytes)));
            return new(HttpStatusCode.OK) { RequestMessage = request, Content = JsonContent.Create(result, json.NativeReplicaMediaRange) };
        }

        private static NativeReplicaMediaFile File(NativeReplicaMediaScope scope, string path, byte[] bytes, params Guid[] items) =>
            new(NativeReplicaMedia.FileId(scope, path), path, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), items);
    }
}
