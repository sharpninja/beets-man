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
    /// <summary>Follows the selected native Desktop's ordinary CQRS preview, exact approval, batch and private audio route.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review preserves unapproved bytes and stages until the exact batch is approved.</remarks>
    [Theory]
    [InlineData(RemovalMode.CatalogOnly, false)]
    [InlineData(RemovalMode.CatalogAndAudio, false)]
    [InlineData(RemovalMode.CatalogAndAudio, true)]
    public async Task RegisteredNativeRemovalUsesOneReviewedLocalOwnerWhenTheHostIsOffline(RemovalMode mode, bool batchEnabled)
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("beets-registered-removal-");
        try
        {
            var staging = folder.CreateSubdirectory("private").FullName;
            var music = folder.CreateSubdirectory("music");
            var album = music.CreateSubdirectory("album").FullName;
            var path = Path.Combine(album, "track-1.flac");
            var privatePath = Path.Combine(album, "unselected.flac");
            byte[] approvedBytes = [18, 19, 20];
            byte[] privateBytes = [27, 28];
            await File.WriteAllBytesAsync(path, approvedBytes, token);
            await File.WriteAllBytesAsync(privatePath, privateBytes, token);

            var terms = new NativeReplicaEnrollmentTerms(1, Library, Agreement, Desktop, Operator, Library, 4, true, true);
            var enrollment = new NativeReplicaEnrollmentSnapshot(terms, NativeReplicaEnrollmentProtocol.ComputeScopeDigest(terms), 3,
                NativeReplicaEnrollmentState.Active, new DateTimeOffset(2026, 12, 5, 13, 0, 0, TimeSpan.Zero), true, true);
            using var transport = new BaselineTransport(Manifest(enrollment));
            using var client = new HttpClient(transport);
            using var store = LiteDbDesktopPlaylistStore.Open(Path.Combine(folder.FullName, "desktop.db"), true);
            var scope = new LibraryBatchScope(Library, Desktop);
            var worker = new NativeWorker();
            var reader = new LiteDbCatalogReader(store, Library, music.FullName, () => true, batchScope: scope);
            using var configuration = new NativeDesktopConfiguration(new(store.StoreId, Library, store.StoreId, music.FullName),
                store, worker, reader, Desktop);
            var root = Accepted(await store.ApproveReceivingRootAsync(music.FullName, token));
            var baseline = Dispatcher(store, client, worker, enrollment, staging, configuration.OpenAsync);
            var start = new StartRegisteredNativeReplicaBaseline(enrollment, Catalog, root.Id);
            Assert.IsType<Outcome<RegisteredNativeReplicaBaselineReceipt>.DependencyFailure>(await baseline.SendAsync(start, Context(), token));
            Accepted(await baseline.SendAsync(start, Context(), token));

            var audio = new NativeLocalAudioFileOwner();
            var legacy = new StandaloneLibraryBatchPublisher(store);
            var batches = new LibraryBatchHandlers(scope, store, legacy,
                nativePublisher: new NativeLocalBatchPublisher(store, worker, legacy, new NativeRemovalBatchFiles(store, worker, audio)));
            var routes = new RequestDispatcher.Builder().RegisterQuery<BrowseCatalog, CatalogPage>(reader);
            configuration.Register(routes);
            batches.Register(routes);
            new RegisteredNativeTrackCommands(store, reader, worker, scope, batches, audio).RegisterLocalOnly(routes);
            var dispatcher = routes.Build(typeof(GetRemovalPlan), typeof(RemoveTracks), typeof(GetLibraryJob));
            var caller = new RequestContext(Guid.NewGuid(), Desktop);
            var outbox = (INativeEditOutbox)store;

            if (batchEnabled)
                Accepted(await dispatcher.SendAsync(new SetLibraryBatchMode(true, 0), Command(), token));

            var plan = await PreviewAsync();
            var wrongMode = mode == RemovalMode.CatalogOnly ? RemovalMode.CatalogAndAudio : RemovalMode.CatalogOnly;
            Assert.IsType<Outcome<LibraryJobReceipt>.Invalid>(await dispatcher.SendAsync(
                new RemoveTracks(plan.PlanId, plan.CatalogRevision, new(plan.PlanId, wrongMode), plan), Command(), token));
            await OriginalsRemainAsync();

            var confirm = new RemoveTracks(plan.PlanId, plan.CatalogRevision, new(plan.PlanId, plan.Mode), plan);
            var operation = Command();
            var receipt = Accepted(await dispatcher.SendAsync(confirm, operation, token));
            if (batchEnabled)
            {
                Assert.NotNull(receipt.LocalBatch);
                await OriginalsRemainAsync();
                Assert.Empty((await BrowseAsync()).Rows);
                var review = Accepted(await dispatcher.QueryAsync(new GetLibraryBatchReview(), caller, token));
                var change = Assert.IsType<LibraryBatchChange.Remove>(Assert.Single(review.Entries).Change);
                Assert.Equal(plan.Mode, change.Approval.Mode);
                Accepted(await dispatcher.SendAsync(new RevertLibraryBatch(review.Version), Command(), token));
                await OriginalsRemainAsync();
                Assert.Equal(StableItem, Assert.Single((await BrowseAsync()).Rows).Id);

                plan = await PreviewAsync();
                receipt = Accepted(await dispatcher.SendAsync(new RemoveTracks(plan.PlanId, plan.CatalogRevision, new(plan.PlanId, plan.Mode), plan),
                    Command(), token));
                Assert.NotNull(receipt.LocalBatch);
                review = Accepted(await dispatcher.QueryAsync(new GetLibraryBatchReview(), caller, token));
                Accepted(await dispatcher.SendAsync(new CommitLibraryBatch(new(review.Version, review.ReviewId!.Value)), Command(), token));
            }
            else
            {
                Assert.Equal(receipt, Accepted(await dispatcher.SendAsync(confirm, operation, token)));
                var job = Accepted(await dispatcher.QueryAsync(new GetLibraryJob(receipt.JobId), caller, token));
                Assert.Equal(LibraryJobPhase.Published, job.Phase);
            }

            Assert.Equal(1, worker.LocalEdits);
            Assert.Empty((await BrowseAsync()).Rows);
            Assert.Equal(mode == RemovalMode.CatalogOnly, File.Exists(path));
            Assert.Equal(privateBytes, await File.ReadAllBytesAsync(privatePath, token));
            var delivery = Assert.IsType<NativeEditDelivery>(Accepted(await outbox.ReadNativeEditDeliveryAsync(Library, Agreement, Desktop, Operator, 1, token)));
            Assert.Null(delivery.Approval.Intent.Accepted);
            Assert.Null(delivery.Approval.Intent.FileEffect);
            Assert.True(delivery.Readback.WasRemoved);

            CommandContext Command() => new(caller, Guid.NewGuid());
            async Task<CatalogPage> BrowseAsync() => Accepted(await dispatcher.QueryAsync(
                new BrowseCatalog(CatalogCategory.Tracks, new(), new(CatalogSortKey.Title)), caller, token));
            async Task<RemovalPlan> PreviewAsync()
            {
                var catalog = await BrowseAsync();
                return Accepted(await dispatcher.QueryAsync(new GetRemovalPlan(Library, [StableItem], mode, catalog.Revision), caller, token));
            }
            async Task OriginalsRemainAsync()
            {
                Assert.Equal(0, worker.LocalEdits);
                Assert.Equal(approvedBytes, await File.ReadAllBytesAsync(path, token));
                Assert.Equal(0, Accepted(await outbox.ReadNativeEditDeliveryPositionAsync(Library, Agreement, Desktop, token)));
            }
        }
        finally { folder.Delete(recursive: true); }
    }
}
