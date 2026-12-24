using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Native.Persistence;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Owns reviewed native edit preparation, independent local acceptance, and ordered agreement delivery.</summary>
/// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities and FR-LIBRARYREPLICA-001#ac-durable-reconciliation pin the complete owning effect before any receipt or transport progress.</remarks>
public sealed partial class LiteDbDesktopPlaylistStore : INativeEditOutbox
{
    private const string NativeEditOutboxCollection = "native_edit_outbox";
    private const string OutboxLibrary = "$._id.LibraryId";
    private const string OutboxOrigin = "$._id.OriginInstanceId";
    private const string NativeImportMedia = "NativeImportMedia";

    /// <summary>Scopes native outbox reads and review release to the owning library.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories keeps the compound C4 outbox key without copying native catalog metadata.</remarks>
    private static void EnsureNativeEditOutboxIndex(ILiteDatabase store) => store.GetCollection<BsonDocument>(NativeEditOutboxCollection)
        .EnsureIndex("NativeOutboxLibraryId", BsonExpression.Create(OutboxLibrary));

    /// <inheritdoc />
    Task<Outcome<ImmutableArray<NativeEditOutboxEntry>>> INativeEditOutbox.PrepareNativeEditBatchAsync(LibraryBatchScope scope,
        LibraryBatchReview review, Guid approvalOperationId, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<ImmutableArray<NativeEditOutboxEntry>>(repository =>
        {
            if (review is null)
                return InvalidNativeOutbox<ImmutableArray<NativeEditOutboxEntry>>("invalid-native-edit-review");
            if (scope.NativeDirectCatalog is { } target)
            {
                var admitted = ResolveDirectNativeCatalog(repository, target, true, token);
                if (admitted is not Outcome<SelectedDirectNativeCatalog?>.Success { Value: var selected })
                    return NativeBaselineFailure<SelectedDirectNativeCatalog?, ImmutableArray<NativeEditOutboxEntry>>(admitted);
                if (selected?.Binding.LibraryId != scope.LibraryId || selected.LocalInstanceId != scope.OriginInstanceId ||
                    review.Entries.Any(entry => entry.Change is LibraryBatchChange.Remove { Native: { } removal } &&
                        removal.SnapshotId != selected.SnapshotId))
                    return InvalidNativeOutbox<ImmutableArray<NativeEditOutboxEntry>>("native-edit-catalog-binding-changed");
            }
            else if (!review.Entries.IsDefaultOrEmpty)
            {
                foreach (var entry in review.Entries)
                {
                    if (entry.Change is LibraryBatchChange.Remove { Native: { } removal })
                    {
                        var registered = ReadSelectedRegisteredNativeReplica(scope.LibraryId, scope.OriginInstanceId);
                        if (registered is not Outcome<SelectedRegisteredNativeReplica?>.Success { Value: { } receiver } ||
                            receiver.SnapshotId != removal.SnapshotId || receiver.Binding.LocalCatalogId != removal.LocalCatalogId ||
                            receiver.AgreementId != removal.AgreementId)
                            return InvalidNativeOutbox<ImmutableArray<NativeEditOutboxEntry>>("native-edit-catalog-binding-changed");
                    }
                    else if (entry.Change is not LibraryBatchChange.NativeMetadata { ReviewedCatalogRevision: not null })
                    {
                        continue;
                    }
                    var first = entry.NativeEffects().FirstOrDefault();
                    if (first is null)
                        return InvalidNativeOutbox<ImmutableArray<NativeEditOutboxEntry>>("invalid-native-edit-review");
                    var authorized = AuthorizeNativeReplicaTagEdit(repository, scope, first.Key.AgreementId, first.LocalCatalogId, true, token);
                    if (authorized is not Outcome<bool>.Success)
                        return NativeBaselineFailure<bool, ImmutableArray<NativeEditOutboxEntry>>(authorized);
                }
            }
            var ratings = review.Entries.Any(entry => entry.Change is LibraryBatchChange.TrackRating { Native: not null });
            if (ratings)
            {
                var checkedRatings = PlanSelectedNativeTrackRatingBatch(scope, review, approvalOperationId, token);
                if (checkedRatings is not Outcome<bool>.Success)
                    return NativeBaselineFailure<bool, ImmutableArray<NativeEditOutboxEntry>>(checkedRatings);
            }
            var favorites = review.Entries.Any(entry => entry.Change is LibraryBatchChange.Favorite { RegisteredNative: not null });
            var playlists = review.Entries.Any(entry => entry.Change is LibraryBatchChange.Playlist { RegisteredCatalog: not null });
            return PrepareNativeEditBatch(scope, review, approvalOperationId, token, allowNativeRatings: ratings,
                allowRegisteredFavorites: favorites, allowRegisteredPlaylists: playlists);
        }, token), token);

