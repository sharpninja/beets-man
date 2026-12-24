using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.NativeManagement;

public sealed partial class NativeTagEffectHandlers
{
    /// <summary>Retries admitted tag effects only against their retained approval and resolved native owner.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-update-write and FR-LIBRARYREPLICA-001#ac-durable-reconciliation preserve directional effects across interruption.</remarks>
    private async Task<Outcome<NativeTagEffectReceipt>> RunAsync(LoadedTagEffect initial, CommandContext context,
        bool fromBatch, CancellationToken token)
    {
        if (!active.TryAdd(initial.Entry.Key, 0))
            return Conflict<NativeTagEffectReceipt>("native-tag-effect-operation-running", initial.Payload.Review.Revision);
        try
        {
            var read = await LoadAsync(initial.Entry.Key.ReviewId, context.Request, token).ConfigureAwait(false);
            if (read is not Outcome<LoadedTagEffect>.Success { Value: var current })
                return Forward<LoadedTagEffect, NativeTagEffectReceipt>(read);
            if (!AdmitsOperation(current.Entry, context.OperationId) || !SameReview(current.Payload.Review, initial.Payload.Review) ||
                fromBatch != current.Entry.BatchId.HasValue)
                return Conflict<NativeTagEffectReceipt>("native-tag-effect-approval-stale", initial.Payload.Review.Revision);
            if (current.Entry.State == NativeManagementReviewState.Completed && current.Payload.Receipt is { } previous)
                return Success(previous);

            var review = current.Payload.Review;
            var noChange = !ChangedTargets(review).Any();
            if (current.Entry.State != NativeManagementReviewState.Applying)
            {
                var valid = await ValidateCurrentAsync(current, context.Request, token).ConfigureAwait(false);
                if (valid is not Outcome<bool>.Success)
                    return Forward<bool, NativeTagEffectReceipt>(valid);

                var admitted = await reviews.SaveAsync(current.Entry with
                {
                    OperationId = context.OperationId,
                    State = NativeManagementReviewState.Applying
                }, current.Entry.Revision, token).ConfigureAwait(false);
                if (admitted is not Outcome<NativeManagementReviewEntry>.Success { Value: var saved })
                    return Forward<NativeManagementReviewEntry, NativeTagEffectReceipt>(admitted);
                current = current with { Entry = saved };
            }

            if (noChange)
            {
                var proven = await ValidateCurrentAsync(current, context.Request, token).ConfigureAwait(false);
                if (proven is not Outcome<bool>.Success)
                    return Forward<bool, NativeTagEffectReceipt>(proven);
                var file = review.Direction == NativeTagEffectDirection.CatalogToFile ? review.Targets.Single().ObservedMedia : null;
                return await CompleteAsync(current, new(context.OperationId, review, NativeTagEffectStatus.Applied, null, file), [])
                    .ConfigureAwait(false);
            }

            return current.Payload.Review.Direction == NativeTagEffectDirection.CatalogToFile
                ? await ApplyFileAsync(current, context, token).ConfigureAwait(false)
                : await ApplyCatalogAsync(current, context, token).ConfigureAwait(false);
        }
        finally { active.TryRemove(initial.Entry.Key, out _); }
    }

    private async Task<Outcome<NativeTagEffectReceipt>> ApplyCatalogAsync(LoadedTagEffect current, CommandContext context,
        CancellationToken token)
    {
        var review = current.Payload.Review;
        var request = NativeCatalogRequest(review, context.OperationId);
        var locations = Locations(current.Owner.Binding);
        var known = await worker.ExecuteAsync(new(NativeWorkerOperation.ReadMaintenanceOutcome, locations, Maintenance: request), token)
            .ConfigureAwait(false);
        if (known.Status == NativeWorkerStatus.Pending)
        {
            var valid = await ValidateCurrentAsync(current, context.Request, token).ConfigureAwait(false);
            if (valid is not Outcome<bool>.Success)
                return Forward<bool, NativeTagEffectReceipt>(valid);
            known = await worker.ExecuteAsync(new(NativeWorkerOperation.ApplyMaintenance, locations, Maintenance: request), token)
                .ConfigureAwait(false);
        }
        if (known is not { Status: NativeWorkerStatus.Success, Maintenance: { } after })
            return WorkerFailure<NativeTagEffectReceipt>(known, "native-tag-effect-catalog-apply-unverified");
        if (!OwnsCatalogReadback(after, request))
            return new Outcome<NativeTagEffectReceipt>.DependencyFailure("native-tag-effect-catalog-readback-mismatch", true);

        return await CompleteAsync(current, new(context.OperationId, review, NativeTagEffectStatus.Applied, after, null),
            after.CatalogEffects).ConfigureAwait(false);
    }

