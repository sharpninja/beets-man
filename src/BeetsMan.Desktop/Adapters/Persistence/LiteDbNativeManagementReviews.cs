using System.Globalization;
using System.Collections.Immutable;
using System.Security.Cryptography;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.NativeManagement;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;
using ManagementReviewPair = (BeetsMan.Desktop.Application.NativeManagement.NativeManagementReviewEntry First,
    BeetsMan.Desktop.Application.NativeManagement.NativeManagementReviewEntry Second);

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Stores private native workflows with the existing desktop batch transaction lane.</summary>
/// <remarks>2026-12-13: TR-NATIVELIBRARY-ARCH-001#ac-contract and FR-LIBRARY-002#ac-batch-local bind admission and review state without duplicating native catalog records.</remarks>
public sealed partial class LiteDbDesktopPlaylistStore : INativeManagementReviewStore
{
    private const string NativeManagementReviews = "native_management_reviews";
    private const int NativeManagementReviewVersion = 1;

    /// <inheritdoc />
    Task<Outcome<NativeManagementReviewEntry?>> INativeManagementReviewStore.ReadAsync(NativeManagementReviewKey key,
        CancellationToken token) => OnLaneAsync<NativeManagementReviewEntry?>(() => ValidReviewKey(key)
            ? new Outcome<NativeManagementReviewEntry?>.Success(FindManagementReview(key))
            : new Outcome<NativeManagementReviewEntry?>.Invalid([new("native-management-review-key-invalid")]), token);

    /// <inheritdoc />
    Task<Outcome<NativeManagementReviewEntry>> INativeManagementReviewStore.SaveAsync(NativeManagementReviewEntry entry,
        long expectedRevision, CancellationToken token) =>
        OnLaneAsync(() => Transact(() => entry.State == NativeManagementReviewState.Completed
            ? InvalidManagementCompletion("native-management-completion-transaction-required")
            : SaveManagementReview(entry, expectedRevision), token), token);

    /// <inheritdoc />
    Task<Outcome<(NativeManagementReviewEntry First, NativeManagementReviewEntry Second)>> INativeManagementReviewStore.SavePairAsync(
        NativeManagementReviewEntry first, long expectedFirstRevision, NativeManagementReviewEntry second, long expectedSecondRevision,
        CancellationToken token) => OnLaneAsync(() => Transact<ManagementReviewPair>(() =>
        {
            if (!SameManagementReviewOwner(first, second) || first.Key == second.Key ||
                first.State == NativeManagementReviewState.Completed || second.State == NativeManagementReviewState.Completed)
                return new Outcome<ManagementReviewPair>.Invalid([new("native-management-review-pair-invalid")]);
            var before = SaveManagementReview(first, expectedFirstRevision);
            if (before is not Outcome<NativeManagementReviewEntry>.Success { Value: var savedFirst })
                return DirectCatalogFailure<NativeManagementReviewEntry, ManagementReviewPair>(before);
            var after = SaveManagementReview(second, expectedSecondRevision);
            return after is Outcome<NativeManagementReviewEntry>.Success { Value: var savedSecond }
                ? new Outcome<ManagementReviewPair>.Success((savedFirst, savedSecond))
                : DirectCatalogFailure<NativeManagementReviewEntry, ManagementReviewPair>(after);
        }, token), token);

