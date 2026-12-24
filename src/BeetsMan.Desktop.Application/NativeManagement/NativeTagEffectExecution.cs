using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.NativeManagement;

public sealed partial class NativeTagEffectHandlers
{
    private readonly ConcurrentDictionary<NativeManagementReviewKey, byte> active = new();

    /// <inheritdoc />
    public async Task<Outcome<NativeTagEffectReceipt>> HandleAsync(ApplyNativeTagTransfer command, CommandContext context,
        CancellationToken token)
    {
        if (command.ReviewId == Guid.Empty || command.Revision <= 0 || context.OperationId == Guid.Empty)
            return Invalid<NativeTagEffectReceipt>("native-tag-effect-approval-required");
        var read = await LoadAsync(command.ReviewId, context.Request, token).ConfigureAwait(false);
        if (read is not Outcome<LoadedTagEffect>.Success { Value: var current })
            return Forward<LoadedTagEffect, NativeTagEffectReceipt>(read);
        var review = current.Payload.Review;
        if (review.Revision != command.Revision || !AdmitsOperation(current.Entry, context.OperationId))
            return Conflict<NativeTagEffectReceipt>("native-tag-effect-approval-stale", review.Revision);
        if (current.Entry.State == NativeManagementReviewState.Completed && current.Payload.Receipt is { } receipt)
            return Success(receipt);

        var mode = batches?.Invoke(context.Request);
        if (mode is null)
            return await RunAsync(current, context, fromBatch: false, token).ConfigureAwait(false);
        return await mode.RouteMutationAsync<LibraryBatchChange.NativeTagEffect, NativeTagEffectReceipt>(context,
            ct => RunAsync(current, context, fromBatch: false, ct),
            ct => PrepareStageAsync(current, context.Request, ct),
            entry => SameReview(entry.Review, review),
            (entry, stage) => new(context.OperationId, entry.Review, NativeTagEffectStatus.Staged, null, null, stage.Version.BatchId)
            {
                LocalStage = stage
            },
            token, (stage, stageToken) => reviews.StageAsync(current.Entry with
            {
                State = NativeManagementReviewState.Staged,
                OperationId = context.OperationId
            }, current.Entry.Revision, stage, stageToken)).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<Outcome<bool>> HandleAsync(CancelNativeTagTransfer command, CommandContext context, CancellationToken token)
    {
        var read = await LoadAsync(command.ReviewId, context.Request, token).ConfigureAwait(false);
        if (read is not Outcome<LoadedTagEffect>.Success { Value: var current })
            return Forward<LoadedTagEffect, bool>(read);
        if (current.Entry.State != NativeManagementReviewState.Draft || current.Payload.Review.Revision != command.Revision)
            return Conflict<bool>("native-tag-effect-cancel-stale", current.Payload.Review.Revision);
        var saved = await reviews.SaveAsync(current.Entry with { State = NativeManagementReviewState.Cancelled },
            current.Entry.Revision, token).ConfigureAwait(false);
        return saved is Outcome<NativeManagementReviewEntry>.Success
            ? Success(true) : Forward<NativeManagementReviewEntry, bool>(saved);
    }

    /// <inheritdoc />
    public async Task<Outcome<bool>> ValidateAsync(NativeTagEffectReview review, CommandContext context, CancellationToken token)
    {
        var scoped = await LoadBatchAsync(review, context, token).ConfigureAwait(false);
        if (scoped is not Outcome<LoadedTagEffect>.Success { Value: var current })
            return Forward<LoadedTagEffect, bool>(scoped);
        return await ValidateForBatchAsync(current, context, token).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<Outcome<NativeTagEffectReceipt>> ApplyAsync(NativeTagEffectReview review, CommandContext context, CancellationToken token)
    {
        var scoped = await LoadBatchAsync(review, context, token).ConfigureAwait(false);
        if (scoped is not Outcome<LoadedTagEffect>.Success { Value: var current })
            return Forward<LoadedTagEffect, NativeTagEffectReceipt>(scoped);
        return await RunAsync(current, context, fromBatch: true, token).ConfigureAwait(false);
    }

    private async Task<Outcome<LibraryBatchChange.NativeTagEffect>> PrepareStageAsync(LoadedTagEffect current, RequestContext context,
        CancellationToken token)
    {
        if (current.Entry.State != NativeManagementReviewState.Draft)
            return Conflict<LibraryBatchChange.NativeTagEffect>("native-tag-effect-staged-approval-changed", current.Payload.Review.Revision);
        var valid = await ValidateCurrentAsync(current, context, token).ConfigureAwait(false);
        return valid is Outcome<bool>.Success
            ? Success(new LibraryBatchChange.NativeTagEffect(current.Payload.Review))
            : Forward<bool, LibraryBatchChange.NativeTagEffect>(valid);
    }

    private async Task<Outcome<LoadedTagEffect>> LoadBatchAsync(NativeTagEffectReview requested, CommandContext context, CancellationToken token)
    {
        var loaded = await LoadAsync(requested.ReviewId, context.Request, token).ConfigureAwait(false);
        if (loaded is not Outcome<LoadedTagEffect>.Success { Value: var current })
            return loaded;
        return current.Entry.OperationId == context.OperationId && current.Entry.BatchId is not null &&
            AdmitsOperation(current.Entry, context.OperationId) && SameReview(current.Payload.Review, requested)
            ? loaded : Conflict<LoadedTagEffect>("native-tag-effect-batch-approval-stale", current.Payload.Review.Revision);
    }

    private async Task<Outcome<LoadedTagEffect>> LoadAsync(Guid reviewId, RequestContext context, CancellationToken token)
    {
        if (reviewId == Guid.Empty)
            return Invalid<LoadedTagEffect>("native-tag-effect-approval-required");
        var resolved = await owners.ResolveAsync(context, writable: true, token).ConfigureAwait(false);
        if (resolved is not Outcome<NativeManagementCatalogOwner>.Success { Value: var owner })
            return Forward<NativeManagementCatalogOwner, LoadedTagEffect>(resolved);
        var scope = Scope(owner);
        var key = ReviewKey(scope, reviewId);
        var stored = await reviews.ReadAsync(key, token).ConfigureAwait(false);
        if (stored is not Outcome<NativeManagementReviewEntry?>.Success { Value: var entry })
            return Forward<NativeManagementReviewEntry?, LoadedTagEffect>(stored);
        if (entry is null || entry.Key != key || entry.BindingRevision != scope.BindingRevision || entry.SnapshotId != scope.SnapshotId)
            return Conflict<LoadedTagEffect>("native-tag-effect-approval-stale");
        try
        {
            var payload = JsonSerializer.Deserialize(entry.Payload, NativeTagEffectJson.Default.NativeTagEffectPayload);
            if (payload is { Review: { } review } && review.Scope == scope && review.ReviewId == reviewId &&
                string.Equals(entry.PayloadSha256, Convert.ToHexString(SHA256.HashData(entry.Payload)), StringComparison.Ordinal) &&
                !review.Targets.IsDefaultOrEmpty)
                return Success(new LoadedTagEffect(owner, entry, payload));
        }
        catch (JsonException)
        {
            return Invalid<LoadedTagEffect>("native-tag-effect-review-invalid");
        }
        return Invalid<LoadedTagEffect>("native-tag-effect-review-invalid");
    }

    private static bool AdmitsOperation(NativeManagementReviewEntry entry, Guid operation) => entry.State switch
    {
        NativeManagementReviewState.Draft => entry.OperationId is null,
        NativeManagementReviewState.Staged or NativeManagementReviewState.Applying or NativeManagementReviewState.Completed =>
            entry.OperationId == operation,
        _ => false
    };

    private static bool SameReview(NativeTagEffectReview first, NativeTagEffectReview second) =>
        JsonSerializer.SerializeToUtf8Bytes(first, NativeTagEffectJson.Default.NativeTagEffectReview).AsSpan().SequenceEqual(
            JsonSerializer.SerializeToUtf8Bytes(second, NativeTagEffectJson.Default.NativeTagEffectReview));

    private sealed record LoadedTagEffect(NativeManagementCatalogOwner Owner, NativeManagementReviewEntry Entry, NativeTagEffectPayload Payload);
}