    /// <inheritdoc />
    Task<Outcome<NativeEditOutboxEntry>> INativeEditOutbox.CompleteNativeEditAsync(NativeEditOutboxKey key,
        NativeApplyVerification verification, CancellationToken token) => OnLaneAsync(() => Transact(() => CompleteNativeEdit(key, verification), token), token);

    /// <inheritdoc />
    Task<Outcome<long>> INativeEditOutbox.ReadNativeEditDeliveryPositionAsync(Guid libraryId, Guid agreementId, Guid originInstanceId,
        CancellationToken token) => OnLaneAsync<long>(() => ValidNativeDeliveryScope(libraryId, agreementId, originInstanceId)
        ? new Outcome<long>.Success(NativeDeliveryPositions(database, libraryId, originInstanceId, token).GetValueOrDefault(agreementId))
        : InvalidNativeOutbox<long>("invalid-native-delivery-scope"), token);

    /// <inheritdoc />
    Task<Outcome<NativeEditDelivery?>> INativeEditOutbox.ReadNativeEditDeliveryAsync(Guid libraryId, Guid agreementId, Guid originInstanceId,
        Guid recipientInstanceId, long position, CancellationToken token) => OnLaneAsync(() => ReadNativeDelivery(
            libraryId, agreementId, originInstanceId, recipientInstanceId, position, out _, token), token);

    /// <inheritdoc />
    Task<Outcome<NativeEditDelivery>> INativeEditOutbox.AcknowledgeNativeEditDeliveryAsync(NativeEditDeliveryAcknowledgment acknowledgement,
        CancellationToken token) => OnLaneAsync(() => Transact(() => AcknowledgeNativeDelivery(acknowledgement, token), token), token);

