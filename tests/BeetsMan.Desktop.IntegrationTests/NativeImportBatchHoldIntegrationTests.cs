using BeetsMan.Desktop.Adapters.MetadataProviders;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.MetadataProviders;
using BeetsMan.Desktop.Application.NativeIntake;
using BeetsMan.Desktop.Application.NativeManagement;
using BeetsMan.Desktop.Application.Persistence;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static BeetsMan.Testing.NativeImportBatchHoldScenario;
using Oracle = BeetsMan.Testing.NativeImportModeAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Binds reviewed import outcomes to the real native batch publisher and durable peer release boundary.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag, FR-LIBRARY-002#ac-batch-commit and TEST-NATIVELIBRARY-001#ac-mock-then-bind.</remarks>
public sealed partial class NativeImportBatchHoldIntegrationTests
{
    [Theory]
    [InlineData("Complete")]
    [InlineData("HistoricalFailed")]
    [InlineData("TerminalChild")]
    [InlineData("PendingReceipt")]
    [InlineData("PendingOwner")]
    [InlineData("MissingSource")]
    [InlineData("SourceOrder")]
    [InlineData("MemberOrder")]
    [InlineData("MemberIdentity")]
    [InlineData("MemberDigest")]
    [InlineData("MissingMember")]
    [InlineData("UnauthorizedSkip")]
    public async Task BindsExactExistingReceiptThroughProductionPublisher(string kind)
    {
        var expected = Create(kind);
        var owner = new ReceiptOwner(expected);
        var publisher = new NativeManagementBatchPublication(owner);
        var actual = await publisher.PublishAsync(expected.Scope, expected.Review, TestContext.Current.CancellationToken);
        Verify(expected, actual);
        Assert.Equal(1, owner.Calls);
    }

    /// <summary>Observes the exact held seal and persisted accepted native siblings after a late source outcome.</summary>
    /// <remarks>2026-12-13: FR-LIBRARY-002#ac-batch-commit retains approval and withholds deliverable records when a child receipt has a terminal source failure.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "NativeDesktop")]
    public async Task ActualNativeBatchRetainsPrivateSiblingEffectsOnTerminalFailure(bool lateFailure)
    {
        var token = TestContext.Current.CancellationToken;
        using var root = new NativeGuidedImportIntegrationTests.IntakeFixture();
        await root.PrepareAsync(token);
        var stock = new StockAtCommit(lateFailure);
        using var store = LiteDbDesktopPlaylistStore.Open(root.AppDatabase, true);
        var binding = await root.BindAsync(store, token);
        var initial = CreateServices(store, binding, root.Origin, stock);
        var approved = await StageAsync(root, initial.Intake, initial.Batch, token);
        stock.Armed = true;
        var commitCommand = new CommitLibraryBatch(new(approved.Review.Version, approved.Review.ReviewId!.Value));
        var commit = root.Command();
        var outcome = await initial.Batch.HandleAsync(commitCommand, commit, token);
        if (lateFailure)
            AssertTerminal(outcome);
        else
            Assert.Equal(approved.Review.Version, Accepted(outcome).Version);

        var first = await ObserveAsync(store, root, initial.Intake, approved, token);
        AssertDisposition(first, approved, lateFailure, commit.OperationId);
        Assert.Equal(lateFailure ? 1 : 2, stock.ApplyCount);
        var physical = await root.ObserveAsync(token);
        Assert.Contains(physical.Catalog, row => row.Title is "First Light demo");
        Assert.Equal(!lateFailure, physical.Catalog.Any(row => row.Title is "Ferry"));
        store.Dispose();

        using var reopened = LiteDbDesktopPlaylistStore.Open(root.AppDatabase, false);
        var resumed = CreateServices(reopened, binding, root.Origin, stock);
        if (lateFailure)
            AssertTerminal(await resumed.Batch.HandleAsync(new ResumeLibraryBatchCommit(), root.Command(), token));
        var again = await ObserveAsync(reopened, root, resumed.Intake, approved, token);
        AssertDisposition(again, approved, lateFailure, commit.OperationId);
        Assert.Equal(first.Outbox, again.Outbox);
        Assert.Equal(lateFailure ? 1 : 2, stock.ApplyCount);
    }

