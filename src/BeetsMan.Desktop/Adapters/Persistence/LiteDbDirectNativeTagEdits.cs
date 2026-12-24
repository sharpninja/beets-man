using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Native.Persistence;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Checks that a selected native local edit is still approved before staging it.</summary>
    internal Task<Outcome<bool>> CheckNativeReplicaTagEditAsync(LibraryBatchScope scope, Guid agreementId, Guid catalogId, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<bool>(repository =>
            AuthorizeNativeReplicaTagEdit(repository, scope, agreementId, catalogId, true, token), token), token);

    /// <summary>Reads or prepares the original single-edit approval under the current selected native catalog.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation snapshots the exact local edit before the first native effect.</remarks>
    internal Task<Outcome<NativeEditOutboxEntry?>> PrepareNativeReplicaTagEditAsync(LibraryBatchScope scope, Guid agreementId, Guid localCatalogId,
        Guid editId, Guid trackId,
        long expectedRevision, ImmutableSortedDictionary<string, string?> patch, NativeReplicaTagBaseline? observed, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<NativeEditOutboxEntry?>(repository =>
        {
            if (editId == Guid.Empty || trackId == Guid.Empty || expectedRevision <= 0)
                return InvalidNativeOutbox<NativeEditOutboxEntry?>("invalid-native-track-tag-edit");
            var admitted = AuthorizeNativeReplicaTagEdit(repository, scope, agreementId, localCatalogId, true, token);
            if (admitted is not Outcome<bool>.Success)
                return NativeBaselineFailure<bool, NativeEditOutboxEntry?>(admitted);
            if (!WithBatchRepository(batch => batch.IsDirect(scope, editId)))
                return InvalidNativeOutbox<NativeEditOutboxEntry?>("native-edit-local-approval-unavailable");

            var key = new NativeEditOutboxKey(scope.LibraryId, scope.OriginInstanceId, editId);
            var outbox = database.GetCollection<BsonDocument>(NativeEditOutboxCollection);
            if (outbox.FindById(NativeOutboxId(key)) is { } prior)
            {
                var stored = ReadNativeOutboxEntry(prior);
                var intent = stored.Approval.Intent;
                return IsOnlyLocalTagEdit(prior, scope.IsDirectPeer, agreementId, localCatalogId) &&
                    intent.StableEntityId == trackId && intent.ExpectedNativeRevision == expectedRevision &&
                    NativeReplicaTrackTagPatch.Matches(intent, patch)
                    ? new Outcome<NativeEditOutboxEntry?>.Success(stored)
                    : new Outcome<NativeEditOutboxEntry?>.Conflict("native-edit-operation-reused", null);
            }
            if (observed is null)
                return new Outcome<NativeEditOutboxEntry?>.Success(null);
            if (observed.Revision != expectedRevision)
                return new Outcome<NativeEditOutboxEntry?>.Conflict("stale-track-tags", observed.Revision);
            var approved = NativeReplicaTrackTagPatch.Create(new(scope.LibraryId, agreementId, scope.OriginInstanceId, editId),
                localCatalogId, trackId, observed.Item, expectedRevision, patch);
            var approval = new NativeApprovedOperation(approved, NativeApprovalDigest.Compute(approved));
            if (!NativeApplyJournalStorage.ValidApproval(approval) || !MatchesDesktopNativeApplyOwner(approved) ||
                NativeOutboxLocations(approved) is not { } locations)
                return new Outcome<NativeEditOutboxEntry?>.Conflict("native-apply-owner-revision-changed", null);
            var entry = new NativeEditOutboxEntry(key, Guid.Empty, Guid.Empty, editId, approval, locations, null, null);
            outbox.Insert(WritePreparedNativeEdit(entry, 0, scope, directLocalApproval: true));
            return new Outcome<NativeEditOutboxEntry?>.Success(entry);
        }, token), token);

    /// <summary>Reads a single edit only through the catalog that owns its original local approval.</summary>
    internal Task<Outcome<NativeEditOutboxEntry?>> ReadNativeReplicaTagEditAsync(LibraryBatchScope scope, Guid agreementId, Guid localCatalogId,
        Guid editId, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<NativeEditOutboxEntry?>(repository =>
        {
            if (editId == Guid.Empty)
                return InvalidNativeOutbox<NativeEditOutboxEntry?>("invalid-native-track-tag-edit");
            var admitted = AuthorizeNativeReplicaTagEdit(repository, scope, agreementId, localCatalogId, false, token);
            if (admitted is not Outcome<bool>.Success)
                return NativeBaselineFailure<bool, NativeEditOutboxEntry?>(admitted);
            var key = new NativeEditOutboxKey(scope.LibraryId, scope.OriginInstanceId, editId);
            var row = database.GetCollection<BsonDocument>(NativeEditOutboxCollection).FindById(NativeOutboxId(key));
            return new Outcome<NativeEditOutboxEntry?>.Success(row is not null && IsOnlyLocalTagEdit(row, scope.IsDirectPeer, agreementId, localCatalogId)
                ? ReadNativeOutboxEntry(row) : null);
        }, token), token);

    /// <summary>Reopens author-approved edits whose local completion may have been interrupted.</summary>
    internal Task<Outcome<IReadOnlyList<NativeEditOutboxEntry>>> ReadPendingNativeReplicaTagEditsAsync(Guid origin, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<IReadOnlyList<NativeEditOutboxEntry>>(repository =>
        {
            var pending = new List<NativeEditOutboxEntry>();
            var outbox = database.GetCollection<BsonDocument>(NativeEditOutboxCollection);
            var directIdentity = database.GetCollection<BsonDocument>("direct_peer_identity").FindById("device");
            var directOrigin = directIdentity is null ? Guid.Empty : ReadDirectIdentity(directIdentity).Identity.InstanceId;
            var scopeQuery = directOrigin != Guid.Empty && directOrigin != origin
                ? Query.Or(Query.EQ(OutboxOrigin, origin), Query.EQ(OutboxOrigin, directOrigin))
                : Query.EQ(OutboxOrigin, origin);
            foreach (var row in outbox.Find(scopeQuery))
            {
                token.ThrowIfCancellationRequested();
                if (!row["Intent"]["DirectLocalApproval"].IsBoolean || !row["Intent"]["DirectLocalApproval"].AsBoolean ||
                    row["DeliveryState"]["State"].AsString != "Prepared")
                    continue;
                var entry = ReadNativeOutboxEntry(row);
                var intent = entry.Approval.Intent;
                var direct = row["Intent"]["DirectPeerBatch"].AsBoolean;
                if (entry.Key.OriginInstanceId != (direct ? directOrigin : origin))
                    continue;
                var scope = new LibraryBatchScope(intent.Key.LibraryId, entry.Key.OriginInstanceId)
                {
                    IsDirectPeer = direct,
                    NativeDirectCatalog = direct ? new(intent.Key.AgreementId, intent.LocalCatalogId) : null
                };
                if (AuthorizeNativeReplicaTagEdit(repository, scope, intent.Key.AgreementId, intent.LocalCatalogId, true, token) is Outcome<bool>.Success &&
                    NativeOutboxLocations(intent) == entry.Locations)
                    pending.Add(entry);
            }
            return new Outcome<IReadOnlyList<NativeEditOutboxEntry>>.Success(pending);
        }, token), token);

    private Outcome<bool> AuthorizeNativeReplicaTagEdit(DirectPeerAgreements repository, LibraryBatchScope scope, Guid agreement, Guid catalog,
        bool writable, CancellationToken token)
    {
        if (scope.NativeDirectCatalog is { } target)
        {
            if (target.AgreementId != agreement || target.LocalCatalogId != catalog)
                return InvalidNativeOutbox<bool>("native-edit-local-approval-unavailable");
            var admitted = ResolveDirectNativeCatalog(repository, target, writable, token);
            if (admitted is not Outcome<SelectedDirectNativeCatalog?>.Success { Value: var selected })
                return NativeBaselineFailure<SelectedDirectNativeCatalog?, bool>(admitted);
            return selected?.Binding.LibraryId == scope.LibraryId && selected.LocalInstanceId == scope.OriginInstanceId
                ? new Outcome<bool>.Success(true) : InvalidNativeOutbox<bool>("native-edit-local-approval-unavailable");
        }

        if (scope.IsDirectPeer || database.GetCollection<BsonDocument>(NativeLibraryBindings).FindById(StoreId) is not null)
            return InvalidNativeOutbox<bool>("native-edit-local-approval-unavailable");
        if (writable && IsRegisteredNativeReplicaRevoked(scope.LibraryId, agreement, scope.OriginInstanceId))
            return new Outcome<bool>.Conflict("native-registered-agreement-revoked", null);
        var read = ReadSelectedRegisteredNativeReplica(scope.LibraryId, scope.OriginInstanceId);
        if (read is not Outcome<SelectedRegisteredNativeReplica?>.Success { Value: var registered })
            return NativeBaselineFailure<SelectedRegisteredNativeReplica?, bool>(read);
        return registered?.AgreementId == agreement && registered.Binding.LocalCatalogId == catalog
            ? new Outcome<bool>.Success(true) : InvalidNativeOutbox<bool>("native-edit-local-approval-unavailable");
    }

    private static bool IsOnlyLocalTagEdit(BsonDocument row, bool direct, Guid agreement, Guid catalog) =>
        row["Intent"]["DirectLocalApproval"].IsBoolean && row["Intent"]["DirectLocalApproval"].AsBoolean &&
        row["Intent"]["DirectPeerBatch"].AsBoolean == direct &&
        row["Intent"]["Operation"]["Key"]["AgreementId"].AsGuid == agreement &&
        row["Intent"]["Operation"]["LocalCatalogId"].AsGuid == catalog;
}