    /// <summary>Loads the full sealed review and inserts only its exact metadata operations.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-002#ac-batch-local and ac-batch-commit bind the persisted review, stage identity, exact owning catalog and original operation before effects.</remarks>
    private Outcome<ImmutableArray<NativeEditOutboxEntry>> PrepareNativeEditBatch(LibraryBatchScope scope, LibraryBatchReview review,
        Guid approvalOperationId, CancellationToken token, bool allowDirectAppRecords = false, bool allowNativeRatings = false,
        bool allowRegisteredFavorites = false, bool allowRegisteredPlaylists = false)
    {
        if (scope.LibraryId == Guid.Empty || scope.OriginInstanceId == Guid.Empty || review is null || review.ReviewId is not { } reviewId ||
            reviewId == Guid.Empty || approvalOperationId == Guid.Empty || review.Entries.IsDefaultOrEmpty ||
            review.Entries.Any(entry => !entry.Change.IsNativeManagement &&
                entry.Change is not (LibraryBatchChange.NativeMetadata or LibraryBatchChange.Remove { Native: not null }) &&
                !(allowDirectAppRecords && scope.NativeDirectCatalog.HasValue &&
                    entry.Change is LibraryBatchChange.Playlist or LibraryBatchChange.Favorite) &&
                !(allowNativeRatings && entry.Change is LibraryBatchChange.TrackRating { Native: not null }) &&
                !(allowRegisteredFavorites && entry.Change is LibraryBatchChange.Favorite { RegisteredNative: not null }) &&
                !(allowRegisteredPlaylists && entry.Change is LibraryBatchChange.Playlist { RegisteredCatalog: not null })))
            return InvalidNativeOutbox<ImmutableArray<NativeEditOutboxEntry>>("invalid-native-edit-review");

        return WithBatchRepository<Outcome<ImmutableArray<NativeEditOutboxEntry>>>(repository =>
        {
            if (!NativeSealMatches(repository.Read(scope), review.Version, reviewId, approvalOperationId))
                return new Outcome<ImmutableArray<NativeEditOutboxEntry>>.Conflict("stale-native-edit-review", null);
            var stored = repository.ReadEntries(scope, review.Version.BatchId);
            if (stored.Length != review.Entries.Length)
                return new Outcome<ImmutableArray<NativeEditOutboxEntry>>.Conflict("stale-native-edit-review", null);

            var outbox = database.GetCollection<BsonDocument>(NativeEditOutboxCollection);
            var accepted = ImmutableArray.CreateBuilder<NativeEditOutboxEntry>(stored.Length);
            var previous = new Dictionary<(NativeEntityKind Kind, Guid Entity), NativeApplyIntent>();
            for (var index = 0; index < stored.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var row = stored[index];
                var submitted = review.Entries[index];
                if (row.Position != index + 1 || row.OperationId != submitted.OperationId || row.Position != submitted.Position)
                    return new Outcome<ImmutableArray<NativeEditOutboxEntry>>.Conflict("stale-native-edit-review", null);
                if (row.Change.IsNativeManagement && ExactNativeManagementStage(row, submitted))
                    continue;
                if (allowDirectAppRecords && row.Change is LibraryBatchChange.Playlist list &&
                    submitted.Change is LibraryBatchChange.Playlist requestedList && SameNativeDirectPlaylistReview(list, requestedList))
                    continue;
                if (allowDirectAppRecords && row.Change is LibraryBatchChange.Favorite favorite && favorite == submitted.Change)
                    continue;
                if (allowNativeRatings && row.Change is LibraryBatchChange.TrackRating { Native: not null } rating && rating == submitted.Change)
                    continue;
                if (allowRegisteredFavorites && row.Change is LibraryBatchChange.Favorite { RegisteredNative: not null } registeredFavorite &&
                    registeredFavorite == submitted.Change)
                    continue;
                if (allowRegisteredPlaylists && row.Change is LibraryBatchChange.Playlist { RegisteredCatalog: { } registeredScope } registeredPlaylist &&
                    submitted.Change is LibraryBatchChange.Playlist { RegisteredCatalog: { } requestedScope } submittedPlaylist &&
                    registeredScope == requestedScope && SameNativeDirectPlaylistReview(registeredPlaylist, submittedPlaylist))
                    continue;
                var (pinned, requested) = (row.NativeEffects(), submitted.NativeEffects());
                if (pinned.IsEmpty || pinned.Length != requested.Length ||
                    (row.Change is LibraryBatchChange.Remove || submitted.Change is LibraryBatchChange.Remove) &&
                    !MatchesNativeRemovalStage(row, submitted))
                    return new Outcome<ImmutableArray<NativeEditOutboxEntry>>.Conflict("stale-native-edit-review", null);

                for (var effectIndex = 0; effectIndex < pinned.Length; effectIndex++)
                {
                    var intent = pinned[effectIndex];
                    var operation = row.Change is LibraryBatchChange.NativeMetadata ? row.OperationId : intent.Key.OperationId;
                    var digest = NativeApprovalDigest.Compute(intent);
                    var approval = new NativeApprovedOperation(intent, digest);
                    if (!NativeStageScopeMatches(intent, scope, operation) || !NativeApplyJournalStorage.ValidApproval(approval) ||
                        !string.Equals(digest, NativeApprovalDigest.Compute(requested[effectIndex]), StringComparison.Ordinal))
                        return new Outcome<ImmutableArray<NativeEditOutboxEntry>>.Conflict("stale-native-edit-review", null);
                    var key = new NativeEditOutboxKey(scope.LibraryId, scope.OriginInstanceId, operation);
                    var owner = (intent.TargetKind, intent.StableEntityId);
                    if (outbox.FindById(NativeOutboxId(key)) is { } prior)
                    {
                        var existing = ReadNativeOutboxEntry(prior);
                        if (existing.BatchId != review.Version.BatchId || existing.ReviewId != reviewId ||
                            existing.ApprovalOperationId != approvalOperationId || existing.Approval.ApprovedIntentDigest != digest)
                            return new Outcome<ImmutableArray<NativeEditOutboxEntry>>.Conflict("native-edit-operation-reused", null);
                        if (existing.AcceptedNativeRevision is null && NativeOutboxLocations(intent) != existing.Locations)
                            return new Outcome<ImmutableArray<NativeEditOutboxEntry>>.DependencyFailure("native-edit-catalog-binding-changed", false);
                        accepted.Add(existing);
                    }
                    else
                    {
                        var locations = NativeOutboxLocations(intent);
                        var matches = previous.TryGetValue(owner, out var preceding)
                            ? FollowsReviewedNativeEdit(preceding, intent) : MatchesDesktopNativeApplyOwner(intent);
                        if (locations is null || !matches)
                            return new Outcome<ImmutableArray<NativeEditOutboxEntry>>.Conflict("native-apply-owner-revision-changed", null);
                        var entry = new NativeEditOutboxEntry(key, review.Version.BatchId, reviewId, approvalOperationId, approval, locations, null, null);
                        outbox.Insert(WritePreparedNativeEdit(entry, review.Version.Revision, scope));
                        accepted.Add(entry);
                    }
                    previous[owner] = intent;
                }
            }
            return new Outcome<ImmutableArray<NativeEditOutboxEntry>>.Success(accepted.ToImmutable());
        });
    }

