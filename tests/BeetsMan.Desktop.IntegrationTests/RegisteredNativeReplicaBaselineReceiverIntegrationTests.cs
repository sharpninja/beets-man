using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using Xunit;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Binds the approved resumable native metadata fixture through the Registered Host receiver and real Desktop repositories.</summary>
/// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind and FR-LIBRARYREPLICA-001#ac-baseline-resume verify a preserved old profile, distinct native IDs and one durable checkpoint.</remarks>
public sealed partial class RegisteredNativeReplicaBaselineReceiverIntegrationTests
{
    private static readonly Guid Library = Guid.NewGuid();
    private static readonly Guid Desktop = Guid.NewGuid();
    private static readonly Guid Operator = Guid.NewGuid();
    private static readonly Guid Agreement = Guid.NewGuid();
    private static readonly Guid Snapshot = Guid.NewGuid();
    private static readonly Guid StableAlbum = Guid.NewGuid();
    private static readonly Guid StableItem = Guid.NewGuid();
    private static readonly Guid Catalog = Guid.NewGuid();
    private static readonly Guid OriginalProfile = Guid.NewGuid();
    private const long Checkpoint = 43;
    private static readonly string Digest = new('F', 64);

    /// <summary>Resumes the exact partial transfer after restart and commits the local profile and checkpoint only after independent readback.</summary>
    [Fact]
    public async Task InterruptedRegisteredBaselineResumesOnePinnedNativeOwner()
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("beets-registered-baseline-receiver-");
        try
        {
            var database = Path.Combine(folder.FullName, "desktop.db");
            var stage = Directory.CreateDirectory(Path.Combine(folder.FullName, "private")).FullName;
            var receiving = Directory.CreateDirectory(Path.Combine(folder.FullName, "new-music")).FullName;
            var originalRoot = Directory.CreateDirectory(Path.Combine(folder.FullName, "private-music")).FullName;
            var originalAudio = Path.Combine(originalRoot, "private.flac");
            File.WriteAllBytes(originalAudio, [4, 5, 6]);
            var originalCatalog = Path.Combine(folder.FullName, "original-catalog.db");
            File.WriteAllBytes(originalCatalog, [21, 22, 23]);
            var terms = new NativeReplicaEnrollmentTerms(1, Library, Agreement, Desktop, Operator, Library, 4, true, true);
            var enrollment = new NativeReplicaEnrollmentSnapshot(terms, NativeReplicaEnrollmentProtocol.ComputeScopeDigest(terms), 3,
                NativeReplicaEnrollmentState.Active, new DateTimeOffset(2026, 12, 5, 13, 0, 0, TimeSpan.Zero), true, true);
            var manifest = Manifest(enrollment);
            var transport = new BaselineTransport(manifest);
            using var client = new HttpClient(transport);
            var native = new NativeWorker();
            var lookup = new GetRegisteredNativeReplicaSetup(enrollment);
            RegisteredNativeReplicaSetup admitted;
            StartRegisteredNativeReplicaBaseline command;
            using (var store = LiteDbDesktopPlaylistStore.Open(database, true))
            {
                var prior = new NativeLibraryBinding(OriginalProfile, Guid.NewGuid(), Guid.NewGuid(), Path.Combine(folder.FullName, "original.yaml"),
                    originalCatalog, originalRoot, Digest, null, 0);
                Accepted(await ((INativeLibraryBindingStore)store).SaveNativeLibraryBindingAsync(prior, 0, token));
                var approvedRoot = Accepted(await store.ApproveReceivingRootAsync(receiving, token));
                command = new(enrollment, Catalog, approvedRoot.Id);
                var dispatcher = Dispatcher(store, client, native, enrollment, stage);
                Assert.Null(Accepted(await dispatcher.QueryAsync(lookup, Context().Request, token)));
                var first = await dispatcher.SendAsync(command, Context(), token);
                Assert.IsType<Outcome<RegisteredNativeReplicaBaselineReceipt>.DependencyFailure>(first);
                admitted = Assert.IsType<RegisteredNativeReplicaSetup>(Accepted(await dispatcher.QueryAsync(lookup, Context().Request, token)));
                Assert.Equal(new RegisteredNativeReplicaSetup(Library, Agreement, Snapshot, Catalog, approvedRoot.Id, receiving, null), admitted);
                Assert.Empty(native.Calls);
                Assert.Null(Accepted(await ((INativeLibraryBindingStore)store).ReadNativeLibraryBindingAsync(Catalog, token)));
            }

            RegisteredNativeReplicaBaselineReceipt published;
            using (var store = LiteDbDesktopPlaylistStore.Open(database, false))
            {
                var reopened = Dispatcher(store, client, native, enrollment, stage);
                Assert.Equal(admitted, Accepted(await reopened.QueryAsync(lookup, Context().Request, token)));
                Assert.IsType<Outcome<RegisteredNativeReplicaSetup?>.Invalid>(await reopened.QueryAsync(lookup,
                    Context().Request with { OriginInstanceId = Operator }, token));
                published = Accepted(await reopened.SendAsync(command, Context(), token));
                Assert.Equal((Library, Agreement, Snapshot, Catalog, Catalog, Checkpoint, NativeReplicaBaselineProtocol.Digest(manifest)),
                    (published.LibraryId, published.AgreementId, published.SnapshotId, published.LocalCatalogId, published.ProfileId,
                        published.StartingCheckpoint, published.ManifestDigest));
                Assert.Equal(admitted with { Baseline = published }, Accepted(await reopened.QueryAsync(lookup, Context().Request, token)));
                Assert.Equal(published, Accepted(await reopened.SendAsync(command, Context(), token)));
                Assert.Equal(new[] { NativeWorkerOperation.ProvisionReplicaBaseline, NativeWorkerOperation.ReadReplicaBaseline,
                    NativeWorkerOperation.Inspect }, native.Calls);
                var different = Assert.IsType<Outcome<RegisteredNativeReplicaBaselineReceipt>.Conflict>(await reopened.SendAsync(
                    command with { LocalCatalogId = Guid.NewGuid() }, Context(), token));
                Assert.Equal("native-replica-baseline-operation-reused", different.Code);
            }

            Assert.Equal(new long[] { 0, RegisteredNativeReplicaBaselineRoute.MaximumChunkBytes, RegisteredNativeReplicaBaselineRoute.MaximumChunkBytes },
                transport.Offsets);
            using var persisted = new LiteDatabase(database);
            var bindings = persisted.GetCollection<BsonDocument>("native_library_bindings");
            Assert.Equal(originalCatalog, bindings.FindById(OriginalProfile)["CatalogPath"].AsString);
            var owner = bindings.FindById(Catalog);
            Assert.Equal(receiving, owner["MusicRoot"].AsString);
            Assert.Equal(published.CatalogSha256, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(owner["CatalogPath"].AsString))));
            var checkpoint = persisted.GetCollection<BsonDocument>("sync_checkpoints").FindById($"{Library:N}/catalog");
            Assert.Equal(Checkpoint, checkpoint["AppliedRevision"].AsInt64);
            Assert.Equal(Snapshot, checkpoint["LastSnapshotId"].AsGuid);
            var ids = persisted.GetCollection<BsonDocument>("native_entity_keys").FindAll().ToArray();
            Assert.Equal(141, Assert.Single(ids, row => row["StableEntityId"].AsGuid == StableAlbum)["NativeKey"].AsInt64);
            Assert.Equal(142, Assert.Single(ids, row => row["StableEntityId"].AsGuid == StableItem)["NativeKey"].AsInt64);
            var rating = persisted.GetCollection<BsonDocument>("accepted_track_ratings").FindById(new BsonDocument
                { ["LibraryId"] = Library, ["StableTrackId"] = StableItem });
            Assert.Equal((4, 41L), (rating["Rating"].AsInt32, rating["AcceptedTrackRevision"].AsInt64));
            Assert.Empty(Directory.GetFiles(receiving));
            Assert.Equal(new byte[] { 4, 5, 6 }, File.ReadAllBytes(originalAudio));
            Assert.Equal(new byte[] { 21, 22, 23 }, File.ReadAllBytes(originalCatalog));
        }
        finally { folder.Delete(recursive: true); }
    }

    private static RequestDispatcher Dispatcher(LiteDbDesktopPlaylistStore store, HttpClient client, NativeWorker worker,
        NativeReplicaEnrollmentSnapshot enrollment, string stage, Func<CancellationToken, Task<Outcome<NativeLibraryActivation>>>? activate = null)
    {
        var source = new HttpRegisteredNativeReplicaBaselineHost(client, new Uri("https://registered-host.test/"), Library, Desktop, new FixedToken());
        var workspace = new RegisteredNativeReplicaBaselineWorkspace(store, new CheckedEnrollment(enrollment), source, worker, stage, activate);
        var builder = new RegisteredNativeReplicaBaselineHandlers(Library, Desktop, workspace).Register(new RequestDispatcher.Builder());
        return new RegisteredNativeReplicaSetupHandler(Library, Desktop, store).Register(builder).Build();
    }

    private static NativeReplicaBaselineManifest Manifest(NativeReplicaEnrollmentSnapshot enrollment) => new(1,
        new(Library, Agreement, Operator, Snapshot), Desktop, enrollment.AgreementRevision, enrollment.ScopeDigest, Checkpoint,
        [new(StableAlbum, null, Record(NativeEntityKind.Album, 21, null, null)), new(StableItem, StableAlbum,
            Record(NativeEntityKind.Item, 31, 21, "album/track-1.flac") with
            {
                Fields = [new("comments", NativeFieldKind.Text, new string('a', RegisteredNativeReplicaBaselineRoute.MaximumChunkBytes + 40))]
            })],
        [new(41, new(CatalogEntityKind.TrackRating, CatalogEntityOperation.Upsert, StableItem, new ReplicaNativeTrackRating(new(4, 41))))]);

    private static NativeEntityRecord Record(NativeEntityKind kind, long nativeKey, long? album, string? relativePath) =>
        new(kind, nativeKey, "Source record", "Artist", "Album", "Artist", album, relativePath, "", 1984, 1, 1, 0, Digest, []);

    private static CommandContext Context() => new(new(Guid.NewGuid(), Desktop), Snapshot);
    private static T Accepted<T>(Outcome<T> answer) => Assert.IsType<Outcome<T>.Success>(answer).Value;

    private sealed class FixedToken : IRegisteredHostTokenProvider
    {
        public ValueTask<string?> GetTokenAsync(Guid libraryId, Guid instanceId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<string?>(libraryId == Library && instanceId == Desktop ? "desktop-key" : null);
    }

    private sealed class CheckedEnrollment(NativeReplicaEnrollmentSnapshot current) : IRegisteredNativeReplicaEnrollmentHost
    {
        public Task<Outcome<NativeReplicaEnrollmentSnapshot>> ReadAsync(NativeReplicaEnrollmentTerms expected, CancellationToken token)
        {
            Assert.Equal(current.Terms, expected);
            return Task.FromResult<Outcome<NativeReplicaEnrollmentSnapshot>>(new Outcome<NativeReplicaEnrollmentSnapshot>.Success(current));
        }

        public Task<Outcome<NativeReplicaEnrollmentSnapshot>> OfferAsync(NativeReplicaEnrollmentOffer offer, CancellationToken token) =>
            throw new InvalidOperationException("Unexpected offer during baseline.");
        public Task<Outcome<NativeReplicaEnrollmentSnapshot>> DecideAsync(NativeReplicaEnrollmentTerms expected,
            NativeReplicaEnrollmentDecision decision, CancellationToken token) => throw new InvalidOperationException("Unexpected decision during baseline.");
        public Task<Outcome<NativeReplicaEnrollmentSnapshot>> RevokeAsync(NativeReplicaEnrollmentTerms expected,
            NativeReplicaEnrollmentRevocation revocation, CancellationToken token) => throw new InvalidOperationException("Unexpected revoke during baseline.");
    }

    private sealed class BaselineTransport(NativeReplicaBaselineManifest manifest) : HttpMessageHandler
    {
        private readonly byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, NativeReplicaBaselineJson.Default.NativeReplicaBaselineManifest);
        private bool interrupted;
        public List<long> Offsets { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal("desktop-key", request.Headers.Authorization?.Parameter);
            Assert.Equal("/" + RegisteredNativeReplicaBaselineRoute.Path(Library, Snapshot), request.RequestUri?.AbsolutePath);
            var json = RegisteredNativeReplicaBaselineJson.Default;
            var read = Assert.IsType<RegisteredNativeReplicaBaselineRead>(await request.Content!.ReadFromJsonAsync(json.RegisteredNativeReplicaBaselineRead, token));
            Assert.Equal((Agreement, manifest.AgreementRevision, manifest.ApprovedScopeDigest), (read.AgreementId, read.AgreementRevision, read.ScopeDigest));
            Offsets.Add(read.Offset);
            if (read.Offset > 0 && !interrupted)
            {
                interrupted = true;
                throw new HttpRequestException("Fixture disconnect after first verified range.");
            }
            var part = bytes.AsSpan((int)read.Offset,
                Math.Min(RegisteredNativeReplicaBaselineRoute.MaximumChunkBytes, bytes.Length - (int)read.Offset)).ToArray();
            var reply = new RegisteredNativeReplicaBaselineChunk(1, manifest.Scope, Desktop, manifest.AgreementRevision,
                manifest.ApprovedScopeDigest, Checkpoint, read.Offset, bytes.Length, NativeReplicaBaselineProtocol.Digest(manifest), part);
            return new(HttpStatusCode.OK) { RequestMessage = request, Content = JsonContent.Create(reply, json.RegisteredNativeReplicaBaselineChunk) };
        }
    }

    private sealed class NativeWorker : INativeLibraryWorker
    {
        private static readonly byte[] LocalNative = [1, 2, 3];
        private NativeEntityRecord[] records = [];
        private readonly Dictionary<NativeReplicaOperationKey, NativeMutationReadback> writes = [];
        public List<NativeWorkerOperation> Calls { get; } = [];
        public int LocalEdits => writes.Count;

        public Task<NativeWorkerReply> ExecuteAsync(NativeWorkerRequest request, CancellationToken cancellationToken)
        {
            Calls.Add(request.Operation);
            if (request.Operation == NativeWorkerOperation.Inspect)
                return Task.FromResult(new NativeWorkerReply(NativeWorkerStatus.Success, Inspection: new(
                    new("2.14.1", "3.14", Digest, true, true), new([], request.Locations.MusicRoot, [], "copy", "embedded"),
                    records.Where(row => row.Kind == NativeEntityKind.Album).ToArray(), records.Where(row => row.Kind == NativeEntityKind.Item).ToArray())));
            if (request.Operation is NativeWorkerOperation.Apply or NativeWorkerOperation.ReadOutcome)
            {
                var write = Assert.IsType<NativeApprovedOperation>(request.Approval);
                if (writes.TryGetValue(write.Intent.Key, out var previous))
                    return Task.FromResult(previous.WasRemoved
                        ? new NativeWorkerReply(NativeWorkerStatus.Conflict, "native-removal-readback-unattributed")
                        : new NativeWorkerReply(NativeWorkerStatus.Success, Mutation: previous));
                if (request.Operation == NativeWorkerOperation.ReadOutcome)
                    return Task.FromResult(new NativeWorkerReply(NativeWorkerStatus.Pending));
                var before = Assert.IsType<NativeEntityRecord>(write.Intent.Before);
                var current = Assert.Single(records, row => row.Kind == before.Kind && row.NativeKey == before.NativeKey);
                Assert.Equal(write.ApprovedIntentDigest, NativeApprovalDigest.Compute(write.Intent with { Before = current }));
                if (write.Intent.Accepted is null)
                {
                    Assert.Null(write.Intent.FileEffect);
                    records = records.Where(row => row != current).ToArray();
                    var removal = new NativeMutationReadback(current.NativeKey, current.Kind, null, true, write.Intent.Key, write.ApprovedIntentDigest);
                    writes.Add(write.Intent.Key, removal);
                    return Task.FromResult(new NativeWorkerReply(NativeWorkerStatus.Success, Mutation: removal));
                }
                var after = Assert.IsType<NativeEntityRecord>(write.Intent.Accepted);
                records = records.Select(row => row == current ? after : row).ToArray();
                var observed = new NativeMutationReadback(after.NativeKey, after.Kind, after, false, write.Intent.Key, write.ApprovedIntentDigest);
                writes.Add(write.Intent.Key, observed);
                return Task.FromResult(new NativeWorkerReply(NativeWorkerStatus.Success, Mutation: observed));
            }
            var approved = Assert.IsType<NativeApprovedReplicaBaseline>(request.Baseline);
            if (request.Operation == NativeWorkerOperation.ProvisionReplicaBaseline)
            {
                File.WriteAllBytes(request.Locations.CatalogPath, LocalNative);
                var albumKeys = approved.Intent.Records.Select((entry, index) => (entry, Local: 141L + index))
                    .Where(item => item.entry.Record.Kind == NativeEntityKind.Album).ToDictionary(item => item.entry.Record.NativeKey, item => item.Local);
                records = approved.Intent.Records.Select((entry, index) => entry.Record with
                {
                    NativeKey = 141L + index,
                    AlbumNativeKey = entry.Record.AlbumNativeKey is { } album ? albumKeys[album] : null
                }).ToArray();
            }
            var mapped = approved.Intent.Records.Select((entry, index) =>
                new NativeReplicaBaselineMapping(entry.StableEntityId, entry.Record.Kind, 141 + index, entry.Record.IdentityDigest)).ToArray();
            return Task.FromResult(new NativeWorkerReply(NativeWorkerStatus.Success, Baseline: new(approved.Intent.LocalCatalogId,
                approved.ApprovedIntentDigest, approved.Intent.StartingCheckpoint, request.Locations,
                Convert.ToHexString(SHA256.HashData(LocalNative)), mapped)));
        }
    }
}