    private static NativeMaintenanceWorkerRequest NativeCatalogRequest(NativeTagEffectReview approval, Guid operation)
    {
        var changed = ChangedTargets(approval).ToArray();
        var albums = changed.Where(target => target.Entity.Before.Kind == NativeEntityKind.Album)
            .Select(target => target.Entity).ToImmutableArray();
        var items = changed.Where(target => target.Entity.Before.Kind == NativeEntityKind.Item)
            .Select(target => new NativeMaintenanceItem(target.Entity, null, target.ObservedMedia, null, null)).ToImmutableArray();
        var review = new NativeMaintenanceReview(approval.Scope, new(approval.ReviewId, approval.Revision, approval.Observation, string.Empty),
            NativeMaintenanceAction.WriteCatalogTags, [], albums, items, []);
        return new(approval.Scope, operation, [.. items.Select(item => item.Entity.Before.NativeKey)],
            review with { Version = review.Version with { ReviewDigest = review.ComputeDigest() } },
            AlbumKeys: [.. albums.Select(album => album.Before.NativeKey)]);
    }

    private static IEnumerable<NativeTagEffectTarget> ChangedTargets(NativeTagEffectReview review) =>
        review.Targets.Select(target => target with
        {
            Entity = target.Entity with { Fields = [.. target.Entity.Fields.Where(field => field.Before != field.Proposed)] }
        }).Where(target => !target.Entity.Fields.IsEmpty);

    private static bool OwnsCatalogReadback(NativeMaintenanceWorkerReadback read, NativeMaintenanceWorkerRequest request)
    {
        var approved = request.Review!;
        if (read.OwningOperationId != request.OperationId ||
            !string.Equals(read.ReviewDigest, approved.Version.ReviewDigest, StringComparison.Ordinal) ||
            !MatchesKeys(read, request.ItemKeys, request.AlbumKeys) || read.CatalogEffects.IsDefault)
            return false;
        var changed = approved.Albums.Concat(approved.Items.Select(item => item.Entity))
            .Where(entity => entity.Fields.Any(field => field.Before != field.Proposed)).ToArray();
        return read.CatalogEffects.Length == changed.Length &&
            read.CatalogEffects.Zip(changed).All(pair => pair.First.Approval.Intent.StableEntityId == pair.Second.StableId &&
                pair.First.Approval.Intent.TargetKind == pair.Second.Before.Kind &&
                pair.First.Approval.Intent.Before is { } before && SameRecord(before, pair.Second.Before));
    }

    /// <summary>Checks a staged batch's retained approvals and any durable in-progress effects before further writes.</summary>
    /// <remarks>2026-12-13: FR-LIBRARY-002#ac-batch-commit keeps replay on the original tag operation and readback.</remarks>
    private async Task<Outcome<bool>> ValidateForBatchAsync(LoadedTagEffect current, CommandContext context, CancellationToken token)
    {
        if (current.Entry.State == NativeManagementReviewState.Completed)
            return current.Payload.Receipt is { Status: NativeTagEffectStatus.Applied } receipt && receipt.OperationId == context.OperationId
                ? Success(true) : Conflict<bool>("native-tag-effect-completed-receipt-invalid");

        if (current.Entry.State == NativeManagementReviewState.Applying)
        {
            var review = current.Payload.Review;
            if (review.Direction != NativeTagEffectDirection.CatalogToFile && ChangedTargets(review).Any())
            {
                var request = NativeCatalogRequest(review, context.OperationId);
                var retained = await worker.ExecuteAsync(new(NativeWorkerOperation.ReadMaintenanceOutcome,
                    Locations(current.Owner.Binding), Maintenance: request), token).ConfigureAwait(false);
                if (retained is { Status: NativeWorkerStatus.Success, Maintenance: { } read } && OwnsCatalogReadback(read, request))
                    return Success(true);
                if (retained.Status != NativeWorkerStatus.Pending)
                    return WorkerFailure<bool>(retained, "native-tag-effect-batch-effect-unverified");
            }
            else if (current.Payload.ExpectedReplacement is not null)
            {
                // Publication recovery verifies the operation-owned original quarantine and the exact saved replacement.
                return Success(true);
            }
        }
        return await ValidateCurrentAsync(current, context.Request, token).ConfigureAwait(false);
    }