    private static bool MatchesNativeRemovalStage(LibraryBatchEntry first, LibraryBatchEntry second) =>
        first.Change is LibraryBatchChange.Remove { Native: { } pinned } remove &&
        second.Change is LibraryBatchChange.Remove { Native: { } requested } submitted &&
        remove.Approval == submitted.Approval && pinned.Matches(requested, first.OperationId);

    /// <summary>Commits the verified owning mapping, exact local readback and accepted revision in one write.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories rejects same-value foreign proof and leaves accepted edits private until the batch finalizes.</remarks>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review keeps ordinary removal children private until the exact parent authorizes complete metadata delivery.</remarks>
    private Outcome<NativeEditOutboxEntry> CompleteNativeEdit(NativeEditOutboxKey key, NativeApplyVerification verification)
    {
        if (key is null || !ValidNativeDeliveryScope(key.LibraryId, key.OperationId, key.OriginInstanceId) || verification is null)
            return InvalidNativeOutbox<NativeEditOutboxEntry>("invalid-native-edit-operation");
        var table = database.GetCollection<BsonDocument>(NativeEditOutboxCollection);
        if (table.FindById(NativeOutboxId(key)) is not { } row)
            return InvalidNativeOutbox<NativeEditOutboxEntry>("native-edit-not-approved");
        var entry = ReadNativeOutboxEntry(row);
        if (NativeApplyJournalStorage.NativeEffectFailure(entry.Approval, verification) is { } failure)
            return new Outcome<NativeEditOutboxEntry>.Conflict(failure, entry.AcceptedNativeRevision);
        if (entry.Readback is { } prior)
            return NativeApplyJournalStorage.WriteMutation(prior).Equals(NativeApplyJournalStorage.WriteMutation(verification.Mutation))
                ? new Outcome<NativeEditOutboxEntry>.Success(entry) : new Outcome<NativeEditOutboxEntry>.Conflict("native-edit-readback-changed", entry.AcceptedNativeRevision);

        var details = row["Intent"].AsDocument;
        var isDirectEdit = details["DirectLocalApproval"].IsBoolean && details["DirectLocalApproval"].AsBoolean;
        var isRemovalChild = !details[NativeRemovalParentMarker].IsNull;
        if (isRemovalChild && (isDirectEdit || !HasNativeRemovalChildApproval(details, entry)))
            return new Outcome<NativeEditOutboxEntry>.Conflict("native-removal-approval-changed", null);
        var scope = new LibraryBatchScope(key.LibraryId, key.OriginInstanceId)
        {
            IsDirectPeer = details["DirectPeerBatch"].AsBoolean,
            NativeDirectCatalog = details["NativeDirectCatalog"].IsBoolean && details["NativeDirectCatalog"].AsBoolean
                ? new(entry.Approval.Intent.Key.AgreementId, entry.Approval.Intent.LocalCatalogId) : null
        };
        var version = new LibraryBatchVersion(entry.BatchId, details["ReviewVersion"].AsInt64);
        if (!isDirectEdit && !isRemovalChild &&
            !WithBatchRepository(repository => NativeSealMatches(repository.Read(scope), version, entry.ReviewId, entry.ApprovalOperationId)))
            return new Outcome<NativeEditOutboxEntry>.Conflict("stale-native-edit-review", null);
        if (CommitDesktopNativeApplyMapping(entry.Approval.Intent, verification.Mutation, out var revision) is { } conflict)
            return new Outcome<NativeEditOutboxEntry>.Conflict(conflict, null);

        var state = row["DeliveryState"].AsDocument;
        state["State"] = "Accepted";
        state["AcceptedNativeRevision"] = revision;
        state["Readback"] = NativeApplyJournalStorage.WriteMutation(verification.Mutation);
        if (isDirectEdit)
        {
            var positions = NativeDeliveryPositions(database, key.LibraryId, key.OriginInstanceId, CancellationToken.None);
            var released = ReleaseNativeEdit(database, table, row, entry, positions);
            return released is Outcome<bool>.Success ? new Outcome<NativeEditOutboxEntry>.Success(entry with
                { AcceptedNativeRevision = revision, Readback = verification.Mutation }) : NativeBaselineFailure<bool, NativeEditOutboxEntry>(released);
        }
        return table.Update(row) ? new Outcome<NativeEditOutboxEntry>.Success(entry with { AcceptedNativeRevision = revision, Readback = verification.Mutation }) :
            new Outcome<NativeEditOutboxEntry>.DependencyFailure("native-edit-outbox-write-failed", true);
    }