    /// <inheritdoc />
    Task<Outcome<LibraryBatchStageReceipt>> INativeManagementReviewStore.StageAsync(NativeManagementReviewEntry entry,
        long expectedRevision, Func<ILibraryBatchRepository, Outcome<LibraryBatchStageReceipt>> stage, CancellationToken token,
        NativeManagementReviewFence? fence) =>
        OnLaneAsync(() => Transact(() =>
        {
            if (entry.OperationId is null || entry.State != NativeManagementReviewState.Staged)
                return new Outcome<LibraryBatchStageReceipt>.Invalid([new("native-management-stage-invalid")]);
            if (fence is not null && (!ValidReviewKey(fence.Key) || fence.Revision <= 0 || fence.Key == entry.Key ||
                FindManagementReview(fence.Key) is not { } pointer || !SameManagementReviewOwner(entry, pointer) ||
                pointer.State != NativeManagementReviewState.Draft || pointer.Revision != fence.Revision))
                return new Outcome<LibraryBatchStageReceipt>.Conflict("native-management-review-stale", null);
            var staged = WithBatchRepository(stage);
            if (staged is not Outcome<LibraryBatchStageReceipt>.Success { Value: var receipt })
                return staged;
            if (receipt.OperationId != entry.OperationId || receipt.Version.BatchId == Guid.Empty ||
                entry.BatchId is { } batch && batch != receipt.Version.BatchId)
                return new Outcome<LibraryBatchStageReceipt>.Conflict("native-management-stage-owner-changed", null);
            var saved = SaveManagementReview(entry with { BatchId = receipt.Version.BatchId }, expectedRevision);
            return saved is Outcome<NativeManagementReviewEntry>.Success
                ? staged
                : DirectCatalogFailure<NativeManagementReviewEntry, LibraryBatchStageReceipt>(saved);
        }, token), token);

    /// <summary>Writes one valid successor while enforcing the stored owner and original operation.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review and ac-organize-remove prevent stale approvals and a second operation from consuming the same review.</remarks>
    private Outcome<NativeManagementReviewEntry> SaveManagementReview(NativeManagementReviewEntry entry, long expectedRevision)
    {
        if (!ValidManagementReview(entry) || expectedRevision < 0 || expectedRevision == long.MaxValue ||
            entry.Revision != expectedRevision)
            return new Outcome<NativeManagementReviewEntry>.Invalid([new("native-management-review-invalid")]);
        var before = FindManagementReview(entry.Key);
        if (expectedRevision != (before?.Revision ?? 0) || before is not null &&
            (!SameManagementReviewOwner(before, entry) || !CanAdvanceManagementReview(before, entry)))
            return new Outcome<NativeManagementReviewEntry>.Conflict("native-management-review-stale", before?.Revision);
        if (before is null && entry.State != NativeManagementReviewState.Draft)
            return new Outcome<NativeManagementReviewEntry>.Invalid([new("native-management-review-draft-required")]);

        var saved = entry with { Revision = expectedRevision + 1, Payload = (byte[])entry.Payload.Clone() };
        database.GetCollection<BsonDocument>(NativeManagementReviews).Upsert(new BsonDocument
        {
            ["_id"] = ManagementReviewId(saved.Key),
            ["LibraryId"] = saved.Key.LibraryId,
            ["LocalCatalogId"] = saved.Key.LocalCatalogId,
            ["OriginInstanceId"] = saved.Key.OriginInstanceId,
            ["AgreementId"] = NullableReviewId(saved.Key.AgreementId),
            ["Workflow"] = (int)saved.Key.Workflow,
            ["ReviewId"] = saved.Key.ReviewId,
            ["Version"] = saved.Version,
            ["SnapshotId"] = NullableReviewId(saved.SnapshotId),
            ["BindingRevision"] = saved.BindingRevision,
            ["Revision"] = saved.Revision,
            ["State"] = (int)saved.State,
            ["OperationId"] = NullableReviewId(saved.OperationId),
            ["BatchId"] = NullableReviewId(saved.BatchId),
            ["Payload"] = saved.Payload,
            ["PayloadSha256"] = saved.PayloadSha256
        });
        return new Outcome<NativeManagementReviewEntry>.Success(saved);
    }