    private async Task<Outcome<NativeTagEffectReceipt>> ApplyFileAsync(LoadedTagEffect initial, CommandContext context,
        CancellationToken token)
    {
        var review = initial.Payload.Review;
        var target = review.Targets.Single();
        var media = target.ObservedMedia;
        if (media is null)
            return Invalid<NativeTagEffectReceipt>("native-tag-effect-file-observation-required");
        var current = initial;
        if (current.Payload.ExpectedReplacement is null)
        {
            var valid = await ValidateCurrentAsync(current, context.Request, token).ConfigureAwait(false);
            if (valid is not Outcome<bool>.Success)
                return Forward<bool, NativeTagEffectReceipt>(valid);
        }
        var binding = current.Owner.Binding;
        var replacement = await files.ReplaceAsync(binding, context.OperationId, media, current.Payload.ExpectedReplacement,
            [.. target.Entity.Fields.Select(field => field.Proposed)], SavePreparedAsync, token).ConfigureAwait(false);
        if (replacement is not Outcome<NativeMaintenanceMedia>.Success { Value: var published })
            return Forward<NativeMaintenanceMedia, NativeTagEffectReceipt>(replacement);
        if (published != current.Payload.ExpectedReplacement)
            return Conflict<NativeTagEffectReceipt>("native-tag-effect-file-readback-mismatch");

        var completed = await CompleteAsync(current, new(context.OperationId, review, NativeTagEffectStatus.Applied, null, published), [])
            .ConfigureAwait(false);
        if (completed is Outcome<NativeTagEffectReceipt>.Success)
            await files.CleanupAsync(binding, context.OperationId, media, CancellationToken.None).ConfigureAwait(false);
        return completed;

        async Task<Outcome<bool>> SavePreparedAsync(NativeMaintenanceMedia prepared, CancellationToken ct)
        {
            if (current.Payload.ExpectedReplacement is { } earlier)
                return prepared == earlier ? Success(true) : Conflict<bool>("native-tag-effect-file-replacement-changed");
            var payload = current.Payload with { ExpectedReplacement = prepared };
            var saved = await reviews.SaveAsync(Encode(current.Entry, payload), current.Entry.Revision, ct).ConfigureAwait(false);
            if (saved is not Outcome<NativeManagementReviewEntry>.Success { Value: var accepted })
                return Forward<NativeManagementReviewEntry, bool>(saved);
            current = current with { Entry = accepted, Payload = payload };
            return Success(true);
        }
    }

    private async Task<Outcome<NativeTagEffectReceipt>> CompleteAsync(LoadedTagEffect current, NativeTagEffectReceipt receipt,
        ImmutableArray<NativeCatalogEffectProof> effects)
    {
        var entry = Encode(current.Entry with { State = NativeManagementReviewState.Completed }, current.Payload with { Receipt = receipt });
        // Keep the verified owning receipt durable even if the caller is no longer waiting.
        var saved = await reviews.CompleteAsync(entry, current.Entry.Revision, effects, CancellationToken.None).ConfigureAwait(false);
        return saved is Outcome<NativeManagementReviewEntry>.Success
            ? Success(receipt) : Forward<NativeManagementReviewEntry, NativeTagEffectReceipt>(saved);
    }

    private async Task<Outcome<bool>> ValidateCurrentAsync(LoadedTagEffect current, RequestContext context, CancellationToken token)
    {
        var review = current.Payload.Review;
        var scope = NativeCatalogScope.FromBinding(current.Owner.Binding);
        var observed = await ObserveAsync([.. review.Targets.Select(target => new NativeCatalogTagTarget(scope, target.Entity.Before.Kind,
            target.Entity.StableId, target.Entity.Revision))], context, token).ConfigureAwait(false);
        if (observed is not Outcome<TagObservation>.Success { Value: var stock })
            return Forward<TagObservation, bool>(observed);
        if (stock.Scope != review.Scope ||
            !string.Equals(stock.Observation.ConfigurationFingerprint, review.Observation.ConfigurationFingerprint, StringComparison.Ordinal) ||
            !stock.Entities.Select(entity => entity.Before).Zip(review.Targets.Select(target => target.Entity.Before))
                .All(pair => SameRecord(pair.First, pair.Second)))
            return Conflict<bool>("native-tag-effect-catalog-changed");

        if (review.Direction != NativeTagEffectDirection.CatalogOnly)
        {
            var original = review.Targets.Single().ObservedMedia;
            if (original is null || await files.InspectAsync(current.Owner.Binding.MusicRoot,
                original.RelativePath, token).ConfigureAwait(false) != original)
                return Conflict<bool>("native-tag-effect-file-changed");
        }
        return Success(true);
    }

    private static bool SameRecord(NativeEntityRecord current, NativeEntityRecord before) =>
        current with { Fields = before.Fields } == before && current.Fields.SequenceEqual(before.Fields);
}