    /// <summary>Validates the original staged native approval identity without selecting a fallback scope.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-002#ac-batch-review keeps exact library, origin and operation identity with metadata-only intent.</remarks>
    private static bool NativeStageScopeMatches(NativeApplyIntent intent, LibraryBatchScope scope, Guid operation) =>
        intent.Key.LibraryId == scope.LibraryId && intent.Key.OriginInstanceId == scope.OriginInstanceId && intent.Key.OperationId == operation &&
        (scope.NativeDirectCatalog is not { } selected || selected.AgreementId == intent.Key.AgreementId && selected.LocalCatalogId == intent.LocalCatalogId) &&
        intent.Restoration is null && intent.FileEffect is null && (intent.Accepted is not null || NativeMetadataReplicaValues.IsCatalogOnlyIntent(intent));

    /// <summary>Checks the actual persisted review seal required before any native effect.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-002#ac-batch-commit forbids staged or reverted work from leaving the originating batch.</remarks>
    private static bool NativeSealMatches(LibraryBatchRecord state, LibraryBatchVersion version, Guid review, Guid operation) =>
        state.BatchId == version.BatchId && state.Revision == version.Revision && state.ReviewId == review &&
        state.Seal is { } seal && seal.OperationId == operation && seal.Command.Approval == new LibraryBatchApproval(version, review);

