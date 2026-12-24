using System.Net;
using System.Net.Http.Json;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class RegisteredNativeReplicaBaselineReceiverIntegrationTests
{
    /// <summary>Reopens the exact prepared publication in the ordinary Registered refresh command before attempting HTTPS.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation and TEST-LIBRARYREPLICA-001#ac-mock-then-bind retain the complete owning operation across restart even while the sender is offline.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreparedRegisteredNativeEditResumesFromNormalRefreshWithoutSender(bool physicallyApplied)
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("beets-registered-native-inbound-local-");
        try
        {
            var database = Path.Combine(folder.FullName, "desktop.db");
            var stage = Directory.CreateDirectory(Path.Combine(folder.FullName, "private")).FullName;
            var receiving = Directory.CreateDirectory(Path.Combine(folder.FullName, "music")).FullName;
            var terms = new NativeReplicaEnrollmentTerms(1, Library, Agreement, Desktop, Operator, Library, 4, true, true);
            var enrollment = new NativeReplicaEnrollmentSnapshot(terms, NativeReplicaEnrollmentProtocol.ComputeScopeDigest(terms), 3,
                NativeReplicaEnrollmentState.Active, new DateTimeOffset(2026, 12, 5, 13, 0, 0, TimeSpan.Zero), true, true);
            var manifest = Manifest(enrollment);
            var original = Assert.Single(manifest.Records, entry => entry.StableEntityId == StableItem).Record;
            var origin = Guid.NewGuid();
            var authorKey = new NativeReplicaOperationKey(Library, Guid.NewGuid(), origin, Guid.NewGuid());
            var authorRecord = original with { NativeKey = 47L };
            var intent = new NativeApplyIntent(1, authorKey, Guid.NewGuid(), NativeEntityKind.Item, StableItem,
                authorRecord, authorRecord with { Title = "Reopened without Host" }, null, 5);
            var author = new RegisteredNativeAuthorEdit(1, 1, new(intent, NativeApprovalDigest.Compute(intent)),
                new(47, NativeEntityKind.Item, intent.Accepted, false, authorKey, NativeApprovalDigest.Compute(intent)), 6, StableAlbum, StableAlbum);
            var hostIntent = intent with
            {
                LocalCatalogId = Library, Before = original, Accepted = original with { Title = intent.Accepted!.Title }, ExpectedNativeRevision = 9
            };
            var hostDigest = NativeApprovalDigest.Compute(hostIntent);
            var publication = new RegisteredNativeEditPublication(new(Library, authorKey.AgreementId, origin, authorKey.OperationId,
                1, Checkpoint + 1, 10, author.Approval.ApprovedIntentDigest), author, new(hostIntent, hostDigest),
                new(original.NativeKey, NativeEntityKind.Item, hostIntent.Accepted, false, authorKey, hostDigest));
            var page = new RegisteredNativeEditPage(Library, Agreement, Snapshot, Desktop, Checkpoint, Checkpoint + 1, Checkpoint + 1, Native: publication);
            var operation = authorKey with { AgreementId = Agreement };
            var baselineTransport = new BaselineTransport(manifest);
            using var baselineClient = new HttpClient(baselineTransport);
            var native = new NativeWorker();
            var paused = new PausedRegisteredNativeOwner(native) { DeferApply = true };
            var source = new ReplayOnlyRegisteredNativeFeed(page);
            using (var store = LiteDbDesktopPlaylistStore.Open(database, true))
            using (var firstClient = new HttpClient(source))
            {
                var root = Accepted(await store.ApproveReceivingRootAsync(receiving, token));
                var baseline = Dispatcher(store, baselineClient, native, enrollment, stage);
                var activate = new StartRegisteredNativeReplicaBaseline(enrollment, Catalog, root.Id);
                Assert.IsType<Outcome<RegisteredNativeReplicaBaselineReceipt>.DependencyFailure>(await baseline.SendAsync(activate, Context(), token));
                Accepted(await baseline.SendAsync(activate, Context(), token));

                var refresh = RegisteredRecoveryRefresh(store, firstClient, paused);
                Assert.IsType<Outcome<ReplicationState>.DependencyFailure>(
                    await refresh.SendAsync(new RefreshReplication(Library, Desktop), Context(), token));
                Assert.Equal(Checkpoint, Accepted(await store.ReadReplicaAsync(Library, Desktop, token)).Cursor);
                var prepared = Assert.IsType<NativeApplyRecord>(Accepted(await store.ReadNativeApplyAsync(operation, token)));
                Assert.Equal(NativeApplyState.Prepared, prepared.State);
                Assert.Equal(0, native.LocalEdits);
                if (physicallyApplied)
                {
                    var owner = Assert.IsType<NativeLibraryBinding>(Accepted(await ((INativeLibraryBindingStore)store)
                        .ReadNativeLibraryBindingAsync(Catalog, token)));
                    var location = new NativeLibraryLocations(owner.ConfigPath, owner.CatalogPath, owner.MusicRoot);
                    Assert.Equal(NativeWorkerStatus.Success, (await native.ExecuteAsync(
                        new(NativeWorkerOperation.Apply, location, prepared.Approval), token)).Status);
                    Assert.Equal(1, native.LocalEdits);
                    Assert.Equal(Checkpoint, Accepted(await store.ReadReplicaAsync(Library, Desktop, token)).Cursor);
                }
            }

            Assert.Equal(new[] { Checkpoint }, source.Positions);
            using var reopened = LiteDbDesktopPlaylistStore.Open(database, false);
            var offline = new ReplayOnlyRegisteredNativeFeed(page, offline: true);
            using var offlineClient = new HttpClient(offline);
            var ordinaryRefresh = RegisteredRecoveryRefresh(reopened, offlineClient, native);
            Assert.IsType<Outcome<ReplicationState>.DependencyFailure>(
                await ordinaryRefresh.SendAsync(new RefreshReplication(Library, Desktop), Context(), token));
            Assert.Equal(new[] { Checkpoint + 1 }, offline.Positions);
            Assert.Equal(Checkpoint + 1, Accepted(await reopened.ReadReplicaAsync(Library, Desktop, token)).Cursor);
            Assert.Equal(1, native.LocalEdits);
            var applied = Assert.IsType<NativeApplyRecord>(Accepted(await reopened.ReadNativeApplyAsync(operation, token)));
            Assert.Equal(NativeApplyState.Applied, applied.State);
            Assert.Equal(operation, applied.Verification!.Mutation.OwningOperation);
            Assert.Equal(applied.Approval.ApprovedIntentDigest, applied.Verification.Mutation.OwningApprovalDigest);
            Assert.Equal((142L, "Reopened without Host"), (applied.Verification.Mutation.NativeKey, applied.Verification.Mutation.Record!.Title));
        }
        finally { folder.Delete(recursive: true); }
    }

    /// <summary>Composes the usual Registered refresh handler with a real local owner and a controlled HTTPS exchange.</summary>
    /// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind exercises actual command dispatch and rejects a hidden retry through the original sender.</remarks>
    private static RequestDispatcher RegisteredRecoveryRefresh(LiteDbDesktopPlaylistStore store, HttpClient client, INativeLibraryWorker native)
    {
        var endpoint = new Uri("https://registered-host.test/");
        var credential = new FixedToken();
        var author = new HttpRegisteredNativeEditsHost(client, endpoint, Library, Desktop, credential);
        var reconciler = new RegisteredNativeMetadataReconciler(Library, Desktop, store, author, native);
        return new CatalogReplicaHandlers(Library, Desktop, new HttpCatalogReplicaHost(client, endpoint, Library, Desktop, credential),
            store, registeredNative: reconciler).Register(new RequestDispatcher.Builder()).Build();
    }

    private sealed class PausedRegisteredNativeOwner(INativeLibraryWorker owner) : INativeLibraryWorker
    {
        public bool DeferApply { get; init; }

        public Task<NativeWorkerReply> ExecuteAsync(NativeWorkerRequest request, CancellationToken token) =>
            request.Operation == NativeWorkerOperation.Apply && DeferApply ? Task.FromResult(new NativeWorkerReply(NativeWorkerStatus.Pending)) :
                owner.ExecuteAsync(request, token);
    }

    private sealed class ReplayOnlyRegisteredNativeFeed(RegisteredNativeEditPage original, bool offline = false) : HttpMessageHandler
    {
        public List<long> Positions { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal("/" + RegisteredNativeEditRoutes.ReadPath(Library), request.RequestUri?.AbsolutePath);
            var json = RegisteredNativeEditJson.Default;
            var read = Assert.IsType<ReadRegisteredNativeEdit>(await request.Content!.ReadFromJsonAsync(json.ReadRegisteredNativeEdit, token));
            Positions.Add(read.AfterPosition);
            if (offline)
                throw new HttpRequestException("Fixture Host is offline during normal local recovery.");
            Assert.Equal(Checkpoint, read.AfterPosition);
            return new(HttpStatusCode.OK) { RequestMessage = request, Content = JsonContent.Create(original, json.RegisteredNativeEditPage) };
        }
    }
}