    /// <summary>Reads the exact review and validates its retained hash and key before interpretation.</summary>
    /// <remarks>2026-12-13: TR-NATIVELIBRARY-ARCH-001#ac-contract refuses an invalid or mismatched private workflow record.</remarks>
    private NativeManagementReviewEntry? FindManagementReview(NativeManagementReviewKey key)
    {
        var row = database.GetCollection<BsonDocument>(NativeManagementReviews).FindById(ManagementReviewId(key));
        if (row is null)
            return null;
        var storedKey = new NativeManagementReviewKey(row["LibraryId"].AsGuid, row["LocalCatalogId"].AsGuid,
            row["OriginInstanceId"].AsGuid, ReadNullableReviewId(row["AgreementId"]), (NativeManagementWorkflow)row["Workflow"].AsInt32,
            row["ReviewId"].AsGuid);
        var stored = new NativeManagementReviewEntry(storedKey, row["Version"].AsInt32, ReadNullableReviewId(row["SnapshotId"]),
            row["BindingRevision"].AsInt64, row["Revision"].AsInt64, (NativeManagementReviewState)row["State"].AsInt32,
            ReadNullableReviewId(row["OperationId"]), ReadNullableReviewId(row["BatchId"]), row["Payload"].AsBinary, row["PayloadSha256"].AsString);
        if (storedKey != key || stored.Revision < 1 || !ValidManagementReview(stored))
            throw new InvalidDataException("The native management review has invalid owning evidence.");
        return stored;
    }

    /// <summary>Checks an entry independently of the workflow-specific payload decoder.</summary>
    /// <remarks>2026-12-13: TR-NATIVELIBRARY-ARCH-001#ac-contract verifies durable scope, payload bytes and lifecycle shape.</remarks>
    private static bool ValidManagementReview(NativeManagementReviewEntry entry) => ValidReviewKey(entry.Key) &&
        entry.Version == NativeManagementReviewVersion && entry.BindingRevision > 0 && Enum.IsDefined(entry.State) &&
        entry.SnapshotId != Guid.Empty && entry.SnapshotId.HasValue == entry.Key.AgreementId.HasValue &&
        entry.OperationId != Guid.Empty && entry.BatchId != Guid.Empty && (entry.BatchId is null || entry.OperationId is not null) &&
        (entry.State is not (NativeManagementReviewState.Staged or NativeManagementReviewState.Applying or NativeManagementReviewState.Completed) ||
            entry.OperationId is not null) &&
        (entry.State != NativeManagementReviewState.Staged || entry.BatchId is not null) &&
        entry.Payload is { Length: > 0 } &&
        string.Equals(entry.PayloadSha256, Convert.ToHexString(SHA256.HashData(entry.Payload)), StringComparison.Ordinal);

    /// <summary>Requires exact local identifiers for a private review.</summary>
    private static bool ValidReviewKey(NativeManagementReviewKey key) => key.LibraryId != Guid.Empty &&
        key.LocalCatalogId != Guid.Empty && key.OriginInstanceId != Guid.Empty && key.ReviewId != Guid.Empty &&
        key.AgreementId != Guid.Empty && Enum.IsDefined(key.Workflow);

    /// <summary>Compares the whole immutable owner of two review records.</summary>
    private static bool SameManagementReviewOwner(NativeManagementReviewEntry first, NativeManagementReviewEntry second) =>
        first.Key.LibraryId == second.Key.LibraryId && first.Key.LocalCatalogId == second.Key.LocalCatalogId &&
        first.Key.OriginInstanceId == second.Key.OriginInstanceId && first.Key.AgreementId == second.Key.AgreementId &&
        first.SnapshotId == second.SnapshotId && first.BindingRevision == second.BindingRevision;

    /// <summary>Admits only forward lifecycle changes under the original approval and batch.</summary>
    private static bool CanAdvanceManagementReview(NativeManagementReviewEntry before, NativeManagementReviewEntry next) =>
        (before.OperationId is null || before.OperationId == next.OperationId) &&
        (before.BatchId is null || before.BatchId == next.BatchId) &&
        (before.State, next.State) is
            (NativeManagementReviewState.Draft, NativeManagementReviewState.Draft or NativeManagementReviewState.Staged or
                NativeManagementReviewState.Applying or NativeManagementReviewState.Cancelled or NativeManagementReviewState.Superseded) or
            (NativeManagementReviewState.Staged, NativeManagementReviewState.Applying or NativeManagementReviewState.Cancelled) or
            (NativeManagementReviewState.Applying, NativeManagementReviewState.Applying or NativeManagementReviewState.Completed);

    /// <summary>Formats a collision-free document key for the fixed local scope and workflow.</summary>
    private static string ManagementReviewId(NativeManagementReviewKey key) =>
        string.Create(CultureInfo.InvariantCulture,
            $"{key.LibraryId:N}/{key.LocalCatalogId:N}/{key.OriginInstanceId:N}/{key.AgreementId.GetValueOrDefault():N}/{(int)key.Workflow}/{key.ReviewId:N}");