    /// <summary>Validates exact sequential changes to the same native recording before publishing any part of a review.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-002#ac-batch-commit rejects overlapping stale before values without a physical write.</remarks>
    private static bool FollowsReviewedNativeEdit(NativeApplyIntent previous, NativeApplyIntent next) =>
        previous.Accepted is { NativeKey: > 0 } before && next.ExpectedNativeRevision == (previous.ExpectedNativeRevision ?? 0) + 1 &&
        previous.LocalCatalogId == next.LocalCatalogId &&
        string.Equals(NativeApprovalDigest.Compute(next with { Before = before }), NativeApprovalDigest.Compute(next), StringComparison.Ordinal);

    /// <summary>Resolves the actual owning paths associated with the approved local metadata scope.</summary>
    /// <remarks>2026-12-05: TR-NATIVELIBRARY-ARCH-001#ac-contract uses the configured native catalog and music root without acquiring a network lease.</remarks>
    private NativeLibraryLocations? NativeOutboxLocations(NativeApplyIntent intent)
    {
        var row = database.GetCollection<BsonDocument>(NativeLibraryBindings).FindOne(Query.EQ("LocalCatalogId", intent.LocalCatalogId));
        return row is not null && ReadNativeBinding(row) is { } binding && binding.LibraryId == intent.Key.LibraryId
            ? new(binding.ConfigPath, binding.CatalogPath, binding.MusicRoot) : null;
    }

    /// <summary>Encodes the exact pinned outbox row before any local metadata write.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities records only the approved native edit and its private delivery state.</remarks>
    private static BsonDocument WritePreparedNativeEdit(NativeEditOutboxEntry entry, long reviewVersion, LibraryBatchScope scope,
        bool directLocalApproval = false) => WriteOutboxImportMedia(new BsonDocument
    {
        ["_id"] = NativeOutboxId(entry.Key), ["StableEntityId"] = entry.Approval.Intent.StableEntityId,
        ["BatchId"] = entry.BatchId, ["ReviewId"] = entry.ReviewId, ["ApprovedBaselineRevision"] = entry.Approval.Intent.ExpectedNativeRevision ?? 0L,
        ["Intent"] = new BsonDocument
        {
            ["Operation"] = NativeApplyJournalStorage.WriteIntent(entry.Approval.Intent), ["ApprovedIntentDigest"] = entry.Approval.ApprovedIntentDigest,
            ["ApprovalOperationId"] = entry.ApprovalOperationId, ["ReviewVersion"] = reviewVersion, ["DirectPeerBatch"] = scope.IsDirectPeer,
            ["NativeDirectCatalog"] = scope.NativeDirectCatalog.HasValue, ["DirectLocalApproval"] = directLocalApproval,
            ["ConfigPath"] = entry.Locations.ConfigurationPath, ["CatalogPath"] = entry.Locations.CatalogPath, ["MusicRoot"] = entry.Locations.MusicRoot
        },
        ["DeliveryState"] = new BsonDocument { ["State"] = "Prepared", ["Agreements"] = new BsonArray() }
    }, entry.ImportMedia);

    /// <summary>Records the verified audio generation under the independently attributed native Item effect.</summary>
    /// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-native-pending-track retains new and predecessor hashes on same-path replacement.</remarks>
    private static BsonDocument WriteOutboxImportMedia(BsonDocument row, NativeImportedMedia? media)
    {
        if (media is not null)
            row["Intent"].AsDocument[NativeImportMedia] = WriteNativeImportedMedia(media);
        return row;
    }

    /// <summary>Parses the optional file receipt and rejects malformed or mismatched author state.</summary>
    /// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-durable-reconciliation validates retained media independently on every readback.</remarks>
    private static NativeImportedMedia? ReadOutboxImportMedia(BsonValue saved, NativeApplyIntent intent)
    {
        if (saved.IsNull)
            return null;
        return ReadNativeImportedMedia(saved) is { } media && media.Matches(intent) ? media :
            throw new IOException("The native import media entry differs from its Item approval.");
    }

