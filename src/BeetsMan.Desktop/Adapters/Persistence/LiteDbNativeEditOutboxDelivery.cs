using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.NativeManagement;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    private sealed record NativeOutboxAgreement(Guid AgreementId, Guid RecipientInstanceId, Guid LocalCatalogId, string ScopeDigest, long ApprovalRevision);

    /// <summary>Publishes only completed operations from the exact batch and pins scoped delivery positions while finalizing its receipt.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-002#ac-batch-commit and FR-LIBRARYREPLICA-001#ac-durable-reconciliation retain private local acceptance until the whole review is resolved.</remarks>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review and ac-import-retag release verified group members at the original batch positions.</remarks>
    private static Outcome<bool> ReleaseOrderedNativeEdits(ILiteDatabase store, LibraryBatchScope scope, LibraryBatchCommitRecord committed,
        ImmutableArray<LibraryBatchEntry> entries)
    {
        var outbox = store.GetCollection<BsonDocument>(NativeEditOutboxCollection);
        var positions = NativeDeliveryPositions(store, scope.LibraryId, scope.OriginInstanceId, CancellationToken.None);
        foreach (var operation in entries)
        {
            var management = operation.Change.IsNativeManagement ? ManagementStageKey(operation.Change) : null;
            var effectIds = management is null
                ? operation.NativeEffects().Select(effect => effect.Key.OperationId).ToArray()
                : ReadManagementEffectIds(store, management);
            if (effectIds is null)
                return new Outcome<bool>.DependencyFailure("native-management-member-proof-unavailable", true);
            var localRemoval = (operation.Change as LibraryBatchChange.Remove)?.Native;
            for (var index = 0; index < effectIds.Length; index++)
            {
                var key = new NativeEditOutboxKey(scope.LibraryId, scope.OriginInstanceId, effectIds[index]);
                if (outbox.FindById(NativeOutboxId(key)) is not { } row)
                    return new Outcome<bool>.DependencyFailure("native-edit-acceptance-unavailable", true);
                var entry = ReadNativeOutboxEntry(row);
                var state = row["DeliveryState"].AsDocument;
                if (entry.BatchId != committed.Receipt.Version.BatchId || entry.ReviewId != committed.Seal.Command.Approval.ReviewId ||
                    entry.ApprovalOperationId != committed.Seal.OperationId || entry.Readback is null || state["State"].AsString != "Accepted" ||
                    (localRemoval?.Entries[index].Audio is { } file && !NativeBatchAudioProofMatches(row, file)) ||
                    management is not null && !MatchesManagementBatchMember(row, operation.OperationId, management.ReviewId))
                    return new Outcome<bool>.DependencyFailure("native-edit-acceptance-unavailable", true);

                var released = ReleaseNativeEdit(store, outbox, row, entry, positions);
                if (released is not Outcome<bool>.Success)
                    return released;
            }
        }
        return new Outcome<bool>.Success(true);
    }

    /// <summary>Loads the ordered child operation IDs durably committed beside the private group result.</summary>
    /// <remarks>2026-12-13: FR-LIBRARY-002#ac-batch-commit distinguishes an exact group with no catalog effects from absent proof.</remarks>
    private static Guid[]? ReadManagementEffectIds(ILiteDatabase store, NativeManagementReviewKey key)
    {
        var row = store.GetCollection<BsonDocument>(NativeManagementReviews).FindById(ManagementReviewId(key));
        return row is not null && row[NativeManagementChildren].IsArray
            ? row[NativeManagementChildren].AsArray.Select(item => item.AsGuid).ToArray() : null;
    }

    /// <summary>Checks the outbox child's exact native management review and issuing operation.</summary>
    /// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-durable-reconciliation never consumes another result at the same batch slot.</remarks>
    private static bool MatchesManagementBatchMember(BsonDocument row, Guid parent, Guid review) =>
        row["Intent"].AsDocument is { } intent && intent[NativeManagementParent].IsGuid && intent[NativeManagementParent].AsGuid == parent &&
        intent[NativeManagementParentReview].IsGuid && intent[NativeManagementParentReview].AsGuid == review;

    private static Outcome<bool> ReleaseNativeEdit(ILiteDatabase store, ILiteCollection<BsonDocument> outbox,
        BsonDocument row, NativeEditOutboxEntry entry, Dictionary<Guid, long> positions)
    {
        var targets = new BsonArray();
        var origin = entry.Key.OriginInstanceId;
        foreach (var agreement in ActiveNativeOutboxAgreements(store, entry.Key.LibraryId, entry.Approval.Intent.LocalCatalogId)
            .Where(agreement => agreement.RecipientInstanceId != origin).OrderBy(agreement => agreement.AgreementId))
        {
            var previous = positions.GetValueOrDefault(agreement.AgreementId);
            if (previous == long.MaxValue)
                return new Outcome<bool>.Conflict("native-edit-delivery-position-exhausted", previous);
            var next = previous + 1;
            positions[agreement.AgreementId] = next;
            targets.Add(new BsonDocument
            {
                ["AgreementId"] = agreement.AgreementId, ["RecipientInstanceId"] = agreement.RecipientInstanceId,
                ["ScopeDigest"] = agreement.ScopeDigest, ["ApprovalRevision"] = agreement.ApprovalRevision, ["Position"] = next
            });
        }
        var state = row["DeliveryState"].AsDocument;
        state["Agreements"] = targets;
        state["State"] = "Deliverable";
        return outbox.Update(row) ? new Outcome<bool>.Success(true) : new Outcome<bool>.DependencyFailure("native-edit-delivery-write-failed", true);
    }

    /// <summary>Reads the exact author and recipient position using the currently active approval.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment and ac-durable-reconciliation prohibit delivery after revocation or under changed terms.</remarks>
    private Outcome<NativeEditDelivery?> ReadNativeDelivery(Guid libraryId, Guid agreementId, Guid originInstanceId, Guid recipientInstanceId,
        long position, out (BsonDocument Row, BsonDocument Target)? stored, CancellationToken token)
    {
        stored = null;
        if (!ValidNativeDeliveryScope(libraryId, agreementId, originInstanceId) || recipientInstanceId == Guid.Empty ||
            recipientInstanceId == originInstanceId || position <= 0)
            return InvalidNativeOutbox<NativeEditDelivery?>("invalid-native-delivery-scope");
        var binding = database.GetCollection<BsonDocument>(NativeReplicaBindings).FindById(NativeReplicaEnrollmentId(libraryId, agreementId));
        if (ReadNativeOutboxAgreement(binding, libraryId) is not { } active || active.RecipientInstanceId != recipientInstanceId)
            return InvalidNativeOutbox<NativeEditDelivery?>("native-edit-delivery-agreement-unavailable");

        foreach (var row in NativeDeliveryRows(database, libraryId, originInstanceId))
        {
            token.ThrowIfCancellationRequested();
            var target = NativeDeliveryTargets(row).SingleOrDefault(target => target["AgreementId"].AsGuid == agreementId && target["Position"].AsInt64 == position);
            if (target is null)
                continue;
            var entry = ReadNativeOutboxEntry(row);
            if (entry.Readback is null || entry.AcceptedNativeRevision is not { } revision || entry.Approval.Intent.LocalCatalogId != active.LocalCatalogId ||
                target["RecipientInstanceId"].AsGuid != recipientInstanceId || target["ApprovalRevision"].AsInt64 != active.ApprovalRevision ||
                target["ScopeDigest"].AsString != active.ScopeDigest)
                return InvalidNativeOutbox<NativeEditDelivery?>("native-edit-delivery-agreement-changed");
            stored = (row, target);
            return new Outcome<NativeEditDelivery?>.Success(new(entry.Key, agreementId, recipientInstanceId, position, entry.Approval, entry.Readback,
                revision, target["AcknowledgedNativeRevision"].IsInt64 ? target["AcknowledgedNativeRevision"].AsInt64 : null, entry.ImportMedia));
        }
        return new Outcome<NativeEditDelivery?>.Success(null);
    }

    /// <summary>Retains the first exact recipient acknowledgment and rejects changed replays.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation advances no peer position before verified acceptance.</remarks>
    private Outcome<NativeEditDelivery> AcknowledgeNativeDelivery(NativeEditDeliveryAcknowledgment acknowledgement, CancellationToken token)
    {
        if (acknowledgement is null || acknowledgement.Key is null || acknowledgement.AcceptedNativeRevision <= 0 ||
            !IsNativeDigest(acknowledgement.ApprovalDigest))
            return InvalidNativeOutbox<NativeEditDelivery>("invalid-native-delivery-acknowledgement");
        var key = acknowledgement.Key;
        var result = ReadNativeDelivery(key.LibraryId, acknowledgement.AgreementId, key.OriginInstanceId, acknowledgement.RecipientInstanceId,
            acknowledgement.Position, out var storage, token);
        if (result is not Outcome<NativeEditDelivery?>.Success { Value: { } delivered } || storage is not { } stored ||
            delivered.Key != key || !stored.Target["SupersessionOfferDigest"].IsNull || !stored.Target[RegisteredMetadataAuthorDisposition].IsNull ||
            !string.Equals(acknowledgement.ApprovalDigest, delivered.Approval.ApprovedIntentDigest, StringComparison.Ordinal))
            return new Outcome<NativeEditDelivery>.Conflict("native-edit-delivery-acknowledgement-mismatch", null);
        var revision = acknowledgement.AcceptedNativeRevision;
        if (delivered.AcknowledgedNativeRevision is { } previous)
            return previous == revision ? new Outcome<NativeEditDelivery>.Success(delivered) :
                new Outcome<NativeEditDelivery>.Conflict("native-edit-delivery-acknowledgement-changed", previous);
        stored.Target["AcknowledgedNativeRevision"] = revision;
        return database.GetCollection<BsonDocument>(NativeEditOutboxCollection).Update(stored.Row) ?
            new Outcome<NativeEditDelivery>.Success(delivered with { AcknowledgedNativeRevision = revision }) :
            new Outcome<NativeEditDelivery>.DependencyFailure("native-edit-delivery-write-failed", true);
    }

    /// <summary>Reads each exact author's delivery head without depending on network availability.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume separates source delivery progress from catalog and listener revisions.</remarks>
    private static Dictionary<Guid, long> NativeDeliveryPositions(ILiteDatabase store, Guid library, Guid origin, CancellationToken token)
    {
        var heads = new Dictionary<Guid, long>();
        var positions = new HashSet<(Guid Agreement, long Position)>();
        foreach (var row in NativeDeliveryRows(store, library, origin))
        {
            token.ThrowIfCancellationRequested();
            foreach (var target in NativeDeliveryTargets(row))
            {
                if (!target["AgreementId"].IsGuid || target["AgreementId"].AsGuid == Guid.Empty || !target["Position"].IsInt64 ||
                    target["Position"].AsInt64 <= 0 || !positions.Add((target["AgreementId"].AsGuid, target["Position"].AsInt64)))
                    throw new IOException("Invalid native outbox delivery position.");
                var agreement = target["AgreementId"].AsGuid;
                heads[agreement] = Math.Max(heads.GetValueOrDefault(agreement), target["Position"].AsInt64);
            }
        }
        if (positions.GroupBy(position => position.Agreement).Any(group => group.LongCount() != heads[group.Key]))
            throw new IOException("Incomplete native outbox delivery positions.");
        return heads;
    }

    /// <summary>Reads only the exact originating library and author's persisted outbound rows.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities preserves independent author and replica ordering.</remarks>
    private static IEnumerable<BsonDocument> NativeDeliveryRows(ILiteDatabase store, Guid library, Guid origin) =>
        store.GetCollection<BsonDocument>(NativeEditOutboxCollection).Find(Query.And(Query.EQ(OutboxLibrary, library), Query.EQ(OutboxOrigin, origin)))
            .Where(row => row["DeliveryState"].AsDocument["State"].AsString == "Deliverable");

    /// <summary>Reads the typed per-agreement positions of one finalized native row.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories surfaces damaged delivery state before issuing a missing or partial result.</remarks>
    private static IEnumerable<BsonDocument> NativeDeliveryTargets(BsonDocument row) => row["DeliveryState"].AsDocument["Agreements"].AsArray
        .Select(value => value.IsDocument ? value.AsDocument : throw new IOException("Invalid native outbox agreement."));

    /// <summary>Loads the active approved replica scopes from the selected native catalog alone.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment prevents delivery to undiscovered, foreign or revoked recipients.</remarks>
    private static IEnumerable<NativeOutboxAgreement> ActiveNativeOutboxAgreements(ILiteDatabase store, Guid library, Guid catalog) =>
        store.GetCollection<BsonDocument>(NativeReplicaBindings).Find(Query.EQ("LocalCatalogId", catalog))
            .Select(row => ReadNativeOutboxAgreement(row, library)).OfType<NativeOutboxAgreement>();

    /// <summary>Recognizes only typed, current approved Native Direct or registered-host scopes.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract pins author delivery to the exact durable consent and revision.</remarks>
    private static NativeOutboxAgreement? ReadNativeOutboxAgreement(BsonDocument? row, Guid library)
    {
        if (row is null || !row["_id"].IsDocument || row["State"].AsString != "Active" ||
            row["Transport"].AsString is not ("Direct" or "RegisteredHost") || !row["LocalCatalogId"].IsGuid || row["LocalCatalogId"].AsGuid == Guid.Empty ||
            !row["PeerInstanceId"].IsGuid || row["PeerInstanceId"].AsGuid == Guid.Empty || !row["ApprovalRevision"].IsInt64 || row["ApprovalRevision"].AsInt64 <= 0 ||
            !row["ApprovedScopeDigest"].IsString || !IsNativeDigest(row["ApprovedScopeDigest"].AsString))
            return null;
        var key = row["_id"].AsDocument;
        return key["LibraryId"].IsGuid && key["LibraryId"].AsGuid == library && key["AgreementId"].IsGuid && key["AgreementId"].AsGuid != Guid.Empty
            ? new(key["AgreementId"].AsGuid, row["PeerInstanceId"].AsGuid, row["LocalCatalogId"].AsGuid,
                row["ApprovedScopeDigest"].AsString, row["ApprovalRevision"].AsInt64) : null;
    }
}
