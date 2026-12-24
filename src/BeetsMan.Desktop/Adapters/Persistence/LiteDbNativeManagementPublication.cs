using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.NativeManagement;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Native.Persistence;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Finalizes independently verified stock group effects through the existing native mapping and outbox.</summary>
/// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-durable-reconciliation and FR-LIBRARY-002#ac-batch-commit keep private and committed group effects separate.</remarks>
public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string NativeManagementChildren = "CatalogOperationIds";
    private const string NativeManagementParent = "NativeManagementParentOperationId";
    private const string NativeManagementParentReview = "NativeManagementReviewId";

    /// <inheritdoc />
    Task<Outcome<NativeManagementReviewEntry>> INativeManagementReviewStore.CompleteAsync(NativeManagementReviewEntry entry,
        long expectedRevision, ImmutableArray<NativeCatalogEffectProof> effects, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<NativeManagementReviewEntry>(repository =>
        {
            if (entry.State != NativeManagementReviewState.Completed || entry.OperationId is not { } operation || effects.IsDefault)
                return InvalidManagementCompletion("native-management-completion-invalid");
            var bound = database.GetCollection<BsonDocument>(NativeLibraryBindings).FindOne(Query.EQ("LocalCatalogId", entry.Key.LocalCatalogId));
            if (bound is null || ReadNativeBinding(bound) is not { } binding ||
                binding.LibraryId != entry.Key.LibraryId || binding.Revision != entry.BindingRevision)
                return ManagementCompletionConflict("native-management-binding-changed", bindingRevision: null);

            var scope = new LibraryBatchScope(binding.LibraryId, entry.Key.OriginInstanceId);
            if (entry.Key.AgreementId is { } agreement)
            {
                var selected = database.GetCollection<BsonDocument>(NativeReplicaBindings)
                    .FindById(NativeReplicaEnrollmentId(binding.LibraryId, agreement));
                if (selected is not null && string.Equals(selected["Transport"].AsString, "Direct", StringComparison.Ordinal))
                    scope = scope with { IsDirectPeer = true, NativeDirectCatalog = new(agreement, binding.LocalCatalogId) };
                var authorized = AuthorizeNativeReplicaTagEdit(repository, scope, agreement, binding.LocalCatalogId, true, token);
                if (authorized is not Outcome<bool>.Success { Value: true })
                    return authorized is Outcome<bool>.Success ? InvalidManagementCompletion("native-management-write-unavailable")
                        : DirectCatalogFailure<bool, NativeManagementReviewEntry>(authorized);
            }

            LibraryBatchSeal? seal = null;
            if (entry.BatchId is { } batch)
            {
                seal = WithBatchRepository(repo => ManagementBatchSeal(repo, scope, batch, entry.Key, operation));
                if (seal is null)
                    return ManagementCompletionConflict("native-management-batch-approval-changed", null);
            }
            var saved = SaveManagementReview(entry, expectedRevision);
            if (saved is not Outcome<NativeManagementReviewEntry>.Success)
                return saved;
            var published = RecordManagementEffects(entry, binding, scope, operation, seal, effects, token);
            return published is Outcome<bool>.Success ? saved : DirectCatalogFailure<bool, NativeManagementReviewEntry>(published);
        }, token), token);

    /// <summary>Finds the admitted child in the exact current entered batch.</summary>
    /// <remarks>2026-12-13: FR-LIBRARY-002#ac-batch-commit rejects an independently presented child outside its sealed review.</remarks>
    private static LibraryBatchSeal? ManagementBatchSeal(ILibraryBatchRepository repository, LibraryBatchScope scope, Guid batch,
        NativeManagementReviewKey key, Guid operation)
    {
        var mode = repository.Read(scope);
        if (!mode.NativeManagementStarted || mode.BatchId != batch || mode.Seal is not { } seal ||
            seal.Command.Approval.Version.BatchId != batch || seal.Command.Approval.Version.Revision != mode.Revision ||
            !repository.ReadEntries(scope, batch).Any(item => item.OperationId == operation && item.Change.IsNativeManagement &&
                ManagementStageKey(item.Change) == key))
            return null;
        return seal;
    }

    /// <summary>Commits exact member revisions and either releases them or retains their order for batch finalization.</summary>
    /// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-durable-reconciliation verifies real child markers and reuses the existing delivery-position owner.</remarks>
    private Outcome<bool> RecordManagementEffects(NativeManagementReviewEntry review, NativeLibraryBinding binding, LibraryBatchScope scope,
        Guid operation, LibraryBatchSeal? seal, ImmutableArray<NativeCatalogEffectProof> effects, CancellationToken token)
    {
        var table = database.GetCollection<BsonDocument>(NativeEditOutboxCollection);
        var positions = seal is null ? NativeDeliveryPositions(database, scope.LibraryId, scope.OriginInstanceId, token) : null;
        var ids = new BsonArray();
        var subjects = new HashSet<(NativeEntityKind Kind, Guid StableId)>();
        foreach (var effect in effects)
        {
            token.ThrowIfCancellationRequested();
            var intent = effect.Approval.Intent;
            if (!subjects.Add((intent.TargetKind, intent.StableEntityId)) || !MatchesManagementProof(review, operation, effect))
                return InvalidNativeOutbox<bool>("native-management-member-proof-invalid");
            var key = new NativeEditOutboxKey(scope.LibraryId, scope.OriginInstanceId, intent.Key.OperationId);
            if (table.Exists(Query.EQ("_id", NativeOutboxId(key))))
                return new Outcome<bool>.Conflict("native-management-member-operation-reused", null);
            if (CommitDesktopNativeApplyMapping(intent, effect.Readback, out var revision) is { } conflict)
                return new Outcome<bool>.Conflict(conflict, null);
            if (review.Key.AgreementId.HasValue && effect.ImportMedia is { } media &&
                RecordNativeImportAudioGeneration(binding, intent, media, LocalImportAudio, 0) is { } invalidMedia)
                return InvalidNativeOutbox<bool>(invalidMedia);
            var approved = new NativeEditOutboxEntry(key, review.BatchId ?? Guid.Empty, seal?.Command.Approval.ReviewId ?? review.Key.ReviewId,
                seal?.OperationId ?? operation, effect.Approval, new(binding.ConfigPath, binding.CatalogPath, binding.MusicRoot),
                revision, effect.Readback, effect.ImportMedia);
            var row = WritePreparedNativeEdit(approved, seal?.Command.Approval.Version.Revision ?? review.Revision, scope,
                directLocalApproval: seal is null);
            row["Intent"].AsDocument[NativeManagementParent] = operation;
            row["Intent"].AsDocument[NativeManagementParentReview] = review.Key.ReviewId;
            var state = row["DeliveryState"].AsDocument;
            state["State"] = "Accepted";
            state["AcceptedNativeRevision"] = revision;
            state["Readback"] = NativeApplyJournalStorage.WriteMutation(effect.Readback);
            table.Insert(row);
            ids.Add(intent.Key.OperationId);
            if (positions is not null && ReleaseNativeEdit(database, table, row, approved, positions) is { } released &&
                released is not Outcome<bool>.Success)
                return released;
        }
        var reviews = database.GetCollection<BsonDocument>(NativeManagementReviews);
        var stored = reviews.FindById(ManagementReviewId(review.Key));
        stored[NativeManagementChildren] = ids;
        return reviews.Update(stored) ? new Outcome<bool>.Success(true)
            : new Outcome<bool>.DependencyFailure("native-management-completion-write-failed", true);
    }

    /// <summary>Checks the real worker acceptance and derives its exact child address from the approved parent.</summary>
    /// <remarks>2026-12-13: TR-NATIVELIBRARY-ARCH-001#ac-contract rejects foreign operation or unrelated row attribution before native outbox admission.</remarks>
    private static bool MatchesManagementProof(NativeManagementReviewEntry review, Guid operation, NativeCatalogEffectProof proof)
    {
        var approval = proof.Approval;
        var intent = approval.Intent;
        var key = intent.Key;
        return key.LibraryId == review.Key.LibraryId && key.AgreementId == (review.Key.AgreementId ?? review.Key.LibraryId) &&
            key.OriginInstanceId == review.Key.OriginInstanceId && intent.LocalCatalogId == review.Key.LocalCatalogId &&
            key.OperationId == NativeGroupEffectIdentity.Operation(operation, intent.TargetKind, intent.StableEntityId) &&
            (NativeMetadataReplicaValues.IsCatalogOnlyIntent(intent) || RegisteredNativePathTransfer.IsAuthorIntent(intent)) &&
            (proof.ImportMedia is null || proof.ImportMedia.Matches(intent)) &&
            NativeApplyJournalStorage.ValidApproval(approval) &&
            NativeApplyJournalStorage.NativeEffectFailure(approval, new(key, approval.ApprovedIntentDigest, proof.Readback)) is null;
    }

    /// <summary>Reports a malformed private completion.</summary>
    private static Outcome<NativeManagementReviewEntry> InvalidManagementCompletion(string code) =>
        new Outcome<NativeManagementReviewEntry>.Invalid([new(code)]);

    /// <summary>Reports a stale local approval or binding before release.</summary>
    private static Outcome<NativeManagementReviewEntry> ManagementCompletionConflict(string code, long? bindingRevision) =>
        new Outcome<NativeManagementReviewEntry>.Conflict(code, bindingRevision);
}
