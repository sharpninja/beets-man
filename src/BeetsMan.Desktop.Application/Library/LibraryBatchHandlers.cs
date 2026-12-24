using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Persistence;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.Library;

/// <summary>Owns the originating desktop's batch review, staging, resolution, and replay checkpoints.</summary>
/// <remarks>2026-11-24: Implement the local operation state machine for FR-LIBRARY-002 and TR-LIBRARY-ARCH-002.</remarks>
public sealed partial class LibraryBatchHandlers(LibraryBatchScope scope, IWriteUnitOfWork<ILibraryBatchRepository> store,
    IApprovedLibraryBatchPublisher publisher, ILibraryBatchImportFiles? importFiles = null,
    IApprovedLibraryBatchPublisher? nativePublisher = null) : IQueryHandler<GetLibraryBatchMode, LibraryBatchMode>,
    IQueryHandler<GetLibraryBatchReview, LibraryBatchReview>, ICommandHandler<SetLibraryBatchMode, LibraryBatchMode>,
    ICommandHandler<CommitLibraryBatch, LibraryBatchCommitReceipt>, ICommandHandler<ResumeLibraryBatchCommit, LibraryBatchCommitReceipt>,
    ICommandHandler<RevertLibraryBatch, LibraryBatchMode>, IQueryHandler<GetLibraryBatchImportReviews, LibraryBatchImportReviews>,
    ICommandHandler<ChooseLibraryBatchImportAction, LibraryBatchImportChoiceReceipt>
{
    private readonly SemaphoreSlim publicationLane = new(1, 1);
    private INativeManagementBatchPublisher? nativeManagement;

    /// <summary>Registers the native management owner for this local scope before dispatch starts.</summary>
    /// <remarks>2026-12-13: FR-LIBRARY-002#ac-batch-commit composes the approved native group and batch owners.</remarks>
    public void UseNativeManagement(INativeManagementBatchPublisher management) => nativeManagement = management;

    /// <summary>Registers the typed control and review requests for this library and local origin.</summary>
    public RequestDispatcher.Builder Register(RequestDispatcher.Builder builder) => builder
        .RegisterQuery<GetLibraryBatchMode, LibraryBatchMode>(this)
        .RegisterQuery<GetLibraryBatchReview, LibraryBatchReview>(this)
        .RegisterQuery<GetLibraryBatchImportReviews, LibraryBatchImportReviews>(this)
        .RegisterCommand<SetLibraryBatchMode, LibraryBatchMode>(this)
        .RegisterCommand<CommitLibraryBatch, LibraryBatchCommitReceipt>(this)
        .RegisterCommand<ResumeLibraryBatchCommit, LibraryBatchCommitReceipt>(this)
        .RegisterCommand<ChooseLibraryBatchImportAction, LibraryBatchImportChoiceReceipt>(this)
        .RegisterCommand<RevertLibraryBatch, LibraryBatchMode>(this);

    /// <inheritdoc />
    public Task<Outcome<LibraryBatchMode>> HandleAsync(GetLibraryBatchMode query, RequestContext context, CancellationToken token) =>
        Authorized(context) ? store.ExecuteAsync(repository =>
        {
            var mode = repository.Read(scope);
            return Success(ProjectMode(mode) with { ImportCleanupPending = ImportCopiesToRelease(repository, mode).Any() });
        }, token) : Denied<LibraryBatchMode>();

    /// <inheritdoc />
    public Task<Outcome<LibraryBatchReview>> HandleAsync(GetLibraryBatchReview query, RequestContext context, CancellationToken token) =>
        Authorized(context) ? store.ExecuteAsync(Review, token) : Denied<LibraryBatchReview>();

    /// <inheritdoc />
    public Task<Outcome<LibraryBatchMode>> HandleAsync(SetLibraryBatchMode command, CommandContext context, CancellationToken token) =>
        Authorized(context.Request) ? OnMutationLaneAsync(() => store.ExecuteAsync(repository => SetMode(repository, command), token), token) : Denied<LibraryBatchMode>();

    /// <inheritdoc />
    public Task<Outcome<LibraryBatchMode>> HandleAsync(RevertLibraryBatch command, CommandContext context, CancellationToken token) =>
        Authorized(context.Request) ? RevertAndReleaseCopiesAsync(command, token) : Denied<LibraryBatchMode>();

    /// <summary>Records one prepared mutation while the mode is active. The operation can never replay outside its batch.</summary>
    /// <remarks>2026-11-24: Keep prepared library changes local for FR-LIBRARY-002#ac-batch-local and ac-batch-revert.</remarks>
    public Task<Outcome<LibraryBatchStageReceipt>> StageAsync(LibraryBatchChange change, CommandContext context, CancellationToken token)
    {
        if (!Authorized(context.Request))
            return Denied<LibraryBatchStageReceipt>();
        return OnMutationLaneAsync(() => StoreStageAsync(change, context.OperationId, token), token);
    }

    /// <inheritdoc />
    public Task<Outcome<LibraryBatchCommitReceipt>> HandleAsync(CommitLibraryBatch command, CommandContext context, CancellationToken token)
    {
        if (!Authorized(context.Request))
            return Denied<LibraryBatchCommitReceipt>();
        if (context.OperationId == Guid.Empty || command.Approval.ReviewId == Guid.Empty)
            return Task.FromResult(Invalid<LibraryBatchCommitReceipt>("library-batch-approval-required"));
        return SubmitCommitAsync(new(context.OperationId, command), token);
    }

    /// <inheritdoc />
    public async Task<Outcome<LibraryBatchCommitReceipt>> HandleAsync(ResumeLibraryBatchCommit command, CommandContext context, CancellationToken token)
    {
        if (!Authorized(context.Request))
            return Invalid<LibraryBatchCommitReceipt>("library-batch-origin-unavailable");
        var saved = await store.ExecuteAsync(repository => Success(repository.Read(scope).Seal), token).ConfigureAwait(false);
        if (saved is not Outcome<LibraryBatchSeal?>.Success { Value: var seal })
            return CopyFailure<LibraryBatchSeal?, LibraryBatchCommitReceipt>(saved);
        return seal is null ? Invalid<LibraryBatchCommitReceipt>("library-batch-no-pending-commit") :
            await SubmitCommitAsync(seal, token).ConfigureAwait(false);
    }

    private async Task<Outcome<LibraryBatchCommitReceipt>> SubmitCommitAsync(LibraryBatchSeal seal, CancellationToken token)
    {
        await publicationLane.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var prepared = await OnMutationLaneAsync(() => store.ExecuteAsync(repository => PrepareCommit(repository, seal), token), token).ConfigureAwait(false);
            if (prepared is not Outcome<CommitPreparation>.Success { Value: var ready })
                return CopyFailure<CommitPreparation, LibraryBatchCommitReceipt>(prepared);
            if (ready.Committed is { } committed)
                return Success(committed);

            var review = ready.Review!;
            var management = nativeManagement;
            var includesManagement = review.Entries.Any(entry => entry.Change.IsNativeManagement);
            if (includesManagement)
            {
                var checkedReview = management is null
                    ? new Outcome<bool>.DependencyFailure("native-management-batch-unavailable", true)
                    : await management.ValidateAsync(scope, review, token).ConfigureAwait(false);
                if (checkedReview is not Outcome<bool>.Success { Value: true })
                    return ready.ManagementStarted ? HoldNativeManagement(checkedReview) :
                        await RejectOrRetainAsync(seal, checkedReview is Outcome<bool>.Success
                            ? Invalid<LibraryBatchCommitReceipt>("native-management-batch-validation-failed")
                            : CopyFailure<bool, LibraryBatchCommitReceipt>(checkedReview)).ConfigureAwait(false);

                if (!ready.ManagementStarted)
                {
                    var begun = await store.ExecuteAsync(repository => BeginManagementPublication(repository, seal), token).ConfigureAwait(false);
                    if (begun is not Outcome<bool>.Success)
                        return CopyFailure<bool, LibraryBatchCommitReceipt>(begun);
                }

                // 2026-12-13: FR-LIBRARY-002#ac-batch-commit requires exact native effects before an irreversible ordinary send.
                var applied = await management!.PublishAsync(scope, review, token).ConfigureAwait(false);
                if (applied is not Outcome<bool>.Success { Value: true })
                    return HoldNativeManagement(applied);

                if (publisher is IApprovedStandaloneBatchPublisher standalone)
                {
                    var ordinary = review with { Entries = [.. review.Entries.Where(entry => !entry.Change.IsNativeManagement)] };
                    if (!ordinary.Entries.IsEmpty && standalone.Owns(ordinary))
                        return await SettleStandaloneMixedBatchAsync(seal, ordinary, token).ConfigureAwait(false);
                }
            }
            var owner = nativePublisher is not null && review.Entries.Any(entry =>
                entry.Change.IsNativeManagement || entry.Change is LibraryBatchChange.NativeMetadata or
                    LibraryBatchChange.Remove { Native: not null } or LibraryBatchChange.TrackRating { Native: not null } or
                    LibraryBatchChange.Favorite { RegisteredNative: not null } or LibraryBatchChange.Playlist { RegisteredCatalog: not null })
                ? nativePublisher : publisher;
            var result = review.Entries.All(entry => entry.Change.IsNativeManagement)
                ? Success(new LibraryBatchCommitReceipt(scope.LibraryId, review.Version, seal.OperationId, 0))
                : await owner.PublishAsync(scope, review, seal.OperationId, token).ConfigureAwait(false);
            if (result is Outcome<LibraryBatchCommitReceipt>.Success { Value: var receipt })
            {
                return await SettleCommitAsync(repository => FinalizeCommit(repository, seal, receipt), CancellationToken.None).ConfigureAwait(false);
            }
            return includesManagement ? HoldNativeManagement(ConvertBatchFailure(result)) :
                await RejectOrRetainAsync(seal, result).ConfigureAwait(false);
        }
        finally { publicationLane.Release(); }
    }

    /// <summary>Commits the standalone ordinary subset, native release, and final exact approval in one store transaction.</summary>
    /// <remarks>2026-12-13: FR-LIBRARY-002#ac-batch-commit leaves both publication streams private until the transaction settles.</remarks>
    private Task<Outcome<LibraryBatchCommitReceipt>> SettleStandaloneMixedBatchAsync(LibraryBatchSeal seal, LibraryBatchReview ordinary,
        CancellationToken token) => SettleCommitAsync(repository =>
    {
        var applied = repository.PublishStandaloneBatch(scope, ordinary, seal.OperationId, token);
        return applied is Outcome<LibraryBatchCommitReceipt>.Success { Value: var receipt }
            ? FinalizeCommit(repository, seal, receipt)
            : HoldNativeManagement(ConvertBatchFailure(applied));
    }, token);

    /// <summary>Settles the durable result on the mutation lane before releasing owned private copies.</summary>
    /// <remarks>2026-12-13: FR-LIBRARY-002#ac-batch-commit keeps failed settlement replayable under the original seal.</remarks>
    private async Task<Outcome<LibraryBatchCommitReceipt>> SettleCommitAsync(
        Func<ILibraryBatchRepository, Outcome<LibraryBatchCommitReceipt>> settle, CancellationToken token)
    {
        var completed = await OnMutationLaneAsync(() => store.ExecuteAsync(settle, token), token).ConfigureAwait(false);
        if (completed is Outcome<LibraryBatchCommitReceipt>.Success && importFiles is not null)
            await RecoverPrivateImportCopiesAsync(CancellationToken.None).ConfigureAwait(false);
        return completed;
    }

    /// <summary>Pins the just-validated seal before invoking any publisher that can make changes.</summary>
    /// <remarks>2026-12-13: FR-LIBRARY-002#ac-batch-commit gives restart a durable distinction between private review and entered publication.</remarks>
    private Outcome<bool> BeginManagementPublication(ILibraryBatchRepository repository, LibraryBatchSeal seal)
    {
        var current = repository.Read(scope);
        if (current.Seal != seal)
            return Conflict<bool>("library-batch-commit-changed", current.Revision);
        repository.Save(scope, current with { NativeManagementStarted = true });
        return Success(true);
    }

    /// <summary>Releases a rejected seal only before any approved publication may have changed an owner.</summary>
    /// <remarks>2026-12-13: FR-LIBRARY-002#ac-batch-commit retains partially applied management for exact recovery.</remarks>
    private async Task<Outcome<LibraryBatchCommitReceipt>> RejectOrRetainAsync(LibraryBatchSeal seal,
        Outcome<LibraryBatchCommitReceipt> result)
    {
        if (result is Outcome<LibraryBatchCommitReceipt>.Invalid or Outcome<LibraryBatchCommitReceipt>.Conflict)
        {
            var released = await store.ExecuteAsync(repository => ReleaseRejectedSeal(repository, seal), CancellationToken.None).ConfigureAwait(false);
            if (released is not Outcome<bool>.Success)
                return CopyFailure<bool, LibraryBatchCommitReceipt>(released);
        }
        return result;
    }

    /// <summary>Retains the seal and entry identities after a native group has entered the publication lane.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review and FR-LIBRARY-002#ac-batch-commit keep a recoverable partial batch private.</remarks>
    private static Outcome<LibraryBatchCommitReceipt> HoldNativeManagement(Outcome<bool> failure) => failure switch
    {
        Outcome<bool>.Cancelled => new Outcome<LibraryBatchCommitReceipt>.Cancelled(),
        Outcome<bool>.DependencyFailure dependency => new Outcome<LibraryBatchCommitReceipt>.DependencyFailure(dependency.Code, dependency.Retryable),
        Outcome<bool>.Conflict conflict => new Outcome<LibraryBatchCommitReceipt>.DependencyFailure(conflict.Code, true),
        Outcome<bool>.Invalid { Issues.Count: > 0 } invalid => new Outcome<LibraryBatchCommitReceipt>.DependencyFailure(invalid.Issues[0].Code, true),
        _ => new Outcome<LibraryBatchCommitReceipt>.DependencyFailure("native-management-batch-effect-unverified", true)
    };

    /// <summary>Preserves a failed existing publisher outcome for management-batch recovery.</summary>
    /// <remarks>2026-12-13: FR-LIBRARY-002#ac-batch-commit keeps the entire entered publication under its original seal.</remarks>
    private static Outcome<bool> ConvertBatchFailure(Outcome<LibraryBatchCommitReceipt> failure) =>
        CopyFailure<LibraryBatchCommitReceipt, bool>(failure);

    private Outcome<LibraryBatchMode> SetMode(ILibraryBatchRepository repository, SetLibraryBatchMode command)
    {
        var current = repository.Read(scope);
        if (current.Revision != command.ExpectedRevision)
            return Conflict<LibraryBatchMode>("stale-library-batch-mode", current.Revision);
        if (command.Enabled == current.BatchId.HasValue)
            return Success(ProjectMode(current));
        if (current.ChangeCount != 0)
            return Conflict<LibraryBatchMode>("library-batch-resolution-required", current.Revision);
        var next = EmptyBatch(current, command.Enabled);
        repository.Save(scope, next);
        return Success(ProjectMode(next));
    }

    private Outcome<LibraryBatchReview> Review(ILibraryBatchRepository repository)
    {
        var current = repository.Read(scope);
        if (current.BatchId is not { } batchId)
            return Invalid<LibraryBatchReview>("library-batch-mode-disabled");
        return Success(ProjectReview(repository, current, batchId));
    }

    private Outcome<LibraryBatchStageReceipt> Stage(ILibraryBatchRepository repository, LibraryBatchChange change, Guid operationId, string fingerprint)
    {
        var current = repository.Read(scope);
        var staged = repository.FindStage(scope, operationId);
        if (repository.IsDirect(scope, operationId) || repository.FindCommit(scope, operationId) is not null || (staged is not null && staged.Fingerprint != fingerprint))
            return Conflict<LibraryBatchStageReceipt>("operation-intent-mismatch", current.Revision);
        if (staged is not null)
            return staged.Receipt.Version.BatchId == current.BatchId ? Success(staged.Receipt) :
                Conflict<LibraryBatchStageReceipt>("library-batch-closed", current.Revision);
        if (current.BatchId is not { } batchId)
            return Invalid<LibraryBatchStageReceipt>("library-batch-mode-disabled");
        if (current.Seal is not null)
            return Conflict<LibraryBatchStageReceipt>("library-batch-commit-in-progress", current.Revision);

        var revision = checked(current.Revision + 1);
        var position = checked(current.ChangeCount + 1);
        var receipt = new LibraryBatchStageReceipt(operationId, new LibraryBatchVersion(batchId, revision), position);
        repository.AddStage(scope, new(receipt, fingerprint), new(operationId, position, change));
        repository.Save(scope, current with { Revision = revision, ChangeCount = position, ReviewId = Guid.NewGuid() });
        return Success(receipt);
    }

    private Outcome<LibraryBatchMode> Revert(ILibraryBatchRepository repository, RevertLibraryBatch command, LibraryBatchSeal? expectedSeal)
    {
        var current = repository.Read(scope);
        if (current.BatchId != command.Version.BatchId || current.Revision != command.Version.Revision)
            return Conflict<LibraryBatchMode>("stale-library-batch-review", current.Revision);
        if (current.Seal != expectedSeal || current.NativeManagementStarted)
            return Conflict<LibraryBatchMode>("library-batch-commit-in-progress", current.Revision);
        if (repository.ReadEntries(scope, command.Version.BatchId).Any(entry => entry.Change.IsNativeManagement))
        {
            var withdrawn = repository.WithdrawNativeManagement(scope, command.Version.BatchId);
            if (withdrawn is not Outcome<bool>.Success)
                return CopyFailure<bool, LibraryBatchMode>(withdrawn);
        }
        repository.RemoveEntries(scope, command.Version.BatchId);
        var next = EmptyBatch(current, command.KeepModeEnabled);
        repository.Save(scope, next);
        return Success(ProjectMode(next));
    }

    private Outcome<CommitPreparation> PrepareCommit(ILibraryBatchRepository repository, LibraryBatchSeal seal)
    {
        var current = repository.Read(scope);
        if (repository.FindCommit(scope, seal.OperationId) is { } prior)
            return prior.Seal == seal ? Success(new CommitPreparation(null, prior.Receipt)) :
                Conflict<CommitPreparation>("operation-intent-mismatch", current.Revision);
        if (repository.IsDirect(scope, seal.OperationId) || repository.FindStage(scope, seal.OperationId) is not null)
            return Conflict<CommitPreparation>("operation-intent-mismatch", current.Revision);
        if (current.Seal is { } pending && pending != seal)
            return Conflict<CommitPreparation>("library-batch-commit-in-progress", current.Revision);

        var approval = seal.Command.Approval;
        if (current.BatchId != approval.Version.BatchId || current.Revision != approval.Version.Revision || current.ReviewId != approval.ReviewId)
            return Conflict<CommitPreparation>("stale-library-batch-review", current.Revision);
        if (current.ChangeCount == 0)
            return Invalid<CommitPreparation>("library-batch-empty");
        if (current.Seal is null)
            repository.Save(scope, current with { Seal = seal });
        return Success(new CommitPreparation(ProjectReview(repository, current, approval.Version.BatchId), null, current.NativeManagementStarted));
    }

    /// <summary>Settles the persisted approval only after validating the complete publication receipt.</summary>
    /// <remarks>2026-11-26: Retain the seal and all reviewed entries on mismatched receipts for FR-LIBRARY-002#ac-batch-commit.</remarks>
    /// <remarks>2026-12-05: FR-LIBRARY-002#ac-batch-commit allocates native delivery positions atomically with the original finalized receipt.</remarks>
    private Outcome<LibraryBatchCommitReceipt> FinalizeCommit(ILibraryBatchRepository repository, LibraryBatchSeal seal, LibraryBatchCommitReceipt receipt)
    {
        if (repository.FindCommit(scope, seal.OperationId) is { } prior && prior.Seal == seal)
            return Success(prior.Receipt);
        var current = repository.Read(scope);
        if (current.Seal != seal)
            return Conflict<LibraryBatchCommitReceipt>("library-batch-commit-changed", current.Revision);

        var approval = seal.Command.Approval;
        if (receipt is null || receipt.LibraryId != scope.LibraryId || receipt.OperationId != seal.OperationId ||
            receipt.Version != approval.Version || current.ReviewId != approval.ReviewId ||
            current.BatchId != approval.Version.BatchId || current.Revision != approval.Version.Revision)
            return ReceiptMismatch();

        var entries = ProjectReview(repository, current, approval.Version.BatchId).Entries;
        var playlistEntries = entries.Where(entry => entry.Change is LibraryBatchChange.Playlist).ToArray();
        var catalogBaseline = entries.Max(entry => entry.Change switch
        {
            LibraryBatchChange.TrackTags tags => tags.ExpectedRevision,
            LibraryBatchChange.NativeMetadata native => native.Intent.ExpectedNativeRevision ?? 0L,
            LibraryBatchChange.TrackRating rating => rating.ExpectedRevision,
            // 2026-11-30: Fence the favorite revision for FR-LIBRARY-002#ac-batch-commit.
            LibraryBatchChange.Favorite favorite => favorite.ExpectedRevision,
            LibraryBatchChange.Organize organize => organize.Plan.CatalogRevision,
            LibraryBatchChange.Remove { Native: { } native } => native.Entries.Max(item => item.ExpectedNativeRevision),
            LibraryBatchChange.Remove remove => remove.Plan.CatalogRevision,
            _ => 0L
        });
        if (receipt.CatalogRevision < 0 || receipt.CatalogRevision <= catalogBaseline &&
            entries.Any(entry => entry.Change is not LibraryBatchChange.Import && !entry.Change.IsNativeManagement))
            return ReceiptMismatch();

        var versions = new Dictionary<Guid, PlaylistVersion>();
        if (!receipt.Playlists.IsDefault)
        {
            foreach (var playlist in receipt.Playlists)
            {
                if (playlist?.Version is not { PlaylistId: var id, Revision: > 0 } || id == Guid.Empty ||
                    !versions.TryAdd(playlist.EntryOperationId, playlist.Version))
                    return ReceiptMismatch();
            }
        }
        if (versions.Count != playlistEntries.Length)
            return ReceiptMismatch();

        var queueSaves = new List<(Guid Operation, PublishedBatchQueueSave Publication)>();
        foreach (var entry in playlistEntries)
        {
            var staged = (LibraryBatchChange.Playlist)entry.Change;
            if (!versions.TryGetValue(entry.OperationId, out var version) ||
                staged.BasePlaylist is { } baseline && (version.PlaylistId != baseline.PlaylistId || version.Revision <= baseline.Revision))
                return ReceiptMismatch();
            if (staged.QueueSource is { } source)
            {
                if (staged.BasePlaylist is null)
                    return ReceiptMismatch();
                queueSaves.Add((entry.OperationId, new(source, version)));
            }
        }
        foreach (var saved in queueSaves)
            repository.RecordPublishedQueueSave(scope, saved.Operation, saved.Publication);
        var named = playlistEntries.Where(entry => entry.Change is LibraryBatchChange.Playlist { QueueSource: null })
            .GroupBy(entry => ((LibraryBatchChange.Playlist)entry.Change).DraftId).Select(group => group.Last());
        foreach (var entry in named)
            repository.BindPublishedDraft(scope, (LibraryBatchChange.Playlist)entry.Change, versions[entry.OperationId]);
        var commit = new LibraryBatchCommitRecord(seal, receipt);
        if ((entries.Any(entry => entry.Change.IsNativeManagement || entry.Change is LibraryBatchChange.NativeMetadata or
                LibraryBatchChange.Remove { Native: not null } or
                LibraryBatchChange.TrackRating { Native: not null } or
                LibraryBatchChange.Favorite { RegisteredNative: not null } or LibraryBatchChange.Playlist { RegisteredCatalog: not null }) ||
            scope.NativeDirectCatalog.HasValue && playlistEntries.Length > 0) &&
            repository.ReleaseNativeEdits(scope, commit) is { } released && released is not Outcome<bool>.Success)
            return CopyFailure<bool, LibraryBatchCommitReceipt>(released);
        repository.RecordCommit(scope, commit);
        repository.RemoveEntries(scope, receipt.Version.BatchId);
        repository.Save(scope, EmptyBatch(current, seal.Command.KeepModeEnabled));
        return Success(receipt);

        static Outcome<LibraryBatchCommitReceipt> ReceiptMismatch() =>
            new Outcome<LibraryBatchCommitReceipt>.DependencyFailure("library-batch-receipt-mismatch", true);
    }

    private Outcome<bool> ReleaseRejectedSeal(ILibraryBatchRepository repository, LibraryBatchSeal seal)
    {
        var current = repository.Read(scope);
        if (current.Seal != seal || current.NativeManagementStarted)
            return Success(false);
        repository.Save(scope, current with { Seal = null });
        return Success(true);
    }

    private LibraryBatchReview ProjectReview(ILibraryBatchRepository repository, LibraryBatchRecord current, Guid batchId)
    {
        var entries = repository.ReadEntries(scope, batchId);
        if (entries.Length != current.ChangeCount || !entries.Select(entry => entry.Position).SequenceEqual(Enumerable.Range(1, current.ChangeCount)))
            throw new InvalidDataException("The local batch does not contain its full ordered review.");
        return new(new(batchId, current.Revision), current.ReviewId, entries);
    }

    private LibraryBatchMode ProjectMode(LibraryBatchRecord current) => new(scope.LibraryId, current.BatchId, current.Revision, current.ChangeCount, current.Seal is not null);

    private static LibraryBatchRecord EmptyBatch(LibraryBatchRecord current, bool enabled) =>
        new(enabled ? Guid.NewGuid() : null, checked(current.Revision + 1), 0);

    private bool Authorized(RequestContext request) => scope.LibraryId != Guid.Empty && scope.OriginInstanceId != Guid.Empty &&
        request.OriginInstanceId == scope.OriginInstanceId && (scope.NativeDirectCatalog is null || request.DirectCatalog == scope.NativeDirectCatalog);

    /// <summary>Validates private staged edits within their exact originating library.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-002#ac-batch-local stages typed native metadata without issuing outbound effects.</remarks>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review, ac-import-retag and ac-organize-remove verify their exact scoped batch source.</remarks>
    private bool ValidChange(LibraryBatchChange change) => change switch
    {
        LibraryBatchChange.TrackTags tags => tags.TrackId != Guid.Empty && tags.ExpectedRevision > 0 && tags.Before is not null && tags.Changes is { Count: > 0 },
        LibraryBatchChange.NativeMetadata { Intent: { Key: { } key } intent } => key.LibraryId == scope.LibraryId &&
            key.OriginInstanceId == scope.OriginInstanceId && key.AgreementId != Guid.Empty && key.OperationId != Guid.Empty &&
            (scope.NativeDirectCatalog is not { } selected || selected.AgreementId == key.AgreementId && selected.LocalCatalogId == intent.LocalCatalogId) &&
            intent.Version == 1 && intent.LocalCatalogId != Guid.Empty && intent.StableEntityId != Guid.Empty &&
            intent.Restoration is null && intent.FileEffect is null && (intent.Accepted is not null || NativeMetadataReplicaValues.IsCatalogOnlyIntent(intent)) &&
            (intent.Before is null ? intent.ExpectedNativeRevision is null or 0 : intent.ExpectedNativeRevision is > 0 and < long.MaxValue),
        LibraryBatchChange.NativeImport { Approved: { } import } => import.Owner.Binding.LibraryId == scope.LibraryId &&
            import.Owner.OriginInstanceId == scope.OriginInstanceId && import.Approval.ReviewId != Guid.Empty &&
            import.Approval.ApprovalId != Guid.Empty && import.Approval.ExpectedRevision > 0 && !import.Sources.IsDefaultOrEmpty &&
            (scope.NativeDirectCatalog is not { } selected || import.Owner.AgreementId == selected.AgreementId &&
                import.Owner.Binding.LocalCatalogId == selected.LocalCatalogId),
        LibraryBatchChange.NativeMaintenance { Review: { } review } => review.Scope.LibraryId == scope.LibraryId &&
            review.Scope.OriginInstanceId == scope.OriginInstanceId && review.Version.ReviewId != Guid.Empty &&
            review.Version.Edition > 0 && !review.Items.IsDefaultOrEmpty &&
            (scope.NativeDirectCatalog is not { } selected || review.Scope.AgreementId == selected.AgreementId &&
                review.Scope.LocalCatalogId == selected.LocalCatalogId),
        LibraryBatchChange.NativeTagEffect { Review: { } review } => review.Scope.LibraryId == scope.LibraryId &&
            review.Scope.OriginInstanceId == scope.OriginInstanceId && review.ReviewId != Guid.Empty &&
            review.Revision > 0 && !review.Targets.IsDefaultOrEmpty &&
            (scope.NativeDirectCatalog is not { } selected || review.Scope.AgreementId == selected.AgreementId &&
                review.Scope.LocalCatalogId == selected.LocalCatalogId),
        LibraryBatchChange.TrackRating rating => rating.TrackId != Guid.Empty && rating.ExpectedRevision > 0 && rating.Rating is not (< 1 or > 5) &&
            (rating.Native is not { } nativeRating || nativeRating.Selection.Track.IsValid() &&
                nativeRating.Selection.Track.StableTrackId == rating.TrackId && nativeRating.Selection.Track.LibraryId == scope.LibraryId &&
                (scope.NativeDirectCatalog is not { } selected || nativeRating.Selection.AgreementId == selected.AgreementId &&
                    nativeRating.Selection.Track.LocalCatalogId == selected.LocalCatalogId)),
        LibraryBatchChange.Favorite favorite => favorite.TrackId != Guid.Empty && favorite.ExpectedRevision >= 0,
        LibraryBatchChange.Import import => !import.Files.IsDefaultOrEmpty && import.Files.All(file => file.FileId != Guid.Empty && file.Size > 0 &&
            !string.IsNullOrWhiteSpace(file.Name) && file.Sha256 is { Length: 64 } && file.Sha256.All(Uri.IsHexDigit)),
        LibraryBatchChange.Organize organize => organize.Plan.LibraryId == scope.LibraryId && organize.Plan.PlanId != Guid.Empty && !organize.Plan.Moves.IsDefaultOrEmpty,
        LibraryBatchChange.Remove remove => remove.Plan.LibraryId == scope.LibraryId && remove.Plan.PlanId != Guid.Empty &&
            remove.Plan.PlanId == remove.Approval.PlanId && remove.Plan.Mode == remove.Approval.Mode && !remove.Plan.TrackIds.IsDefaultOrEmpty &&
            (remove.Native is not { } removal || removal.Scope == scope && removal.IsExact() &&
                removal.MatchesPlan(remove.Plan with { LibraryId = removal.Plan.LibraryId })),
        LibraryBatchChange.Playlist playlist => !playlist.Entries.IsDefault && !string.IsNullOrWhiteSpace(playlist.Name) &&
            (playlist.QueueSource is not null ? playlist.BasePlaylist is not null : playlist.DraftId != Guid.Empty && playlist.DraftRevision > 0),
        _ => false
    };

    private static Task<Outcome<T>> Denied<T>() => Task.FromResult(Invalid<T>("library-batch-origin-unavailable"));
    private static Outcome<T> Success<T>(T value) => new Outcome<T>.Success(value);
    private static Outcome<T> Invalid<T>(string code) => new Outcome<T>.Invalid([new(code)]);
    private static Outcome<T> Conflict<T>(string code, long revision) => new Outcome<T>.Conflict(code, revision);

    internal static Outcome<TResult> CopyFailure<TSource, TResult>(Outcome<TSource> failure) => failure switch
    {
        Outcome<TSource>.Invalid invalid => new Outcome<TResult>.Invalid(invalid.Issues),
        Outcome<TSource>.Conflict conflict => new Outcome<TResult>.Conflict(conflict.Code, conflict.ActualRevision),
        Outcome<TSource>.DependencyFailure error => new Outcome<TResult>.DependencyFailure(error.Code, error.Retryable),
        Outcome<TSource>.Cancelled => new Outcome<TResult>.Cancelled(),
        _ => throw new InvalidOperationException("A failed batch preparation was expected.")
    };

    private sealed record CommitPreparation(LibraryBatchReview? Review, LibraryBatchCommitReceipt? Committed, bool ManagementStarted = false);
}
