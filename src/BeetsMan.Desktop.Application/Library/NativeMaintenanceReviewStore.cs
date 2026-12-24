using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.NativeManagement;
using BeetsMan.Host.Contracts.V1;
using static BeetsMan.Desktop.Application.Library.LibraryBatchHandlers;

namespace BeetsMan.Desktop.Application.Library;

/// <summary>Stores exact maintenance approval state in the shared private native-management transaction boundary.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-organize-remove, FR-LIBRARY-002#ac-batch-local and TR-RECORDS-ARCH-001#ac-litedb-repositories.</remarks>
public sealed class NativeMaintenanceReviewStore(INativeManagementReviewStore store) : INativeMaintenanceReviewStore
{
    /// <inheritdoc />
    public async Task<Outcome<NativeMaintenanceReviewState?>> ReadAsync(NativeMaintenanceScope scope, Guid reviewId, CancellationToken token)
    {
        var read = await ReadEntryAsync(scope, reviewId, token).ConfigureAwait(false);
        return read is Outcome<StoredReview?>.Success { Value: var stored }
            ? new Outcome<NativeMaintenanceReviewState?>.Success(stored?.Review)
            : CopyFailure<StoredReview?, NativeMaintenanceReviewState?>(read);
    }

    /// <inheritdoc />
    public async Task<Outcome<NativeMaintenanceReview>> OpenAsync(NativeMaintenanceReviewState state, CancellationToken token)
    {
        var review = state.Review;
        var read = await ReadEntryAsync(review.Scope, review.Version.ReviewId, token).ConfigureAwait(false);
        if (read is not Outcome<StoredReview?>.Success { Value: var existing })
            return CopyFailure<StoredReview?, NativeMaintenanceReview>(read);
        if (existing is not null)
            return existing.Review.OpenOperationId == state.OpenOperationId && existing.Review.OpenRequestDigest == state.OpenRequestDigest
                ? new Outcome<NativeMaintenanceReview>.Success(existing.Review.Review)
                : new Outcome<NativeMaintenanceReview>.Conflict("native-maintenance-open-operation-mismatch", existing.Entry.Revision);
        var saved = await store.SaveAsync(Encode(state), expectedRevision: 0, token).ConfigureAwait(false);
        return saved is Outcome<NativeManagementReviewEntry>.Success
            ? new Outcome<NativeMaintenanceReview>.Success(review)
            : CopyFailure<NativeManagementReviewEntry, NativeMaintenanceReview>(saved);
    }

    /// <inheritdoc />
    public async Task<Outcome<TResult>> UpdateAsync<TResult>(NativeMaintenanceScope scope, Guid reviewId,
        Func<NativeMaintenanceReviewState?, NativeMaintenanceReviewUpdate<TResult>> change, CancellationToken token)
    {
        var read = await ReadEntryAsync(scope, reviewId, token).ConfigureAwait(false);
        if (read is not Outcome<StoredReview?>.Success { Value: var stored })
            return CopyFailure<StoredReview?, TResult>(read);
        var result = change(stored?.Review);
        if (result.Result is not Outcome<TResult>.Success || result.State is null || stored is null)
            return result.Result;

        var entry = Encode(result.State, stored.Entry.BatchId, stored.Entry.Revision);
        if (result.Successor is { } successor)
        {
            var saved = await store.SavePairAsync(entry, stored.Entry.Revision, Encode(successor), 0, token).ConfigureAwait(false);
            return saved is Outcome<(NativeManagementReviewEntry First, NativeManagementReviewEntry Second)>.Success
                ? result.Result : CopyFailure<(NativeManagementReviewEntry First, NativeManagementReviewEntry Second), TResult>(saved);
        }

        var effects = CompletionEffects(result.State);
        if (effects.IsDefault)
            return new Outcome<TResult>.Invalid([new("native-maintenance-effect-proof-required")]);
        var single = result.State.Completed is not null
            ? await store.CompleteAsync(entry, stored.Entry.Revision, effects, token).ConfigureAwait(false)
            : await store.SaveAsync(entry, stored.Entry.Revision, token).ConfigureAwait(false);
        return single is Outcome<NativeManagementReviewEntry>.Success
            ? result.Result : CopyFailure<NativeManagementReviewEntry, TResult>(single);
    }

    /// <inheritdoc />
    public async Task<Outcome<LibraryBatchStageReceipt>> StageAsync(NativeMaintenanceScope scope, Guid reviewId,
        Func<NativeMaintenanceReviewState?, NativeMaintenanceReviewUpdate<bool>> admit,
        Func<ILibraryBatchRepository, Outcome<LibraryBatchStageReceipt>> stage, CancellationToken token)
    {
        var read = await ReadEntryAsync(scope, reviewId, token).ConfigureAwait(false);
        if (read is not Outcome<StoredReview?>.Success { Value: var stored })
            return CopyFailure<StoredReview?, LibraryBatchStageReceipt>(read);
        var authorized = admit(stored?.Review);
        if (authorized.Result is not Outcome<bool>.Success)
            return CopyFailure<bool, LibraryBatchStageReceipt>(authorized.Result);
        if (stored is null || authorized.State is null)
            return new Outcome<LibraryBatchStageReceipt>.Conflict("native-maintenance-stage-approval-missing", null);

        return await store.StageAsync(Encode(authorized.State, revision: stored.Entry.Revision), stored.Entry.Revision, stage, token).ConfigureAwait(false);
    }