    /// <summary>Encodes absent owner and operation values as explicit BSON nulls.</summary>
    private static BsonValue NullableReviewId(Guid? id) => id is { } value ? new BsonValue(value) : BsonValue.Null;

    /// <summary>Reads an optional retained Guid.</summary>
    private static Guid? ReadNullableReviewId(BsonValue value) => value.IsNull ? null : value.AsGuid;

    /// <summary>Verifies completed groups or withdraws still-private reviews in the existing batch transaction.</summary>
    /// <remarks>2026-12-13: FR-LIBRARY-002#ac-batch-commit and ac-batch-revert bind the exact child operations to finalization or withdrawal.</remarks>
    private Outcome<bool> SettleManagementBatch(LibraryBatchScope scope, Guid batchId, ImmutableArray<LibraryBatchEntry> entries, bool withdraw)
    {
        foreach (var entry in entries.Where(entry => entry.Change.IsNativeManagement))
        {
            var key = ManagementStageKey(entry.Change);
            if (key.LibraryId != scope.LibraryId || key.OriginInstanceId != scope.OriginInstanceId ||
                scope.NativeDirectCatalog is { } direct &&
                (key.AgreementId != direct.AgreementId || key.LocalCatalogId != direct.LocalCatalogId) ||
                FindManagementReview(key) is not { } retained || retained.BatchId != batchId || retained.OperationId != entry.OperationId)
                return new Outcome<bool>.Conflict("native-management-batch-owner-changed", null);
            if (withdraw)
            {
                var cancelled = SaveManagementReview(retained with { State = NativeManagementReviewState.Cancelled }, retained.Revision);
                if (cancelled is not Outcome<NativeManagementReviewEntry>.Success)
                    return DirectCatalogFailure<NativeManagementReviewEntry, bool>(cancelled);
            }
            else if (retained.State != NativeManagementReviewState.Completed)
                return new Outcome<bool>.DependencyFailure("native-management-batch-effect-unverified", true);
        }
        return new Outcome<bool>.Success(true);
    }

    /// <summary>Gets the originating key retained by one approved staged payload.</summary>
    /// <remarks>2026-12-13: TR-NATIVELIBRARY-ARCH-001#ac-contract keeps batch receipts joined to the exact private native workflow.</remarks>
    private static NativeManagementReviewKey ManagementStageKey(LibraryBatchChange change) => change switch
    {
        LibraryBatchChange.NativeImport { Approved: var entry } => new(entry.Owner.Binding.LibraryId, entry.Owner.Binding.LocalCatalogId,
            entry.Owner.OriginInstanceId, entry.Owner.AgreementId, NativeManagementWorkflow.Import, entry.Approval.ReviewId),
        LibraryBatchChange.NativeMaintenance { Review: var entry } => new(entry.Scope.LibraryId, entry.Scope.LocalCatalogId,
            entry.Scope.OriginInstanceId, entry.Scope.AgreementId, NativeManagementWorkflow.Maintenance, entry.Version.ReviewId),
        LibraryBatchChange.NativeTagEffect { Review: var entry } => new(entry.Scope.LibraryId, entry.Scope.LocalCatalogId,
            entry.Scope.OriginInstanceId, entry.Scope.AgreementId, NativeManagementWorkflow.TagEffect, entry.ReviewId),
        _ => throw new InvalidDataException("The batch does not contain a supported native management approval.")
    };

    /// <summary>Compares the complete immutable batch entry for an independently serialized reviewed management group.</summary>
    /// <remarks>2026-12-13: FR-LIBRARY-002#ac-batch-review requires the exact original payload across prepare and publish.</remarks>
    private static bool ExactNativeManagementStage(LibraryBatchEntry original, LibraryBatchEntry proposed) =>
        proposed.Change.IsNativeManagement && original.OperationId == proposed.OperationId && original.Position == proposed.Position &&
        JsonSerializer.SerializeToUtf8Bytes(original.Change).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(proposed.Change));
}
