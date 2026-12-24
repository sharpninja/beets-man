using BeetsMan.Host.Contracts.V1;
using BeetsMan.Native.Persistence;

namespace BeetsMan.Desktop.Adapters.Host;

/// <summary>Checks the complete narrow native metadata response before its authenticated result enters the local owner.</summary>
/// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract independently verifies ordered scope, original approval and attributed Host readback.</remarks>
internal static class RegisteredNativeEditWire
{
    /// <summary>Checks the exact original outbox acknowledgment for the authored position.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation prevents an unrelated successful operation from clearing useful outbox work.</remarks>
    internal static bool IsAuthorReceipt(SubmitRegisteredNativeEdit submitted, Guid origin, RegisteredNativeEditReceipt? receipt) =>
        submitted is { Access.Enrollment: { } scope, Edit: { Approval.Intent.Key: { } key } author } &&
        receipt is { HostNativeRevision: > 0 } && receipt.LibraryId == scope.LibraryId && receipt.AgreementId == scope.AgreementId &&
        receipt.OriginInstanceId == origin && receipt.OperationId == key.OperationId && key.OriginInstanceId == origin &&
        receipt.AuthorPosition == author.Position && receipt.HostPosition > submitted.Access.StartingCheckpoint &&
        receipt.OriginalApprovalDigest == author.Approval.ApprovedIntentDigest;

    /// <summary>Verifies exact original author conflict provenance before publishing any remote observed values.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract binds held evidence to its own approval and requested baseline.</remarks>
    internal static bool IsConflictReadback(ReadRegisteredNativeEditConflict query, Guid origin, RegisteredNativeEditConflictReadback result)
    {
        var scope = query.Access.Enrollment;
        return result.Operation == new NativeReplicaOperationKey(scope.LibraryId, scope.AgreementId, origin, query.OperationId) &&
            result.SnapshotId == query.Access.SnapshotId && result.Position == query.Position &&
            string.Equals(result.OriginalApprovalDigest, query.OriginalApprovalDigest, StringComparison.Ordinal) &&
            (result.Conflict is null || result.Conflict is { ObservedNative: { } observation } conflict && conflict.Position == query.Position &&
                conflict.ConflictId != Guid.Empty && conflict.StableEntityId != Guid.Empty && observation.Kind == conflict.EntityKind &&
                conflict.EntityKind is NativeEntityKind.Item or NativeEntityKind.Album &&
                NativeReplicaEnrollmentProtocol.IsScopeDigest(conflict.OwningApprovalDigest) &&
                string.Equals(conflict.OriginalApprovalDigest, query.OriginalApprovalDigest, StringComparison.Ordinal));
    }

    /// <summary>Validates one exact Host position, permitting either a single verified change or an empty window.</summary>
    /// <remarks>2026-12-05: FR-RECORDS-001#ac-replicate forbids feed gaps, mixed effects, and pages for another snapshot or recipient.</remarks>
    internal static bool IsPage(RegisteredNativeEditAccess access, Guid recipient, long position, RegisteredNativeEditPage? page)
    {
        var scope = access.Enrollment;
        if (page is null || page.LibraryId != scope.LibraryId || page.AgreementId != scope.AgreementId || page.SnapshotId != access.SnapshotId ||
            page.RecipientInstanceId != recipient || page.AfterPosition != position || position < access.StartingCheckpoint ||
            page.HeadPosition < page.ThroughPosition || page.ThroughPosition < position)
            return false;
        var effects = (page.Native is null ? 0 : 1) + (page.Ordinary is null ? 0 : 1) + (page.Rating is null ? 0 : 1) +
            (page.Listener is null ? 0 : 1) + (page.Playlist is null ? 0 : 1) + (page.RatingResolution is null ? 0 : 1) +
            (page.PlaylistRecipientSettlement is null ? 0 : 1) + (page.MetadataSettlement is null ? 0 : 1);
        if (page.HeadPosition == position)
            return page.ThroughPosition == position && effects == 0;
        if (position == long.MaxValue || page.ThroughPosition != position + 1 || effects != 1)
            return false;
        if (page.MetadataSettlement is { } metadata)
            return RegisteredNativeMetadataSettlementProtocol.IsPublication(metadata, page.LibraryId, page.ThroughPosition) &&
                (metadata.Proof == RegisteredNativeMetadataSettlementProof.Observed || metadata is { HostApproval: { } approval, HostReadback: { } verified } &&
                    NativeApplyJournalStorage.NativeEffectFailure(approval, new(approval.Intent.Key, approval.ApprovedIntentDigest, verified)) is null);
        if (page.PlaylistRecipientSettlement is { } playlistRecipient)
            return RegisteredNativePlaylistRecipientJson.IsPublication(playlistRecipient, page.LibraryId, page.ThroughPosition);
        if (page.Playlist is { } playlist)
            return RegisteredNativePlaylistProtocol.IsPublication(playlist) &&
                playlist.Receipt.Operation.LibraryId == page.LibraryId && playlist.Receipt.HostPosition == page.ThroughPosition;
        if (page.Listener is { Delivery: { } delivery, Receipt: { Record: { } record } original, Effect: { } effect })
            return RegisteredNativeListenerJson.IsReceipt(delivery, original) && record.LibraryId == page.LibraryId &&
                record.FeedRevision == page.ThroughPosition && record.RecordRevision == page.ThroughPosition && effect.RecordId == record.RecordId &&
                ((delivery.Intent, effect) switch
                {
                    (LibraryRecordIntent.Favorite f, { Kind: CatalogEntityKind.Favorite, Operation: CatalogEntityOperation.Upsert, Entity: ReplicaFavorite favorite }) =>
                        f.IsFavorite && favorite.TrackId == f.TrackId,
                    (LibraryRecordIntent.Favorite { IsFavorite: false }, { Kind: CatalogEntityKind.Favorite, Operation: CatalogEntityOperation.Delete, Entity: null }) => true,
                    (LibraryRecordIntent.Play p, { Kind: CatalogEntityKind.Play, Operation: CatalogEntityOperation.Upsert, Entity: ReplicaPlay play }) =>
                        p.TrackId == play.TrackId && p.PlayedAtUtc == play.PlayedAtUtc,
                    _ => false
                });
        if (page.Listener is not null)
            return false;
        if (page.Rating is { Receipt: { } receipt, Author: { } author } rating)
            return NativeRatingDeliveryProtocol.IsReceipt(author, receipt) &&
                receipt.Operation.LibraryId == page.LibraryId && receipt.HostPosition == page.ThroughPosition &&
                (rating.HostBefore is null || rating.HostBefore.IsValid() && rating.HostBefore.AcceptedTrackRevision < receipt.Accepted.AcceptedTrackRevision);
        if (page.RatingResolution is { } resolution)
            return RegisteredNativeRatingConflictJson.IsPublication(resolution, page.LibraryId, page.ThroughPosition);
        return page.Rating is null && (page.Ordinary is { } ordinary ?
            CatalogFeedProtocol.IsValid(new CatalogFeedPage(page.LibraryId, recipient, position, page.ThroughPosition, page.HeadPosition, [ordinary])) :
            IsPublication(page.LibraryId, page.ThroughPosition, page.Native));
    }