    private static (NativeGuidedImportHandlers Intake, LibraryBatchHandlers Batch) CreateServices(LiteDbDesktopPlaylistStore store,
        NativeLibraryBinding binding, Guid origin, StockAtCommit stock, bool mixed = false, IApprovedLibraryBatchPublisher? registered = null)
    {
        var ordinary = registered ?? new StandaloneLibraryBatchPublisher(store);
        var batch = new LibraryBatchHandlers(new(binding.LibraryId, origin), store, ordinary,
            nativePublisher: mixed ? new NativeLocalBatchPublisher(store, stock, ordinary) : null);
        var intake = new NativeGuidedImportHandlers(new SelectedOwner(binding, origin), store, stock, new NoRemoteMetadata(),
            new(new NativeImportTagReader(NullLogger.Instance), new NativeImportReplacementFileOwner()), store,
            (_, _, _) => throw new InvalidOperationException("This fixture supplies separately selected files."),
            batches: _ => batch, logger: NullLogger.Instance, defaults: store);
        batch.UseNativeManagement(new NativeManagementBatchPublication(intake));
        return (intake, batch);
    }

    private sealed record ApprovedFixture(NativeImportApproval Approval, LibraryBatchReview Review, Guid ImportOperation, LibraryBatchScope Scope);

    private static async Task<ApprovedFixture> StageAsync(NativeGuidedImportIntegrationTests.IntakeFixture root,
        NativeGuidedImportHandlers intake, LibraryBatchHandlers batch, CancellationToken token,
        Func<Task>? stageSibling = null)
    {
        var select = Accepted(await intake.HandleAsync(new SelectNativeImportSources(root.Intake,
            [root.At(Oracle.CopySource), root.At(Oracle.MoveSource)]), root.Command(), token).ConfigureAwait(false));
        var draft = Accepted(await intake.HandleAsync(new BeginNativeImport(root.Intake, new NativeImportInput.Picked(select.Token)),
            root.Command(), token).ConfigureAwait(false));
        var ready = Accepted(await intake.HandleAsync(new ReviseNativeImport(draft.Id, draft.Revision,
            [.. draft.Sources.Select(source => source.Decision with { Choice = ImportChoiceKind.KeepTags, Mode = NativeGuidedImportMode.Copy })]),
            root.Command(), token).ConfigureAwait(false));
        Assert.Equal(2, ready.Sources.Length);
        var approval = Assert.IsType<NativeImportApproval>(ready.Approval);
        var mode = Accepted(await batch.HandleAsync(new GetLibraryBatchMode(), root.Command().Request, token).ConfigureAwait(false));
        Accepted(await batch.HandleAsync(new SetLibraryBatchMode(true, mode.Revision), root.Command(), token).ConfigureAwait(false));
        if (stageSibling is not null)
            await stageSibling().ConfigureAwait(false);
        var operation = root.Command();
        var staged = Accepted(await intake.HandleAsync(new ApplyNativeImport(approval), operation, token).ConfigureAwait(false));
        Assert.NotNull(staged.BatchStage);
        var review = Accepted(await batch.HandleAsync(new GetLibraryBatchReview(), root.Command().Request, token).ConfigureAwait(false));
        var entry = Assert.Single(review.Entries, entry => entry.OperationId == operation.OperationId);
        Assert.Equal(operation.OperationId, entry.OperationId);
        var intent = Assert.IsType<LibraryBatchChange.NativeImport>(entry.Change).Approved;
        Assert.Equal(approval, intent.Approval);
        return new(approval, review, operation.OperationId, new(intent.Owner.Binding.LibraryId, root.Origin));
    }

    private sealed record OutboxRow(Guid Approval, Guid Operation, string State, int DeliveryTargets);
    private sealed record Readback(NativeImportReceipt Receipt, LibraryBatchSeal? Seal, bool ManagementStarted, int ChangeCount, OutboxRow[] Outbox);

    private static async Task<Readback> ObserveAsync(LiteDbDesktopPlaylistStore store, NativeGuidedImportIntegrationTests.IntakeFixture root,
        NativeGuidedImportHandlers intake, ApprovedFixture approved, CancellationToken token)
    {
        var snapshot = Accepted(await intake.HandleAsync(new GetNativeImport(approved.Approval.ReviewId),
            root.Command().Request, token).ConfigureAwait(false));
        var mode = Accepted(await ((IWriteUnitOfWork<ILibraryBatchRepository>)store).ExecuteAsync(repository =>
            new Outcome<LibraryBatchRecord>.Success(repository.Read(approved.Scope)), token).ConfigureAwait(false));
        var outbox = Accepted(await store.ReadAsync(database => new Outcome<OutboxRow[]>.Success(
            [.. database.GetCollection<BsonDocument>("native_edit_outbox").FindAll().Select(row => new OutboxRow(
                row["Intent"].AsDocument["ApprovalOperationId"].AsGuid, row["Intent"].AsDocument["NativeManagementParentOperationId"].AsGuid,
                row["DeliveryState"].AsDocument["State"].AsString,
                row["DeliveryState"].AsDocument["Agreements"].IsArray ? row["DeliveryState"].AsDocument["Agreements"].AsArray.Count : 0))
                .OrderBy(row => row.Operation)]), token).ConfigureAwait(false));
        return new(Assert.IsType<NativeImportReceipt>(snapshot.Receipt), mode.Seal, mode.NativeManagementStarted, mode.ChangeCount, outbox);
    }