    private async Task<Outcome<StoredReview?>> ReadEntryAsync(NativeMaintenanceScope scope, Guid reviewId, CancellationToken token)
    {
        var read = await store.ReadAsync(Key(scope, reviewId), token).ConfigureAwait(false);
        if (read is not Outcome<NativeManagementReviewEntry?>.Success { Value: var entry })
            return CopyFailure<NativeManagementReviewEntry?, StoredReview?>(read);
        if (entry is null || entry.BindingRevision != scope.BindingRevision || entry.SnapshotId != scope.SnapshotId)
            return new Outcome<StoredReview?>.Success(null);

        try
        {
            var state = JsonSerializer.Deserialize(entry.Payload, NativeMaintenancePrivateJson.Default.NativeMaintenanceReviewState);
            if (entry.State == NativeManagementReviewState.Cancelled && entry.BatchId is not null &&
                state is { Staged: true, Progress: null, Completed: null })
                state = state with { Cancelled = true };
            if (state is null || state.Review.Scope != scope || state.Review.Version.ReviewId != reviewId ||
                state.Review.Version.ReviewDigest != state.Review.ComputeDigest() || state.AdmittedOperationId != entry.OperationId ||
                StateOf(state) != entry.State)
                return new Outcome<StoredReview?>.DependencyFailure("native-maintenance-review-owner-mismatch", false);
            return new Outcome<StoredReview?>.Success(new(entry, state));
        }
        catch (JsonException)
        {
            return new Outcome<StoredReview?>.DependencyFailure("native-maintenance-review-data-invalid", false);
        }
    }

    private static NativeManagementReviewEntry Encode(NativeMaintenanceReviewState state, Guid? batchId = null, long revision = 0)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(state, NativeMaintenancePrivateJson.Default.NativeMaintenanceReviewState);
        var scope = state.Review.Scope;
        return new(Key(scope, state.Review.Version.ReviewId), 1, scope.SnapshotId, scope.BindingRevision, revision,
            StateOf(state), state.AdmittedOperationId, batchId, payload, Convert.ToHexString(SHA256.HashData(payload)));
    }

    private static ImmutableArray<NativeCatalogEffectProof> CompletionEffects(NativeMaintenanceReviewState state)
    {
        if (state.Completed?.Status != NativeMaintenanceStatus.Applied)
            return [];
        var review = state.Review;
        if (state.Progress is not { } progress || progress.Files.Length != review.Items.Length ||
            !progress.Files.Select(file => file.ItemId).SequenceEqual(review.Items.Select(item => item.Entity.StableId)) ||
            !progress.Files.All(file => FileProofIsValid(review.Action, file)))
            return default;

        if (review.Action == NativeMaintenanceAction.Copy)
            return progress.NativeResult is null ? [] : default;
        if (progress.NativeResult is not { } native || native.OwningOperationId != state.AdmittedOperationId ||
            native.ReviewDigest != review.Version.ReviewDigest || native.CatalogEffects.IsDefault)
            return default;

        var expected = review.Action == NativeMaintenanceAction.WriteCatalogTags
            ? review.Albums.Concat(review.Items.Select(item => item.Entity)).Where(entity => !entity.Fields.IsEmpty)
            : review.Items.Select(item => item.Entity);
        var observed = native.CatalogEffects.Select(proof => (proof.Approval.Intent.TargetKind, proof.Approval.Intent.StableEntityId));
        return observed.SequenceEqual(expected.Select(entity => (entity.Before.Kind, entity.StableId))) ? native.CatalogEffects : default;
    }

    private static bool FileProofIsValid(NativeMaintenanceAction action, NativeMaintenanceFileProgress file) => action switch
    {
        NativeMaintenanceAction.Move => file is { DestinationVerified: true, Destination: not null, SourceRemoved: true },
        NativeMaintenanceAction.Copy or NativeMaintenanceAction.WriteCatalogTags =>
            file is { DestinationVerified: true, Destination: not null, SourceRemoved: false },
        NativeMaintenanceAction.DeleteAudio => file is { Destination: null, SourceRemoved: true },
        _ => file is { Destination: null, SourceRemoved: false }
    };

    private static NativeManagementReviewKey Key(NativeMaintenanceScope scope, Guid reviewId) =>
        new(scope.LibraryId, scope.LocalCatalogId, scope.OriginInstanceId, scope.AgreementId, NativeManagementWorkflow.Maintenance, reviewId);

    private static NativeManagementReviewState StateOf(NativeMaintenanceReviewState state) => state switch
    {
        { Completed: not null } => NativeManagementReviewState.Completed,
        { Cancelled: true } => NativeManagementReviewState.Cancelled,
        { CollisionSuccessorId: not null } => NativeManagementReviewState.Superseded,
        { Progress: not null } => NativeManagementReviewState.Applying,
        { Staged: true } => NativeManagementReviewState.Staged,
        { AdmittedOperationId: not null } => NativeManagementReviewState.Applying,
        _ => NativeManagementReviewState.Draft
    };

    private sealed record StoredReview(NativeManagementReviewEntry Entry, NativeMaintenanceReviewState Review);
}

/// <summary>Encodes private approval records independently of public review projections.</summary>
/// <remarks>2026-12-13: TR-RECORDS-ARCH-001#ac-litedb-repositories.</remarks>
[JsonSerializable(typeof(NativeMaintenanceReviewState))]
[JsonSerializable(typeof(OpenNativeMaintenanceReview))]
internal sealed partial class NativeMaintenancePrivateJson : JsonSerializerContext;