    /// <summary>Verifies the original Desktop approval and Host proof describe the same stable metadata-only effect.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation never trusts a receipt by native numeric ID or editable values alone.</remarks>
    private static bool IsPublication(Guid library, long position, RegisteredNativeEditPublication? publication)
    {
        if (publication is not { Receipt: { HostNativeRevision: > 0, AuthorPosition: > 0 } receipt,
                Author: { Version: 1, Approval: { Intent: { Key: { } originalKey } original } authorApproval,
                    Readback: { } authorReadback } author,
                HostApproval: { Intent: { Key: { } hostKey } destination } hostApproval,
                HostReadback: { } hostReadback } ||
            !RegisteredNativePathTransfer.MatchesDestination(authorApproval, destination) ||
            !NativeApplyJournalStorage.ValidApproval(authorApproval) || !NativeApplyJournalStorage.ValidApproval(hostApproval) ||
            author.ImportMedia is { } media && !media.Matches(original) ||
            receipt.LibraryId != library || receipt.HostPosition != position || receipt.AuthorPosition != author.Position ||
            receipt.OriginalApprovalDigest != authorApproval.ApprovedIntentDigest || receipt.HostNativeRevision != (destination.ExpectedNativeRevision ?? 0) + 1 ||
            author.AcceptedNativeRevision != (original.ExpectedNativeRevision ?? 0) + 1 ||
            hostKey != new NativeReplicaOperationKey(library, receipt.AgreementId, receipt.OriginInstanceId, receipt.OperationId) ||
            destination.LocalCatalogId != library || originalKey.LibraryId != library || originalKey.OriginInstanceId != hostKey.OriginInstanceId ||
            originalKey.OperationId != hostKey.OperationId || original.TargetKind != destination.TargetKind || original.StableEntityId != destination.StableEntityId ||
            author.BeforeAlbumContextId == Guid.Empty || author.AcceptedAlbumContextId == Guid.Empty ||
            (author.BeforeAlbumContextId is null) != (original.Before?.AlbumNativeKey is null) ||
            (author.AcceptedAlbumContextId is null) != (authorReadback.Record?.AlbumNativeKey is null) ||
            (author.BeforeAlbumContextId is null) != (destination.Before?.AlbumNativeKey is null) ||
            (author.AcceptedAlbumContextId is null) != (hostReadback.Record?.AlbumNativeKey is null))
            return false;

        return NativeApplyJournalStorage.NativeEffectFailure(authorApproval, new(originalKey, authorApproval.ApprovedIntentDigest, authorReadback)) is null &&
            NativeApplyJournalStorage.NativeEffectFailure(hostApproval, new(hostKey, hostApproval.ApprovedIntentDigest, hostReadback)) is null &&
            SameEditableNativeValues(original.Before, destination.Before) && SameEditableNativeValues(authorReadback.Record, hostReadback.Record);
    }

    /// <summary>Checks complete editable metadata while excluding mapped physical keys and stock-owned timestamps.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract refuses substitutions in editable fields while permitting independently assigned native identity.</remarks>
    internal static bool SameEditableNativeValues(NativeEntityRecord? first, NativeEntityRecord? second) =>
        NativeMetadataReplicaValues.SameEditableValues(first, second);
}