    private static void AssertDisposition(Readback actual, ApprovedFixture approved, bool lateFailure, Guid commit)
    {
        Assert.Equal(approved.ImportOperation, actual.Receipt.OperationId);
        Assert.Equal(approved.Approval, actual.Receipt.Approval);
        Assert.Equal(new[] { NativeImportDisposition.Imported, lateFailure ? NativeImportDisposition.Failed : NativeImportDisposition.Imported },
            actual.Receipt.Sources.Select(result => result.Disposition));
        Assert.Equal(lateFailure ? TerminalDiagnostic : null, actual.Receipt.Sources[1].Diagnostic);
        Assert.Equal(lateFailure, actual.ManagementStarted);
        Assert.Equal(lateFailure ? 1 : 0, actual.ChangeCount);
        Assert.Equal(lateFailure ? commit : null, actual.Seal?.OperationId);
        Assert.Equal(lateFailure ? approved.Review.ReviewId : null, actual.Seal?.Command.Approval.ReviewId);
        Assert.NotEmpty(actual.Outbox);
        Assert.All(actual.Outbox, member =>
        {
            Assert.Equal(commit, member.Approval);
            Assert.Equal(approved.ImportOperation, member.Operation);
            Assert.Equal(lateFailure ? "Accepted" : "Deliverable", member.State);
            if (lateFailure) Assert.Equal(0, member.DeliveryTargets);
        });
    }

    private static void AssertTerminal(Outcome<LibraryBatchCommitReceipt> outcome)
    {
        var held = Assert.IsType<Outcome<LibraryBatchCommitReceipt>.DependencyFailure>(outcome);
        Assert.Equal(TerminalDiagnostic, held.Code);
        Assert.False(held.Retryable);
    }

    private static T Accepted<T>(Outcome<T> result) => Assert.IsType<Outcome<T>.Success>(result).Value;

    private sealed class ReceiptOwner(Case expected) : INativeImportBatchRunner
    {
        internal int Calls { get; private set; }
        public Task<Outcome<bool>> ValidateAsync(NativeApprovedImportIntent intent, CommandContext context, CancellationToken token) =>
            throw new InvalidOperationException("This assertion binds the receipt publication boundary.");

        public Task<Outcome<NativeImportReceipt>> ApplyAsync(NativeApprovedImportIntent intent, CommandContext context, CancellationToken token)
        {
            Assert.Equal(expected.Intent, intent);
            Assert.Equal(expected.Scope.OriginInstanceId, context.Request.OriginInstanceId);
            Assert.Equal(expected.Operation, context.OperationId);
            Calls++;
            return Task.FromResult(expected.Received);
        }
    }

    private sealed class SelectedOwner(NativeLibraryBinding binding, Guid origin) : INativeManagementOwnerResolver
    {
        public Task<Outcome<NativeManagementCatalogOwner>> ResolveAsync(RequestContext context, bool writable, CancellationToken token) =>
            Task.FromResult<Outcome<NativeManagementCatalogOwner>>(context.OriginInstanceId == origin && context.DirectCatalog is null
                ? new Outcome<NativeManagementCatalogOwner>.Success(new(binding, origin, null, null))
                : new Outcome<NativeManagementCatalogOwner>.Invalid([new("fixture-foreign-catalog")]));
    }

    private sealed class NoRemoteMetadata : IMetadataLookup
    {
        public Task<Outcome<MetadataLookupResult>> LookupAsync(LookupMetadata query, CancellationToken token) =>
            throw new InvalidOperationException("Keep tags must not look up remote metadata.");
    }

    private sealed class StockAtCommit(bool lateFailure) : INativeLibraryWorker
    {
        private int checkedSecond;
        internal bool Armed { get; set; }
        internal int ApplyCount { get; private set; }

        public Task<NativeWorkerReply> ExecuteAsync(NativeWorkerRequest request, CancellationToken token)
        {
            if (request.Operation is NativeWorkerOperation.ApplyImportGroup)
                ApplyCount++;
            if (Armed && lateFailure && request.Operation is NativeWorkerOperation.PreviewImportGroup &&
                request.ImportGroup?.Preview?.Members.Any(member => member.Proposed.Title is "Ferry") == true &&
                ++checkedSecond == 2)
                return Task.FromResult(new NativeWorkerReply(NativeWorkerStatus.Invalid, TerminalDiagnostic));
            return NativeCatalogRemovalIntegrationTests.RunAsync(request, token);
        }
    }
}
