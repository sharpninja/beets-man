using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Persistence;
using BeetsMan.Desktop.Tests;
using LiteDB;
using Xunit;
using static BeetsMan.Testing.NativeImportBatchHoldScenario;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeImportBatchHoldIntegrationTests
{
    /// <summary>Binds one actual ordinary save and two selected imports to the standalone batch owner's retained result.</summary>
    /// <remarks>2026-12-13: FR-LIBRARY-002#ac-batch-commit prevents an ordinary playlist from escaping a failed native sibling.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "NativeDesktop")]
    public async Task StandaloneMixedBatchHoldsOrdinaryPlaylistUntilAllNativeSourcesVerify(bool lateFailure)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new NativeGuidedImportIntegrationTests.IntakeFixture();
        await fixture.PrepareAsync(token);
        var stock = new StockAtCommit(lateFailure);
        var playlist = fixture.Command();
        var commit = fixture.Command();
        ApprovedFixture approved;
        MixedBatchIdentity identity;
        BeetsMan.Desktop.Application.Configuration.NativeLibraryBinding binding;
        LibraryBatchCommitReceipt? success = null;
        using (var store = LiteDbDesktopPlaylistStore.Open(fixture.AppDatabase, true))
        {
            binding = await fixture.BindAsync(store, token);
            var service = CreateServices(store, binding, fixture.Origin, stock, mixed: true);
            approved = await StageAsync(fixture, service.Intake, service.Batch, token, async () =>
                Accepted(await service.Batch.StageAsync(new LibraryBatchChange.Playlist(Guid.NewGuid(), 1, null, "Mixed with native", []),
                    playlist, token)));
            var review = approved.Review;
            Assert.Equal([playlist.OperationId, approved.ImportOperation], review.Entries.Select(entry => entry.OperationId));
            var intake = Assert.IsType<LibraryBatchChange.NativeImport>(review.Entries[1].Change);
            identity = new(binding.LibraryId, fixture.Origin, null, commit.OperationId, review.ReviewId!.Value, review.Version.Revision,
                playlist.OperationId, approved.ImportOperation, [.. intake.Approved.Sources.Select(source => source.Source.Id)]);
            stock.Armed = true;
            var outcome = await service.Batch.HandleAsync(new CommitLibraryBatch(new(review.Version, review.ReviewId.Value)), commit, token);
            if (lateFailure)
                AssertTerminal(outcome);
            else
                success = Accepted(outcome);
        }

        using var reopened = LiteDbDesktopPlaylistStore.Open(fixture.AppDatabase, false);
        var resumed = CreateServices(reopened, binding, fixture.Origin, stock, mixed: true);
        var foreign = fixture.Command() with { Request = new(Guid.NewGuid(), Guid.NewGuid()) };
        Assert.IsType<Outcome<LibraryBatchCommitReceipt>.Invalid>(
            await resumed.Batch.HandleAsync(new ResumeLibraryBatchCommit(), foreign, token));
        var persisted = await ObserveAsync(reopened, fixture, resumed.Intake, approved, token);
        var rows = Accepted(await reopened.ReadAsync(database =>
        {
            var playlists = database.GetCollection<BsonDocument>("catalog_playlists").FindAll().Where(row => row["Name"].IsString &&
                string.Equals(row["Name"].AsString, "Mixed with native", StringComparison.Ordinal)).Select(row => row["_id"].AsGuid).ToArray();
            var feed = database.GetCollection<BsonDocument>("direct_peer_changes").FindAll().Select(row => row["_id"].ToString()).ToArray();
            var ownerReceipt = database.GetCollection<BsonDocument>("pending_operations").FindAll().Any(row => row["CommandType"].IsString &&
                string.Equals(row["CommandType"].AsString, "PublishTrackRatingBatch", StringComparison.Ordinal));
            return new Outcome<(Guid[] Playlists, string[] Feed, bool OwnerReceipt)>.Success((playlists, feed, ownerReceipt));
        }, token));
        var state = Accepted(await ((IWriteUnitOfWork<ILibraryBatchRepository>)reopened).ExecuteAsync(repository =>
            new Outcome<(Guid[] Children, Guid? Committed)>.Success((
                [.. repository.ReadEntries(approved.Scope, approved.Review.Version.BatchId)
                    .Select(entry => entry.OperationId)],
                repository.FindCommit(approved.Scope, commit.OperationId)?.Receipt.OperationId)), token));

        if (lateFailure)
        {
            var independentlyVerified = persisted.Receipt.Sources.Where(source => source.Disposition == BeetsMan.Desktop.Application.NativeIntake.NativeImportDisposition.Imported)
                .Select(source => source.Source.Id).ToArray();
            Assert.NotNull(persisted.Seal);
            Assert.Equal(approved.Review.Version, persisted.Seal.Command.Approval.Version);
            Assert.Equal(identity.Review, persisted.Seal.Command.Approval.ReviewId);
            Assert.Equal(identity.Operation, persisted.Seal.OperationId);
            MixedNativeBatchPublicationAssertions.VerifyHeldBeforeOrdinary(new(TerminalDiagnostic, identity, state.Children,
                independentlyVerified, independentlyVerified, [], rows.Playlists, [.. rows.Feed.Select(_ => playlist.OperationId)],
                rows.OwnerReceipt ? identity.Operation : null, [.. persisted.Outbox.Where(row => row.State == "Deliverable")
                    .Select(row => row.Operation)], state.Committed, [], []), identity, TerminalDiagnostic, [identity.NativeSources[0]]);
            var reverted = await resumed.Batch.HandleAsync(new RevertLibraryBatch(approved.Review.Version), fixture.Command(), token);
            Assert.Equal("library-batch-commit-in-progress", Assert.IsType<Outcome<LibraryBatchMode>.Conflict>(reverted).Code);
            AssertTerminal(await resumed.Batch.HandleAsync(new ResumeLibraryBatchCommit(), fixture.Command(), token));
            Assert.Equal(1, stock.ApplyCount);
            return;
        }

        Assert.NotNull(success);
        Assert.NotNull(persisted.Receipt);
        Assert.All(persisted.Receipt.Sources, row =>
            Assert.Equal(BeetsMan.Desktop.Application.NativeIntake.NativeImportDisposition.Imported, row.Disposition));
        Assert.All(persisted.Outbox, row => Assert.Equal("Deliverable", row.State));
        Assert.Empty(state.Children);
        Assert.Equal(commit.OperationId, state.Committed);
        Assert.Null(persisted.Seal);
        Assert.True(rows.OwnerReceipt);
        Assert.Equal(Assert.Single(success.Playlists).Version.PlaylistId, Assert.Single(rows.Playlists));
        var replay = Accepted(await resumed.Batch.HandleAsync(new CommitLibraryBatch(new(approved.Review.Version,
            approved.Review.ReviewId!.Value)), commit, token));
        Assert.Equal(success.OperationId, replay.OperationId);
        Assert.Equal(success.CatalogRevision, replay.CatalogRevision);
        Assert.Equal(success.Playlists.ToArray(), replay.Playlists.ToArray());
        Assert.Equal(2, stock.ApplyCount);
    }

    /// <summary>Checks the Registered transport boundary and entered Revert through the actual native child fault.</summary>
    /// <remarks>2026-12-13: FR-LIBRARY-002#ac-batch-commit and ac-batch-revert forbid submit or withdrawal after this unverified child outcome.</remarks>
    [Fact]
    [Trait("Category", "NativeDesktop")]
    public async Task RegisteredMixedBatchFailureAndEnteredRevertNeverReachHost()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new NativeGuidedImportIntegrationTests.IntakeFixture();
        await fixture.PrepareAsync(token);
        using var transport = new ObserveRegisteredTransport();
        using var client = new HttpClient(transport);
        var endpoint = new Uri("https://127.0.0.1:8443/");
        var worker = new StockAtCommit(true);
        var commit = fixture.Command();
        ApprovedFixture approved;
        BeetsMan.Desktop.Application.Configuration.NativeLibraryBinding binding;
        using (var store = LiteDbDesktopPlaylistStore.Open(fixture.AppDatabase, true))
        {
            binding = await fixture.BindAsync(store, token);
            var services = CreateServices(store, binding, fixture.Origin, worker, mixed: true, registered: Publisher(binding.LibraryId));
            approved = await StageAsync(fixture, services.Intake, services.Batch, token, async () =>
                Accepted(await services.Batch.StageAsync(new LibraryBatchChange.Playlist(Guid.NewGuid(), 1, null, "Registered sibling", []),
                    fixture.Command(), token)));
            worker.Armed = true;
            AssertTerminal(await services.Batch.HandleAsync(new CommitLibraryBatch(new(approved.Review.Version, approved.Review.ReviewId!.Value)),
                commit, token));
        }
        using var reopened = LiteDbDesktopPlaylistStore.Open(fixture.AppDatabase, false);
        var resumed = CreateServices(reopened, binding, fixture.Origin, worker, mixed: true, registered: Publisher(binding.LibraryId));
        var reverted = await resumed.Batch.HandleAsync(new RevertLibraryBatch(approved.Review.Version), fixture.Command(), token);
        Assert.Equal("library-batch-commit-in-progress", Assert.IsType<Outcome<LibraryBatchMode>.Conflict>(reverted).Code);
        AssertTerminal(await resumed.Batch.HandleAsync(new ResumeLibraryBatchCommit(), fixture.Command(), token));
        var observed = await ObserveAsync(reopened, fixture, resumed.Intake, approved, token);
        Assert.Empty(transport.Routes);
        Assert.True(observed.ManagementStarted);
        Assert.Equal(commit.OperationId, observed.Seal!.OperationId);
        Assert.Equal(2, observed.ChangeCount);
        Assert.Equal(1, worker.ApplyCount);

        HttpApprovedLibraryBatchPublisher Publisher(Guid library) => new(client, endpoint, library, new LocalTestCredential());
    }

    private sealed class ObserveRegisteredTransport : HttpMessageHandler
    {
        internal List<string> Routes { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Routes.Add(request.RequestUri!.AbsolutePath);
            throw new HttpRequestException("No request should reach the legacy Registered owner after the native failure.");
        }
    }

    private sealed class LocalTestCredential : IRegisteredHostTokenProvider
    {
        public ValueTask<string?> GetTokenAsync(Guid libraryId, Guid instanceId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<string?>("isolated-fixture-token");
    }
}
