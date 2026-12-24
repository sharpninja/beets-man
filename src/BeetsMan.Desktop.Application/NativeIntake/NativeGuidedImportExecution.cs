using System.Collections.Concurrent;
using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.MediaJobs;
using BeetsMan.Desktop.Application.NativeManagement;
using BeetsMan.Host.Contracts.V1;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Application.NativeIntake;

public sealed partial class NativeGuidedImportHandlers
{
    private readonly ConcurrentDictionary<NativeManagementReviewKey, byte> running = new();

    /// <inheritdoc />
    public async Task<Outcome<NativeImportReceipt>> HandleAsync(ApplyNativeImport command, CommandContext context, CancellationToken token)
    {
        if (command.Approval is not { ReviewId: var id, ApprovalId: var approvalId } approval ||
            id == Guid.Empty || approvalId == Guid.Empty || context.OperationId == Guid.Empty)
            return Invalid<NativeImportReceipt>("native-import-approval-required");
        var loaded = await LoadAsync(id, context.Request, writable: true, token).ConfigureAwait(false);
        if (loaded is not Outcome<NativeLoadedImport>.Success { Value: var current })
            return Failure<NativeLoadedImport, NativeImportReceipt>(loaded);
        if (Replay(current.Payload, approval, context.OperationId) is { } previous)
            return await ResumeCompletedCleanupAsync(current, previous, context, false, token).ConfigureAwait(false);
        if (!TryApproved(current, approval, out var intent) || current.Entry.OperationId is { } op && op != context.OperationId)
            return Conflict<NativeImportReceipt>("native-import-approval-stale", current.Payload.Review.Revision);

        var fence = await CurrentFenceAsync(current, token).ConfigureAwait(false);
        if (fence is not Outcome<NativeManagementReviewEntry?>.Success { Value: var pointer })
            return Failure<NativeManagementReviewEntry?, NativeImportReceipt>(fence);
        var batch = batches?.Invoke(context.Request);
        if (batch is null)
            return current.Entry.State == NativeManagementReviewState.Staged
                ? Conflict<NativeImportReceipt>("native-import-staged-for-batch") :
                await RunAsync(intent, current, context, false, token).ConfigureAwait(false);

        return await batch.RouteMutationAsync<LibraryBatchChange.NativeImport, NativeImportReceipt>(context,
            directToken => RunAsync(intent, current, context, false, directToken),
            prepareToken => CheckBatchStageAsync(intent, current, prepareToken),
            change => change.Approved.Approval == approval,
            (change, stage) => new(context.OperationId, change.Approved.Approval, [], stage),
            token, (stage, stageToken) => store.StageAsync(current.Entry with { State = NativeManagementReviewState.Staged, OperationId = context.OperationId },
                current.Entry.Revision, stage, stageToken, pointer is null ? null : new(pointer.Key, pointer.Revision))).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<Outcome<bool>> ValidateAsync(NativeApprovedImportIntent intent, CommandContext context, CancellationToken token)
    {
        var read = await LoadAsync(intent.Approval.ReviewId, context.Request, writable: true, token).ConfigureAwait(false);
        if (read is not Outcome<NativeLoadedImport>.Success { Value: var current })
            return Failure<NativeLoadedImport, bool>(read);
        if (!TryApproved(current, intent.Approval, out var retained) || retained.Owner != intent.Owner || !ValidDigest(intent) ||
            current.Entry.OperationId != context.OperationId || current.Entry.BatchId is null ||
            current.Entry.State is not (NativeManagementReviewState.Staged or NativeManagementReviewState.Applying or
                NativeManagementReviewState.Completed))
            return Conflict<bool>("native-import-batch-approval-stale", current.Payload.Review.Revision);
        if (Replay(current.Payload, intent.Approval, context.OperationId) is not null) return Success(true);
        var owner = current.Owner;
        var binding = owner.Binding;
        var progress = current.Payload.Execution;
        if (progress is null && retained.Producer is { } producer)
        {
            var verified = await VerifyProducerAsync(producer, context, binding, token).ConfigureAwait(false);
            if (verified is not Outcome<ImmutableArray<MediaPublishedFile>>.Success { Value: var published })
                return Failure<ImmutableArray<MediaPublishedFile>, bool>(verified);
            if (!ProducerFactsMatch(retained, published)) return Conflict<bool>("native-import-producer-facts-changed");
        }

        try
        {
            for (var index = 0; index < retained.Sources.Length; index++)
            {
                var source = retained.Sources[index];
                var phase = progress?.Sources[index];
                if (phase is { Phase: NativeImportPhase.Completed } || source.Plan is not { Duplicate: null } plan ||
                    source.Decision.Choice == ImportChoiceKind.Skip || source.Decision.Collision == NativeImportCollisionChoice.Skip)
                    continue;
                var key = new NativeImportOperationKey(binding.LibraryId, binding.LocalCatalogId, owner.OriginInstanceId,
                    context.OperationId, source.Source.Id, owner.AgreementId);
                var group = new NativeImportGroupIntent(key, Locations(binding), plan);
                var approval = new NativeApprovedImportGroup(group, NativeApprovedImportGroup.ComputeDigest(group));
                if (phase is { Phase: NativeImportPhase.ApplyingNative or NativeImportPhase.Retiring })
                {
                    await NativeImportFiles.VerifyPublishedAsync(phase.Files, binding.MusicRoot, token).ConfigureAwait(false);
                    await files.VerifyReplacedAsync(source, binding, context.OperationId, token).ConfigureAwait(false);
                    var known = await worker.ExecuteAsync(new NativeWorkerRequest(NativeWorkerOperation.ReadImportGroupOutcome,
                        group.Locations, ImportGroup: new(Approval: approval)), token).ConfigureAwait(false);
                    if (known is { Status: NativeWorkerStatus.Success, ImportGroup.Readback: { } result } &&
                        result.Key == key && result.Digest == approval.Digest)
                        continue;
                    if (phase.Phase == NativeImportPhase.Retiring || known.Status != NativeWorkerStatus.Pending)
                        return WorkerFailure<bool>(known, "native-import-native-result-unverified");
                }

                if (!await ReplaceMappingsAreCurrentAsync(binding, plan, token).ConfigureAwait(false))
                    return Conflict<bool>("native-import-replace-native-revision-changed");
                await files.VerifySourcesAsync(source, token).ConfigureAwait(false);
                await files.VerifyDestinationAdmissionAsync(source, binding, context.OperationId,
                    phase is { Phase: NativeImportPhase.Publishing or NativeImportPhase.ApplyingNative }, token).ConfigureAwait(false);
                var preview = await worker.ExecuteAsync(new NativeWorkerRequest(NativeWorkerOperation.PreviewImportGroup, group.Locations,
                    ImportGroup: new(Preview: plan.ToPreview())), token).ConfigureAwait(false);
                if (preview is not { Status: NativeWorkerStatus.Success, ImportGroup.Plan: { Duplicate: null } currentPlan } ||
                    NativeApprovedImportGroup.ComputeDigest(group with { Plan = currentPlan }) != approval.Digest)
                    return Conflict<bool>(preview.Code ?? "native-import-native-plan-changed");
            }
        }
        catch (Exception error) when (IsFileError(error))
        {
            log.LogWarning(error, "Could not verify staged native import {ReviewId}.", intent.Approval.ReviewId);
            return Conflict<bool>(error is NativeImportFileException owned ? owned.Code : "native-import-file-effect-unavailable");
        }
        return Success(true);
    }

    /// <inheritdoc />
    public async Task<Outcome<NativeImportReceipt>> ApplyAsync(NativeApprovedImportIntent intent, CommandContext context,
        CancellationToken cancellationToken)
    {
        var loaded = await LoadAsync(intent.Approval.ReviewId, context.Request, writable: true, cancellationToken).ConfigureAwait(false);
        if (loaded is not Outcome<NativeLoadedImport>.Success { Value: var current })
            return Failure<NativeLoadedImport, NativeImportReceipt>(loaded);
        if (!TryApproved(current, intent.Approval, out var retained) || intent.Owner != retained.Owner ||
            !ValidDigest(intent) || current.Entry.OperationId != context.OperationId ||
            current.Entry.BatchId is null || current.Entry.State is not (NativeManagementReviewState.Staged or
                NativeManagementReviewState.Applying or NativeManagementReviewState.Completed))
            return Conflict<NativeImportReceipt>("native-import-batch-approval-stale", current.Payload.Review.Revision);
        return Replay(current.Payload, intent.Approval, context.OperationId) is { } result ?
            await ResumeCompletedCleanupAsync(current, result, context, true, cancellationToken).ConfigureAwait(false) :
            await RunAsync(retained, current, context, true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reenters the original scoped operation only for a current completed receipt and its retained approval.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag keeps older history read-only and never repeats native effects for cleanup.</remarks>
    private Task<Outcome<NativeImportReceipt>> ResumeCompletedCleanupAsync(NativeLoadedImport current, NativeImportReceipt receipt,
        CommandContext context, bool fromBatch, CancellationToken token) => OwnsCompletedCleanup(current, receipt) &&
        TryApproved(current, receipt.Approval, out var intent) ? RunAsync(intent, current, context, fromBatch, token) :
        Task.FromResult(Success(receipt));

    private static bool OwnsCompletedCleanup(NativeLoadedImport current, NativeImportReceipt receipt) =>
        current.Entry.State == NativeManagementReviewState.Completed && current.Entry.OperationId == receipt.OperationId &&
        current.Payload.Execution?.OperationId == receipt.OperationId && current.Payload.Receipt is { } stored &&
        stored.OperationId == receipt.OperationId && stored.Approval == receipt.Approval;

    private async Task<Outcome<NativeManagementReviewEntry?>> CurrentFenceAsync(NativeLoadedImport current, CancellationToken token)
    {
        if (current.Entry.State != NativeManagementReviewState.Draft) return Success<NativeManagementReviewEntry?>(null);
        var pointer = await ReadCurrentAsync(current.Owner, current.Payload.Owner.IntakeOwnerId, token).ConfigureAwait(false);
        if (pointer is not Outcome<NativeManagementReviewEntry?>.Success { Value: var active })
            return pointer;
        return NamesReview(active, current.Entry.Key.ReviewId) ? pointer :
            Conflict<NativeManagementReviewEntry?>("native-import-review-superseded", current.Payload.Review.Revision);
    }

    private static Task<Outcome<LibraryBatchChange.NativeImport>> CheckBatchStageAsync(NativeApprovedImportIntent intent,
        NativeLoadedImport current, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(current.Entry.State == NativeManagementReviewState.Draft
            ? Success(new LibraryBatchChange.NativeImport(intent))
            : Conflict<LibraryBatchChange.NativeImport>("native-import-staged-approval-changed", current.Payload.Review.Revision));
    }

    private async Task<Outcome<NativeImportReceipt>> RunAsync(NativeApprovedImportIntent intent, NativeLoadedImport initial,
        CommandContext context, bool fromBatch, CancellationToken token)
    {
        if (!running.TryAdd(initial.Entry.Key, 0))
            return Replay(initial.Payload, intent.Approval, context.OperationId) is { } known ? Success(known) :
                Conflict<NativeImportReceipt>("native-import-operation-running", initial.Payload.Review.Revision);
        try
        {
            var reloaded = await LoadAsync(intent.Approval.ReviewId, context.Request, writable: true, token).ConfigureAwait(false);
            if (reloaded is not Outcome<NativeLoadedImport>.Success { Value: var current })
                return Failure<NativeLoadedImport, NativeImportReceipt>(reloaded);
            if (Replay(current.Payload, intent.Approval, context.OperationId) is { } previous)
            {
                if (OwnsCompletedCleanup(current, previous) && TryApproved(current, previous.Approval, out var exact))
                    await CleanCompletedImportAsync(current, exact).ConfigureAwait(false);
                return Success(previous);
            }
            if (!TryApproved(current, intent.Approval, out var approved) ||
                current.Entry.OperationId is { } operation && context.OperationId != operation ||
                current.Entry.State == NativeManagementReviewState.Staged && !fromBatch)
                return Conflict<NativeImportReceipt>("native-import-approval-stale", current.Payload.Review.Revision);
            return await ExecuteCurrentAsync(approved, current, context, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new Outcome<NativeImportReceipt>.Cancelled();
        }
        finally { running.TryRemove(initial.Entry.Key, out _); }
    }

    private async Task<Outcome<NativeImportReceipt>> ExecuteCurrentAsync(NativeApprovedImportIntent intent,
        NativeLoadedImport current, CommandContext context, CancellationToken token)
    {
        var operation = context.OperationId;
        if (current.Payload.Execution is null)
        {
            if (intent.Producer is { } producer)
            {
                var verified = await VerifyProducerAsync(producer, context, current.Owner.Binding, token).ConfigureAwait(false);
                if (verified is not Outcome<ImmutableArray<MediaPublishedFile>>.Success { Value: var publications })
                    return Failure<ImmutableArray<MediaPublishedFile>, NativeImportReceipt>(verified);
                if (!ProducerFactsMatch(intent, publications))
                    return Conflict<NativeImportReceipt>("native-import-producer-facts-changed");
            }
            var planned = new NativeImportExecution(operation,
                [.. intent.Sources.Select(source => new NativeImportExecutionSource(source.Source.Id, NativeImportPhase.Preparing, [], null, []))]);
            var set = await SaveStateAsync(current, planned, null, token).ConfigureAwait(false);
            if (set is not Outcome<NativeLoadedImport>.Success { Value: var admitted })
                return Failure<NativeLoadedImport, NativeImportReceipt>(set);
            current = admitted;
        }
        if (current.Payload.Execution!.OperationId != operation)
            return Conflict<NativeImportReceipt>("native-import-operation-changed");
        for (var index = 0; index < intent.Sources.Length; index++)
        {
            var result = await ExecuteSourceAsync(current, intent.Sources[index], index, token).ConfigureAwait(false);
            if (result is not Outcome<NativeLoadedImport>.Success { Value: var changed })
                return Failure<NativeLoadedImport, NativeImportReceipt>(result);
            current = changed;
        }
        var completed = current.Payload.Execution!;
        var ordered = current.Payload.Carried.Concat(completed.Sources.Select(source => source.Result!))
            .OrderBy(result => result.Source.Ordinal).ToImmutableArray();
        var receipt = new NativeImportReceipt(operation, intent.Approval, ordered);
        var saved = await SaveStateAsync(current, completed, receipt, token).ConfigureAwait(false);
        if (saved is not Outcome<NativeLoadedImport>.Success { Value: var done })
            return Failure<NativeLoadedImport, NativeImportReceipt>(saved);
        await CleanCompletedImportAsync(done, intent).ConfigureAwait(false);
        return Success(receipt);
    }

    /// <summary>Releases only approved private leftovers of sources individually verified before the committed receipt.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag preserves the successful receipt while optional cleanup can be retried.</remarks>
    private async Task CleanCompletedImportAsync(NativeLoadedImport current, NativeApprovedImportIntent intent)
    {
        var execution = current.Payload.Execution!;
        if (execution.Sources.Length != intent.Sources.Length) return;
        for (var index = 0; index < intent.Sources.Length; index++)
        {
            var source = intent.Sources[index];
            var progress = execution.Sources[index];
            if (progress.SourceId != source.Source.Id || progress.Phase != NativeImportPhase.Completed ||
                progress.Result?.Disposition is not (NativeImportDisposition.Imported or NativeImportDisposition.Replaced))
                continue;
            try
            {
                await files.CompleteReplacementsAsync(source, current.Owner.Binding, execution.OperationId).ConfigureAwait(false);
            }
            catch (Exception error) when (IsFileError(error))
            {
                log.LogWarning(error, "Could not remove the verified backup for completed import source {SourceId}.", source.Source.Id);
            }
            if (progress.Scratch is not { IsDefaultOrEmpty: false } scratch) continue;
            foreach (var stage in scratch)
            {
                try
                {
                    await files.CompleteScratchAsync(source, current.Owner.Binding, execution.OperationId, stage).ConfigureAwait(false);
                }
                catch (Exception error) when (IsFileError(error))
                {
                    log.LogWarning(error, "Could not remove verified staging data for completed import source {SourceId}.", source.Source.Id);
                }
            }
        }
    }

    private async Task<Outcome<NativeLoadedImport>> ExecuteSourceAsync(NativeLoadedImport current,
        NativeImportSourceIntent source, int index, CancellationToken token)
    {
        var execution = current.Payload.Execution!;
        var progress = execution.Sources[index];
        if (progress.SourceId != source.Source.Id)
            return Conflict<NativeLoadedImport>("native-import-retained-source-changed");
        if (progress.Phase == NativeImportPhase.Completed)
            return Success(current);
        var binding = current.Owner.Binding;
        var plan = source.Plan;
        if (source.Decision.Choice == ImportChoiceKind.Skip || source.Decision.Collision == NativeImportCollisionChoice.Skip ||
            plan is null || plan.Duplicate is not null)
        {
            var duplicate = plan?.Duplicate;
            var disposition = duplicate is not null ? NativeImportDisposition.Duplicate :
                source.Decision.Choice == ImportChoiceKind.Skip ? NativeImportDisposition.Skipped : NativeImportDisposition.Failed;
            var result = new NativeImportSourceResult(source.Source, disposition, duplicate?.Album,
                duplicate is null ? [] : [.. duplicate.Items], [], source.Diagnostic)
            {
                ExplicitDuplicateSkip = duplicate is not null && source.Decision.Collision == NativeImportCollisionChoice.Skip
            };
            return await CompleteSourceAsync(current, index, result, token).ConfigureAwait(false);
        }

        var groupKey = new NativeImportOperationKey(binding.LibraryId, binding.LocalCatalogId, current.Owner.OriginInstanceId,
            execution.OperationId, source.Source.Id, current.Owner.AgreementId);
        var workerIntent = new NativeImportGroupIntent(groupKey, Locations(binding), plan);
        var approval = new NativeApprovedImportGroup(workerIntent, NativeApprovedImportGroup.ComputeDigest(workerIntent));
        var recovering = progress.Phase != NativeImportPhase.Preparing;
        try
        {
            if (progress.Phase == NativeImportPhase.Preparing)
            {
                if (!await ReplaceMappingsAreCurrentAsync(binding, plan, token).ConfigureAwait(false))
                    return await CompleteSourceAsync(current, index, new(source.Source, NativeImportDisposition.Failed, null, [], [],
                        "native-import-replace-native-revision-changed"), token).ConfigureAwait(false);
                await files.VerifySourcesAsync(source, token).ConfigureAwait(false);
                await files.VerifyDestinationAdmissionAsync(source, binding, execution.OperationId, false, token)
                    .ConfigureAwait(false);
                var stock = await worker.ExecuteAsync(new NativeWorkerRequest(NativeWorkerOperation.PreviewImportGroup, workerIntent.Locations,
                    ImportGroup: new(Preview: plan.ToPreview())), token).ConfigureAwait(false);
                if (stock is not { Status: NativeWorkerStatus.Success, ImportGroup.Plan: { Duplicate: null } fresh } ||
                    NativeApprovedImportGroup.ComputeDigest(workerIntent with { Plan = fresh }) != approval.Digest)
                    return await CompleteSourceAsync(current, index, new(source.Source, NativeImportDisposition.Failed, null, [], [],
                        stock.Code ?? "native-import-native-plan-changed"), token).ConfigureAwait(false);
                var entered = await AdvanceSourceAsync(current, index, progress with { Phase = NativeImportPhase.Publishing }, token)
                    .ConfigureAwait(false);
                if (entered is not Outcome<NativeLoadedImport>.Success { Value: var publishing }) return entered;
                current = publishing;
                progress = current.Payload.Execution!.Sources[index];
            }
            if (progress.Phase == NativeImportPhase.Publishing)
            {
                if (!await ReplaceMappingsAreCurrentAsync(binding, plan, token).ConfigureAwait(false))
                    return await AbortReplacementAsync(current, source, index, "native-import-replace-native-revision-changed", token)
                        .ConfigureAwait(false);
                await files.VerifySourcesAsync(source, token).ConfigureAwait(false);
                var verified = await files.PublishAsync(source, binding, execution.OperationId, recovering, token).ConfigureAwait(false);
                var advanced = await AdvanceSourceAsync(current, index, progress with
                {
                    Phase = NativeImportPhase.ApplyingNative,
                    Files = verified.Files,
                    Scratch = verified.Scratch
                }, token).ConfigureAwait(false);
                if (advanced is not Outcome<NativeLoadedImport>.Success { Value: var published }) return advanced;
                current = published;
                progress = current.Payload.Execution!.Sources[index];
            }
            await NativeImportFiles.VerifyPublishedAsync(progress.Files, binding.MusicRoot, token).ConfigureAwait(false);
            await files.VerifyReplacedAsync(source, binding, execution.OperationId, token).ConfigureAwait(false);
            var outcome = await worker.ExecuteAsync(new NativeWorkerRequest(NativeWorkerOperation.ReadImportGroupOutcome,
                workerIntent.Locations, ImportGroup: new(Approval: approval)), token).ConfigureAwait(false);
            if (progress.Phase == NativeImportPhase.ApplyingNative && outcome.Status == NativeWorkerStatus.Pending)
            {
                if (!await ReplaceMappingsAreCurrentAsync(binding, plan, token).ConfigureAwait(false))
                    return await AbortReplacementAsync(current, source, index, "native-import-replace-native-revision-changed", token)
                        .ConfigureAwait(false);
                var applied = await worker.ExecuteAsync(new NativeWorkerRequest(NativeWorkerOperation.ApplyImportGroup,
                    workerIntent.Locations, ImportGroup: new(Approval: approval)), token).ConfigureAwait(false);
                if (applied.Status is not (NativeWorkerStatus.Success or NativeWorkerStatus.Pending))
                {
                    if (plan.Collision?.Choice == NativeImportCollisionChoice.Replace &&
                        applied.Status is NativeWorkerStatus.Invalid or NativeWorkerStatus.Stale or NativeWorkerStatus.Conflict)
                        return await AbortReplacementAsync(current, source, index, applied.Code, token).ConfigureAwait(false);
                    return WorkerFailure<NativeLoadedImport>(applied, "native-import-application-requires-readback");
                }
                outcome = await worker.ExecuteAsync(new NativeWorkerRequest(NativeWorkerOperation.ReadImportGroupOutcome,
                    workerIntent.Locations, ImportGroup: new(Approval: approval)), token).ConfigureAwait(false);
            }
            if (outcome is not { Status: NativeWorkerStatus.Success, ImportGroup.Readback: { } native } ||
                native.Key != groupKey || native.Digest != approval.Digest || native.Items.Length != plan.Members.Length || !ValidEffectProofs(native, plan) ||
                !native.Items.Select(item => item.RelativeAudioPath).SequenceEqual(progress.Files.Select(file => file.RelativePath)))
                return WorkerFailure<NativeLoadedImport>(outcome, "native-import-native-result-unverified");
            await files.VerifyReplacedAsync(source, binding, execution.OperationId, token).ConfigureAwait(false);
            ImmutableArray<NativeImportScratch> retiredScratch = [];
            if (plan.Mode == NativeGuidedImportMode.Move)
            {
                if (progress.Phase != NativeImportPhase.Retiring)
                {
                    var retiring = await AdvanceSourceAsync(current, index, progress with { Phase = NativeImportPhase.Retiring }, token)
                        .ConfigureAwait(false);
                    if (retiring is not Outcome<NativeLoadedImport>.Success { Value: var changed }) return retiring;
                    current = changed;
                }
                retiredScratch = await files.RetireMoveSourcesAsync(source, execution.OperationId, recovering, token).ConfigureAwait(false);
            }
            var disposition = plan.Collision?.Choice == NativeImportCollisionChoice.Replace ? NativeImportDisposition.Replaced :
                plan.Mode == NativeGuidedImportMode.Retag ? NativeImportDisposition.Retagged : NativeImportDisposition.Imported;
            return await CompleteSourceAsync(current, index, new(source.Source, disposition, native.Album, [.. native.Items], progress.Files), token,
                [.. native.Effects], retiredScratch)
                .ConfigureAwait(false);
        }
        catch (Exception error) when (IsFileError(error))
        {
            log.LogWarning(error, "Could not apply or verify native import source {SourceId}.", source.Source.Id);
            var diagnostic = error is NativeImportFileException failure ? failure.Code : "native-import-file-effect-unavailable";
            if (plan.Collision?.Choice == NativeImportCollisionChoice.Replace && progress.Phase == NativeImportPhase.Publishing)
                return await AbortReplacementAsync(current, source, index, diagnostic, token).ConfigureAwait(false);
            return progress.Phase == NativeImportPhase.Preparing
                ? await CompleteSourceAsync(current, index, new(source.Source, NativeImportDisposition.Failed, null, [], [], diagnostic), token)
                    .ConfigureAwait(false)
                : new Outcome<NativeLoadedImport>.DependencyFailure(diagnostic, true);
        }
    }

    private async Task<Outcome<NativeLoadedImport>> AbortReplacementAsync(NativeLoadedImport current, NativeImportSourceIntent source,
        int index, string? diagnostic, CancellationToken token)
    {
        try
        {
            await files.RestoreReplacementsAsync(source, current.Owner.Binding, current.Payload.Execution!.OperationId, token).ConfigureAwait(false);
        }
        catch (Exception error) when (IsFileError(error))
        {
            log.LogWarning(error, "The protected original for {SourceId} still requires review.", source.Source.Id);
            return new Outcome<NativeLoadedImport>.DependencyFailure("native-import-replace-restore-pending", true);
        }
        return await CompleteSourceAsync(current, index, new(source.Source, NativeImportDisposition.Failed, null, [], [],
            diagnostic ?? "native-import-replace-target-changed"), token).ConfigureAwait(false);
    }

    private Task<Outcome<NativeLoadedImport>> CompleteSourceAsync(NativeLoadedImport current, int index,
        NativeImportSourceResult result, CancellationToken token, ImmutableArray<NativeCatalogEffectProof>? effects = null,
        ImmutableArray<NativeImportScratch> retiredScratch = default)
    {
        var source = current.Payload.Execution!.Sources[index];
        var scratch = retiredScratch.IsDefaultOrEmpty ? source.Scratch :
            (source.Scratch is { IsDefault: false } kept ? kept.AddRange(retiredScratch) : retiredScratch);
        return AdvanceSourceAsync(current, index, source with { Phase = NativeImportPhase.Completed, Result = result, Effects = effects ?? [], Scratch = scratch }, token);
    }

    private Task<Outcome<NativeLoadedImport>> AdvanceSourceAsync(NativeLoadedImport current, int index,
        NativeImportExecutionSource stage, CancellationToken token)
    {
        var execution = current.Payload.Execution!;
        return SaveStateAsync(current, execution with { Sources = execution.Sources.SetItem(index, stage) }, null, token);
    }

    private async Task<Outcome<NativeLoadedImport>> SaveStateAsync(NativeLoadedImport current, NativeImportExecution execution,
        NativeImportReceipt? receipt, CancellationToken token)
    {
        var payload = current.Payload with { Execution = execution, Receipt = receipt };
        var entry = ImportEntry(current.Owner, current.Entry.Key, payload, receipt is null ? NativeManagementReviewState.Applying :
            NativeManagementReviewState.Completed, current.Entry.Revision, execution.OperationId, current.Entry.BatchId);
        if (current.Entry.State == NativeManagementReviewState.Draft)
        {
            var fence = await CurrentFenceAsync(current, token).ConfigureAwait(false);
            if (fence is not Outcome<NativeManagementReviewEntry?>.Success { Value: { } pointer })
                return Failure<NativeManagementReviewEntry?, NativeLoadedImport>(fence);
            var admission = await store.SavePairAsync(pointer, pointer.Revision, entry, entry.Revision, token).ConfigureAwait(false);
            return admission is Outcome<(NativeManagementReviewEntry First, NativeManagementReviewEntry Second)>.Success { Value: var admitted }
                ? Success(new NativeLoadedImport(current.Owner, admitted.Second, payload)) :
                Failure<(NativeManagementReviewEntry First, NativeManagementReviewEntry Second), NativeLoadedImport>(admission);
        }
        Outcome<NativeManagementReviewEntry> persisted;
        if (receipt is null)
            persisted = await store.SaveAsync(entry, current.Entry.Revision, token).ConfigureAwait(false);
        else if (TryCollectPublishedEffects(payload, execution, out var effects))
            persisted = await store.CompleteAsync(entry, current.Entry.Revision, effects, token).ConfigureAwait(false);
        else
            return new Outcome<NativeLoadedImport>.DependencyFailure("native-import-media-result-unverified", true);
        return persisted is Outcome<NativeManagementReviewEntry>.Success { Value: var saved }
            ? Success(new NativeLoadedImport(current.Owner, saved, payload)) :
            Failure<NativeManagementReviewEntry, NativeLoadedImport>(persisted);
    }

    private static NativeImportReceipt? Replay(NativeStoredImport payload, NativeImportApproval approval, Guid operation) =>
        payload.Receipt is { } result && result.Approval == approval && result.OperationId == operation ? result :
            payload.History.FirstOrDefault(prior => prior.Approval == approval && prior.OperationId == operation);

    private static bool TryApproved(NativeLoadedImport current, NativeImportApproval approval, out NativeApprovedImportIntent intent)
    {
        intent = new(current.Payload.Owner, approval, [.. current.Payload.Active.Select(source => source.Intent)], Producer(current.Payload.Input));
        return current.Payload.Review.Approval == approval && current.Payload.Active.All(source => source.Ready) && ValidDigest(intent);
    }

    private static bool ValidDigest(NativeApprovedImportIntent intent) => intent.Approval.IntentSha256 == ApprovalDigest(new(
        intent.Owner, intent.Approval.ReviewId, intent.Approval.ExpectedRevision, intent.Approval.ApprovalId, intent.Sources, intent.Producer));

    private static bool ValidEffectProofs(NativeImportGroupReadback readback, NativeImportGroupPlan plan)
    {
        var effects = readback.Effects;
        var index = 0;
        if (effects is null || effects.Length != plan.Members.Length + (plan.Album is null ? 0 : 1))
            return false;
        if (plan.Album is not null)
        {
            var albumStable = NativeGroupEffectIdentity.ImportedAlbum(readback.Key.LibraryId, readback.Key.OriginInstanceId,
                readback.Key.OperationId, readback.Key.SourceId);
            if (readback.Album is not { } album || !MatchesEffect(effects[index++], readback.Key, albumStable, album))
                return false;
        }
        else if (readback.Album is not null)
            return false;
        for (var member = 0; member < plan.Members.Length; member++)
        {
            var expected = plan.Members[member];
            if (!MatchesEffect(effects[index++], readback.Key, expected.StableTrackId ?? expected.MemberId, readback.Items[member]))
                return false;
        }
        return true;
    }

    private static bool MatchesEffect(NativeCatalogEffectProof proof, NativeImportOperationKey group, Guid stable,
        NativeEntityRecord actual)
    {
        var intent = proof.Approval.Intent;
        var owner = intent.Key;
        var verification = proof.Readback;
        return owner.LibraryId == group.LibraryId && owner.AgreementId == (group.AgreementId ?? group.LibraryId) &&
            owner.OriginInstanceId == group.OriginInstanceId && intent.LocalCatalogId == group.LocalCatalogId &&
            intent.StableEntityId == stable && intent.TargetKind == actual.Kind &&
            owner.OperationId == NativeGroupEffectIdentity.Operation(group.OperationId, actual.Kind, stable) &&
            verification.OwningOperation == owner && !verification.WasRemoved && actual.NativeKey == verification.NativeKey &&
            verification.Record is { } row && row.NativeKey == actual.NativeKey && row.IdentityDigest == actual.IdentityDigest &&
            row.AlbumNativeKey == actual.AlbumNativeKey && row.RelativeAudioPath == actual.RelativeAudioPath &&
            verification.OwningApprovalDigest == proof.Approval.ApprovedIntentDigest &&
            NativeApprovalDigest.Compute(intent) == proof.Approval.ApprovedIntentDigest;
    }

    private static bool ProducerFactsMatch(NativeApprovedImportIntent intent, ImmutableArray<MediaPublishedFile> published) =>
        intent.Sources.All(source => source.Members.Length == 1 && source.Decision.Mode != NativeGuidedImportMode.Move) &&
        published.Select(file => (file.Path, file.Sha256)).SequenceEqual(intent.Sources.Select(source => (source.OwnerPath, source.Members[0].MediaSha256)));

    private static bool IsFileError(Exception error) => error is IOException or UnauthorizedAccessException or InvalidDataException;
}

internal enum NativeImportPhase { Preparing, Publishing, ApplyingNative, Retiring, Completed }
internal sealed record NativeImportExecutionSource(Guid SourceId, NativeImportPhase Phase,
    ImmutableArray<NativeImportPublishedFile> Files, NativeImportSourceResult? Result, ImmutableArray<NativeCatalogEffectProof> Effects,
    ImmutableArray<NativeImportScratch>? Scratch = null);
internal sealed record NativeImportExecution(Guid OperationId, ImmutableArray<NativeImportExecutionSource> Sources);
