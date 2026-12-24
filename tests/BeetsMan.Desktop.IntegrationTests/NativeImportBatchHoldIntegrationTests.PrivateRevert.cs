using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Adapters.MetadataProviders;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.MediaJobs;
using BeetsMan.Desktop.Application.NativeIntake;
using BeetsMan.Desktop.Application.NativeManagement;
using BeetsMan.Desktop.Application.Persistence;
using BeetsMan.Desktop.Tests;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Oracle = BeetsMan.Testing.NativeImportModeAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeImportBatchHoldIntegrationTests
{
    /// <summary>Reopens a genuinely persisted pre-entry approval after producer unavailability and verifies local Revert.</summary>
    /// <remarks>2026-12-15: FR-LIBRARY-002#ac-batch-revert and TR-NATIVELIBRARY-ARCH-001#ac-contract use the same observations as the mock oracle.</remarks>
    [Theory]
    [InlineData("standalone")]
    [InlineData("legacy registered")]
    [InlineData("selected registered")]
    [InlineData("direct")]
    [Trait("Category", "NativeDesktop")]
    public async Task PreflightTransportFailureLeavesExactMixedSealLocallyRevertible(string route)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new NativeGuidedImportIntegrationTests.IntakeFixture();
        await fixture.PrepareAsync(token);
        var baseline = await fixture.ObserveAsync(token);
        var source = Assert.Single(baseline.Files, file => string.Equals(file.Path, Oracle.CopySource, StringComparison.Ordinal));
        using var transport = new ObserveRegisteredTransport();
        using var client = new HttpClient(transport);
        var stock = new StockAtCommit(false);
        var agreement = Guid.NewGuid();
        var snapshot = Guid.NewGuid();
        var producer = Guid.NewGuid();
        var unavailable = false;
        var withdrawal = new FileLibraryBatchImportStage(fixture.At("private-imports"), fixture.At("library"));
        LibraryBatchVersion version;
        LibraryBatchScope scope;
        Guid reviewId;
        Guid[] children;
        BeetsMan.Desktop.Application.Configuration.NativeLibraryBinding binding;
        CommandContext commit;
        NativeImportApproval approval;

        using (var store = LiteDbDesktopPlaylistStore.Open(fixture.AppDatabase, true))
        {
            binding = await fixture.BindAsync(store, token);
            scope = new(binding.LibraryId, fixture.Origin)
            {
                NativeDirectCatalog = route is "direct" ? new(agreement, binding.LocalCatalogId) : null
            };
            commit = Command();
            var (batch, intake) = Services(store);
            var producerReview = Accepted(await intake.HandleAsync(new BeginNativeImport(fixture.Intake,
                new NativeImportInput.PublishedMedia(producer, 1, [new(0, source.Payload)])), Command(), token));
            producerReview = Accepted(await intake.HandleAsync(new ReviseNativeImport(producerReview.Id, producerReview.Revision,
                [Assert.Single(producerReview.Sources).Decision with { Choice = ImportChoiceKind.KeepTags, Mode = NativeGuidedImportMode.Copy }]),
                Command(), token));
            approval = Assert.IsType<NativeImportApproval>(producerReview.Approval);
            var mode = Accepted(await batch.HandleAsync(new GetLibraryBatchMode(), Command().Request, token));
            Accepted(await batch.HandleAsync(new SetLibraryBatchMode(true, mode.Revision), Command(), token));
            var ordinary = Command();
            var selected = route is "selected registered" ? new RegisteredNativePlaylistScope(binding.LibraryId, agreement, snapshot,
                binding.LocalCatalogId, fixture.Origin, 1, new string('A', 64)) : (RegisteredNativePlaylistScope?)null;
            Accepted(await batch.StageAsync(new LibraryBatchChange.Playlist(Guid.NewGuid(), 1, null, "Private sibling", [],
                RegisteredCatalog: selected), ordinary, token));
            var legacyCopy = Command();
            var copies = Accepted(await withdrawal.CopyAsync(scope, legacyCopy.OperationId, [fixture.At(Oracle.CopySource)], token));
            Accepted(await ((IWriteUnitOfWork<ILibraryBatchRepository>)store).ExecuteAsync(repository =>
            {
                repository.ClaimImportCopies(scope, legacyCopy.OperationId);
                return new Outcome<bool>.Success(true);
            }, token));
            Accepted(await batch.StageAsync(new LibraryBatchChange.Import(copies, Guid.NewGuid()), legacyCopy, token));
            var native = Command();
            Assert.NotNull(Accepted(await intake.HandleAsync(new ApplyNativeImport(approval), native, token)).BatchStage);
            var review = Accepted(await batch.HandleAsync(new GetLibraryBatchReview(), Command().Request, token));
            version = review.Version;
            reviewId = review.ReviewId!.Value;
            children = [ordinary.OperationId, legacyCopy.OperationId, native.OperationId];
            Assert.Equal(children, review.Entries.Select(entry => entry.OperationId));
            unavailable = true;
            var stopped = Assert.IsType<Outcome<LibraryBatchCommitReceipt>.DependencyFailure>(
                await batch.HandleAsync(new CommitLibraryBatch(new(version, reviewId)), commit, token));
            Assert.True(stopped.Retryable);
            Assert.Equal("fixture-producer-offline", stopped.Code);
        }

        var privateFolder = fixture.At("private-imports");
        Assert.Single(Directory.EnumerateFiles(privateFolder, "*", SearchOption.AllDirectories));
        using var reopened = LiteDbDesktopPlaylistStore.Open(fixture.AppDatabase, false);
        var resumed = Services(reopened);
        var before = await Snapshot(false);
        var receipts = await ReadStageReceipts();
        var reviewKey = new NativeManagementReviewKey(binding.LibraryId, binding.LocalCatalogId, fixture.Origin,
            route is "direct" or "selected registered" ? agreement : null, NativeManagementWorkflow.Import, approval.ReviewId);
        var privateReview = Assert.IsType<NativeManagementReviewEntry>(
            Accepted(await ((INativeManagementReviewStore)reopened).ReadAsync(reviewKey, token)));
        Assert.Equal(NativeManagementReviewState.Staged, privateReview.State);
        Assert.Equal(version.BatchId, privateReview.BatchId);
        Assert.Equal(children[^1], privateReview.OperationId);
        Assert.Equal(new LibraryBatchApproval(version, reviewId), (await ReadRecord()).Seal!.Command.Approval);
        var outcome = await resumed.Batch.HandleAsync(new RevertLibraryBatch(version), Command(), token);
        var after = await Snapshot(outcome is Outcome<LibraryBatchMode>.Success);
        MixedNativeBatchPublicationAssertions.VerifyPrivateRevert(before, after, commit.OperationId, reviewId, children);
        Assert.False(Accepted(outcome).ImportCleanupPending);
        Assert.Equal(receipts, await ReadStageReceipts());
        var withdrawnReview = Assert.IsType<NativeManagementReviewEntry>(
            Accepted(await ((INativeManagementReviewStore)reopened).ReadAsync(reviewKey, token)));
        Assert.Equal(NativeManagementReviewState.Cancelled, withdrawnReview.State);
        Assert.Equal(privateReview.OperationId, withdrawnReview.OperationId);
        Assert.Equal(privateReview.PayloadSha256, withdrawnReview.PayloadSha256);
        Assert.Empty(Directory.EnumerateFiles(privateFolder, "*", SearchOption.AllDirectories));
        Oracle.VerifyUnchanged(baseline, await fixture.ObserveAsync(token));

        CommandContext Command()
        {
            var command = fixture.Command();
            return command with { Request = command.Request with { DirectCatalog = scope.NativeDirectCatalog } };
        }

        (LibraryBatchHandlers Batch, NativeGuidedImportHandlers Intake) Services(LiteDbDesktopPlaylistStore store)
        {
            IApprovedLibraryBatchPublisher ordinary = route is "legacy registered" or "selected registered"
                ? new HttpApprovedLibraryBatchPublisher(client, new Uri("https://127.0.0.1:8443/"), binding.LibraryId,
                    new LocalTestCredential(), withdrawal)
                : new StandaloneLibraryBatchPublisher(store);
            var native = new NativeLocalBatchPublisher(store, stock, ordinary);
            var batch = route is "direct"
                ? new LibraryBatchHandlers(scope, store, new DirectNativePlaylistBatchPublisher(store, stock, native), withdrawal)
                : new LibraryBatchHandlers(scope, store, ordinary, withdrawal, native);
            var shared = route is "direct" or "selected registered";
            var owner = new NativeManagementCatalogOwner(binding, fixture.Origin, shared ? agreement : null,
                shared ? snapshot : null);
            var intake = new NativeGuidedImportHandlers(new ScopedPreflightOwner(owner, scope), store, stock, new NoRemoteMetadata(),
                new(new NativeImportTagReader(NullLogger.Instance), new NativeImportReplacementFileOwner()), store,
                (_, _, _) => Task.FromResult<Outcome<MediaImportDraft>>(unavailable
                    ? new Outcome<MediaImportDraft>.DependencyFailure("fixture-producer-offline", true)
                    : new Outcome<MediaImportDraft>.Success(new(producer, 1, new(binding.LibraryId, binding.LocalCatalogId),
                        [new(fixture.At(source.Path), source.Payload, new(source.EmbeddedTitle, null, null, null, 1))]))),
                batches: _ => batch, logger: NullLogger.Instance, defaults: store);
            batch.UseNativeManagement(new NativeManagementBatchPublication(intake));
            return (batch, intake);
        }

        async Task<LibraryBatchRecord> ReadRecord() => Accepted(await ((IWriteUnitOfWork<ILibraryBatchRepository>)reopened)
            .ExecuteAsync(repository => new Outcome<LibraryBatchRecord>.Success(repository.Read(scope)), token));

        async Task<LibraryBatchStageRecord[]> ReadStageReceipts() => Accepted(await ((IWriteUnitOfWork<ILibraryBatchRepository>)reopened)
            .ExecuteAsync(repository => new Outcome<LibraryBatchStageRecord[]>.Success(
                [.. children.Select(id => Assert.IsType<LibraryBatchStageRecord>(repository.FindStage(scope, id)))]), token));

        async Task<MixedNativeBatchPublicationAssertions.PrivateRevertObservation> Snapshot(bool reverted)
        {
            var record = await ReadRecord();
            var retained = Accepted(await ((IWriteUnitOfWork<ILibraryBatchRepository>)reopened).ExecuteAsync(repository =>
                new Outcome<(Guid[] Children, int Published)>.Success((
                    [.. repository.ReadEntries(scope, version.BatchId).Select(entry => entry.OperationId)],
                    repository.FindCommit(scope, commit.OperationId) is null ? 0 : 1)), token));
            var effects = Accepted(await reopened.ReadAsync(database => new Outcome<(int Published, int Native)>.Success((
                database.GetCollection<BsonDocument>("catalog_playlists").Count() +
                database.GetCollection<BsonDocument>("direct_peer_changes").Count(),
                database.GetCollection<BsonDocument>("native_edit_outbox").Count())), token));
            return new(record.Seal?.OperationId, record.Seal?.Command.Approval.ReviewId, retained.Children,
                record.NativeManagementStarted, reverted, transport.Routes.Count, retained.Published + effects.Published,
                stock.ApplyCount + effects.Native);
        }
    }

    private sealed class ScopedPreflightOwner(NativeManagementCatalogOwner owner, LibraryBatchScope scope) : INativeManagementOwnerResolver
    {
        public Task<Outcome<NativeManagementCatalogOwner>> ResolveAsync(RequestContext context, bool writable, CancellationToken token) =>
            Task.FromResult<Outcome<NativeManagementCatalogOwner>>(context.OriginInstanceId == scope.OriginInstanceId &&
                context.DirectCatalog == scope.NativeDirectCatalog
                ? new Outcome<NativeManagementCatalogOwner>.Success(owner)
                : new Outcome<NativeManagementCatalogOwner>.Invalid([new("fixture-foreign-catalog")]));
    }
}
