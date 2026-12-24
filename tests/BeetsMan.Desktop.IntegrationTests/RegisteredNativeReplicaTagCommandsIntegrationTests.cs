using System.Collections.Immutable;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Host.Contracts.V1;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class RegisteredNativeReplicaBaselineReceiverIntegrationTests
{
    /// <summary>Edits a published registered catalog through the normal tag commands while the remote transport is down.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review keeps local batch stage, native proof and authorized peer publication distinct.</remarks>
    [Fact]
    public async Task RegisteredReplicaTagCommandsCommitOfflineAndRetainLocalReadsAfterRevocation()
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("beets-registered-tag-owner-");
        try
        {
            var database = Path.Combine(folder.FullName, "desktop.db");
            var stage = Directory.CreateDirectory(Path.Combine(folder.FullName, "private")).FullName;
            var receiving = Directory.CreateDirectory(Path.Combine(folder.FullName, "music")).FullName;
            var terms = new NativeReplicaEnrollmentTerms(1, Library, Agreement, Desktop, Operator, Library, 4, true, true);
            var enrollment = new NativeReplicaEnrollmentSnapshot(terms, NativeReplicaEnrollmentProtocol.ComputeScopeDigest(terms), 3,
                NativeReplicaEnrollmentState.Active, new DateTimeOffset(2026, 12, 5, 13, 0, 0, TimeSpan.Zero), true, true);
            using var baselineTransport = new BaselineTransport(Manifest(enrollment));
            using var baselineClient = new HttpClient(baselineTransport);
            using var unavailableTransport = new DisconnectedTagHost();
            using var unavailableClient = new HttpClient(unavailableTransport);
            using var store = LiteDbDesktopPlaylistStore.Open(database, true);
            var scope = new LibraryBatchScope(Library, Desktop);
            var worker = new NativeWorker();
            var reader = new LiteDbCatalogReader(store, Library, receiving, () => true, batchScope: scope);
            using var configuration = new NativeDesktopConfiguration(new(store.StoreId, Library, store.StoreId, receiving), store, worker, reader, Desktop);
            var approved = Accepted(await store.ApproveReceivingRootAsync(receiving, token));
            var baseline = Dispatcher(store, baselineClient, worker, enrollment, stage, configuration.OpenAsync);
            var start = new StartRegisteredNativeReplicaBaseline(enrollment, Catalog, approved.Id);
            Assert.IsType<Outcome<RegisteredNativeReplicaBaselineReceipt>.DependencyFailure>(await baseline.SendAsync(start, Context(), token));
            Accepted(await baseline.SendAsync(start, Context(), token));

            var host = new Uri("https://registered-host.test/");
            var legacy = new HttpApprovedLibraryBatchPublisher(unavailableClient, host, Library, new FixedToken());
            var batches = new LibraryBatchHandlers(scope, store, legacy, nativePublisher: new NativeLocalBatchPublisher(store, worker, legacy));
            var routes = new RequestDispatcher.Builder().RegisterQuery<BrowseCatalog, CatalogPage>(reader);
            configuration.Register(routes);
            batches.Register(routes);
            new ImportIntakeHandlers(Library, null, new HttpImportIntakeHost(unavailableClient, host, Library, new FixedToken()),
                batches, reader, new RegisteredNativeTrackCommands(store, reader, worker, scope, batches)).Register(routes);
            var dispatcher = routes.Build();
            var request = new RequestContext(Guid.NewGuid(), Desktop);
            var before = Accepted(await dispatcher.QueryAsync(new GetTrackTags(StableItem), request, token));
            var mode = Accepted(await dispatcher.SendAsync(new SetLibraryBatchMode(true, 0), Command(), token));

            var staged = Accepted(await dispatcher.SendAsync(Edit("Reviewed offline", before.CatalogRevision), Command(), token));
            Assert.Equal(mode.BatchId, staged.LocalBatch?.Version.BatchId);
            Assert.Equal("Reviewed offline", await BrowseTitleAsync());
            Assert.Equal(0, worker.LocalEdits);
            Assert.Equal(0L, await SubmittedThroughAsync());
            var review = Accepted(await dispatcher.QueryAsync(new GetLibraryBatchReview(), request, token));
            var committed = Accepted(await dispatcher.SendAsync(new CommitLibraryBatch(new(review.Version, review.ReviewId!.Value)), Command(), token));
            Assert.Equal((1, 1L), (worker.LocalEdits, await SubmittedThroughAsync()));
            Assert.Equal("Reviewed offline", await BrowseTitleAsync());

            var empty = Accepted(await dispatcher.QueryAsync(new GetLibraryBatchMode(), request, token));
            Accepted(await dispatcher.SendAsync(new SetLibraryBatchMode(false, empty.Revision), Command(), token));
            var directEdit = Command();
            var update = Edit("Written offline", committed.CatalogRevision);
            var job = Accepted(await dispatcher.SendAsync(update, directEdit, token));
            Assert.Equal(Library, job.LibraryId);
            Assert.Equal(job, Accepted(await dispatcher.SendAsync(update, directEdit, token)));
            Assert.Equal(LibraryJobPhase.Published, Accepted(await dispatcher.QueryAsync(new GetLibraryJob(job.JobId), request, token)).Phase);
            Assert.Equal("Written offline", await BrowseTitleAsync());
            Assert.Equal((2, 2L), (worker.LocalEdits, await SubmittedThroughAsync()));

            var revoked = enrollment with { State = NativeReplicaEnrollmentState.Revoked, AgreementRevision = enrollment.AgreementRevision + 1 };
            Assert.True(Accepted(await ((IRegisteredNativeReplicaRevocationStore)store).RecordRegisteredNativeReplicaRevocationAsync(revoked, token)));
            var denial = Assert.IsType<Outcome<LibraryJobReceipt>.Conflict>(await dispatcher.SendAsync(Edit("Refused", job.Revision), Command(), token));
            Assert.Equal("native-registered-agreement-revoked", denial.Code);
            Assert.Equal("Written offline", Accepted(await dispatcher.QueryAsync(new GetTrackTags(StableItem), request, token)).Tags["title"]);
            Assert.Equal(0, unavailableTransport.Calls);

            CommandContext Command() => new(request, Guid.NewGuid());
            EditTrackTags Edit(string title, long revision) =>
                new(StableItem, ImmutableDictionary<string, string?>.Empty.Add("title", title), revision);
            async Task<long> SubmittedThroughAsync() => Accepted(await ((INativeEditOutbox)store).ReadNativeEditDeliveryPositionAsync(
                Library, Agreement, Desktop, token));
            async Task<string> BrowseTitleAsync()
            {
                var page = Accepted(await dispatcher.QueryAsync(new BrowseCatalog(CatalogCategory.Tracks, new(), new(CatalogSortKey.Title)), request, token));
                return Assert.Single(page.Rows, row => row.Id == StableItem).Title;
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    private sealed class DisconnectedTagHost : HttpMessageHandler
    {
        internal int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromException<HttpResponseMessage>(new HttpRequestException("The registered test Host is disconnected."));
        }
    }
}