    /// <summary>Reopens the typed approved intent, exact scope and verified accepted row after restart.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation refuses an unverified or changed stored outcome.</remarks>
    private static NativeEditOutboxEntry ReadNativeOutboxEntry(BsonDocument row)
    {
        if (!row["_id"].IsDocument || !row["Intent"].IsDocument || !row["DeliveryState"].IsDocument)
            throw new IOException("Invalid native outbox document.");
        var identity = row["_id"].AsDocument;
        var intent = row["Intent"].AsDocument;
        var state = row["DeliveryState"].AsDocument;
        try
        {
            if (!identity["LibraryId"].IsGuid || !identity["OriginInstanceId"].IsGuid || !identity["OperationId"].IsGuid ||
                !intent["Operation"].IsDocument || !intent["ApprovedIntentDigest"].IsString || !intent["DirectPeerBatch"].IsBoolean ||
                !intent["ConfigPath"].IsString || !intent["CatalogPath"].IsString || !intent["MusicRoot"].IsString)
                throw new IOException("Invalid native outbox intent.");
            var key = new NativeEditOutboxKey(identity["LibraryId"].AsGuid, identity["OriginInstanceId"].AsGuid, identity["OperationId"].AsGuid);
            var approval = new NativeApprovedOperation(NativeApplyJournalStorage.ReadIntent(intent["Operation"].AsDocument), intent["ApprovedIntentDigest"].AsString);
            if (!NativeApplyJournalStorage.ValidApproval(approval) || !NativeStageScopeMatches(approval.Intent, new(key.LibraryId, key.OriginInstanceId), key.OperationId) ||
                !row["StableEntityId"].IsGuid || approval.Intent.StableEntityId != row["StableEntityId"].AsGuid ||
                !row["ApprovedBaselineRevision"].IsInt64 || row["ApprovedBaselineRevision"].AsInt64 != (approval.Intent.ExpectedNativeRevision ?? 0) ||
                !row["BatchId"].IsGuid || !row["ReviewId"].IsGuid || !intent["ApprovalOperationId"].IsGuid || !intent["ReviewVersion"].IsInt64 || !state["Agreements"].IsArray)
                throw new IOException("Invalid native outbox approval.");
            var revision = state["AcceptedNativeRevision"].IsInt64 ? state["AcceptedNativeRevision"].AsInt64 : (long?)null;
            var readback = state["Readback"].IsDocument ? NativeApplyJournalStorage.ReadMutation(state["Readback"]) : null;
            if (state["State"].AsString switch
            {
                "Prepared" => revision is not null || readback is not null || state["Agreements"].AsArray.Count > 0,
                "Accepted" or "Deliverable" => revision != (approval.Intent.ExpectedNativeRevision ?? 0) + 1 || readback is null ||
                    NativeApplyJournalStorage.NativeEffectFailure(approval, new(approval.Intent.Key, approval.ApprovedIntentDigest, readback)) is not null,
                _ => true
            }) throw new IOException("Invalid native outbox outcome.");
            return new(key, row["BatchId"].AsGuid, row["ReviewId"].AsGuid, intent["ApprovalOperationId"].AsGuid, approval,
                new(intent["ConfigPath"].AsString, intent["CatalogPath"].AsString, intent["MusicRoot"].AsString), revision, readback,
                ReadOutboxImportMedia(intent[NativeImportMedia], approval.Intent));
        }
        catch (InvalidDataException exception) { throw new IOException("Unreadable native outbox state.", exception); }
    }

    /// <summary>Builds the scoped author operation identity in C4 field order.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities keeps delivery agreements outside the originating operation key.</remarks>
    private static BsonDocument NativeOutboxId(NativeEditOutboxKey key) => new()
    {
        ["LibraryId"] = key.LibraryId, ["OriginInstanceId"] = key.OriginInstanceId, ["OperationId"] = key.OperationId
    };

    private static bool ValidNativeDeliveryScope(Guid libraryId, Guid agreementId, Guid originInstanceId) =>
        libraryId != Guid.Empty && agreementId != Guid.Empty && originInstanceId != Guid.Empty;

    private static Outcome<T> InvalidNativeOutbox<T>(string code) => new Outcome<T>.Invalid([new(code)]);
}
