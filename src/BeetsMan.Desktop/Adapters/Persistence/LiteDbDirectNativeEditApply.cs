using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Native.Persistence;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string DirectNativeEditReceiptType = "DirectNativeMetadataEdit";

    /// <summary>Resolves the exact recipient catalog and existing approval before requesting any physical readback.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation rejects altered source frames, skipped positions and changed scoped owners.</remarks>
    internal Task<Outcome<DirectNativeEditAdmission>> ReadDirectNativeEditAdmissionAsync(DirectNativeEditFrame frame, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity authenticatedAuthor, CancellationToken token) => OnLaneAsync(() => TransactPeerAgreement(
        repository => ReadDirectNativeEditAdmission(repository, frame, local, authenticatedAuthor), token), token);

    /// <summary>Pins the transformed recipient intent and original authored proof in the same transaction.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories preserves original author identity even though native keys and digest are recipient-specific.</remarks>
    internal Task<Outcome<NativeApplyRecord>> PrepareDirectNativeEditAsync(DirectNativeEditFrame frame, NativeApprovedOperation approved,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity authenticatedAuthor, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<NativeApplyRecord>(repository =>
        {
            var checkedScope = ReadDirectNativeEditAdmission(repository, frame, local, authenticatedAuthor);
            if (checkedScope is not Outcome<DirectNativeEditAdmission>.Success { Value: var admission })
                return NativeBaselineFailure<DirectNativeEditAdmission, NativeApplyRecord>(checkedScope);
            if (admission.Journal is { } existing)
                return existing.Approval.ApprovedIntentDigest == approved.ApprovedIntentDigest ? new Outcome<NativeApplyRecord>.Success(existing) :
                    new Outcome<NativeApplyRecord>.Conflict("direct-native-edit-recipient-approval-changed", admission.Position);
            if (!MatchesDirectNativeRecipientIntent(frame, admission, approved.Intent))
                return new Outcome<NativeApplyRecord>.Conflict("direct-native-edit-recipient-approval-changed", admission.Position);

            var result = new NativeApplyJournalStorage(database).Prepare(approved, MatchesDesktopNativeApplyOwner);
            if (result.Failure != NativeJournalFailure.None)
                return NativeJournalOutcome(result);
            var scope = frame.Scope;
            database.GetCollection<BsonDocument>("pending_operations").Insert(new BsonDocument
            {
                ["_id"] = DirectNativeEditReceiptId(frame), ["LibraryId"] = scope.LibraryId, ["DirectAgreementId"] = scope.AgreementId,
                ["OriginInstanceId"] = scope.AuthorInstanceId, ["OperationId"] = frame.Delivery.Key.OperationId,
                ["CommandType"] = DirectNativeEditReceiptType, ["State"] = "Prepared", ["SourceFrameDigest"] = DirectNativeEditJson.Fingerprint(frame),
                ["OriginalApprovalDigest"] = frame.Delivery.Approval.ApprovedIntentDigest, ["RecipientApprovalDigest"] = approved.ApprovedIntentDigest,
                ["RecipientInstanceId"] = scope.RecipientInstanceId, ["SnapshotId"] = scope.BaselineSnapshotId, ["Position"] = frame.Delivery.Position,
                [NativeInboundRecoveryEnvelope.Column] = NativeInboundRecoveryEnvelope.Write(frame,
                    DirectNativeEditJson.Default.DirectNativeEditFrame, admission.Binding)
            });
            return NativeJournalOutcome(result);
        }, token), token);

    /// <summary>Commits the independent worker readback, native mapping, cursor and exact original receipt together.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation withholds acknowledgment until final authorized owning commit.</remarks>
    internal Task<Outcome<DirectNativeEditAck>> CommitDirectNativeEditAsync(DirectNativeEditFrame frame, NativeApplyVerification verification,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity authenticatedAuthor, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<DirectNativeEditAck>(repository =>
        {
            var checkedScope = ReadDirectNativeEditAdmission(repository, frame, local, authenticatedAuthor);
            if (checkedScope is not Outcome<DirectNativeEditAdmission>.Success { Value: var admission })
                return NativeBaselineFailure<DirectNativeEditAdmission, DirectNativeEditAck>(checkedScope);
            if (admission.Receipt is { } replay)
                return new Outcome<DirectNativeEditAck>.Success(replay);
            if (admission.Journal is not { State: NativeApplyState.Prepared } journal || verification.Operation != journal.Approval.Intent.Key ||
                verification.ApprovedIntentDigest != journal.Approval.ApprovedIntentDigest)
                return new Outcome<DirectNativeEditAck>.Conflict("direct-native-edit-approval-unavailable", admission.Position);

            var operations = database.GetCollection<BsonDocument>("pending_operations");
            var original = operations.FindById(DirectNativeEditReceiptId(frame));
            var checkpoint = DirectNativeEditCheckpoint(frame);
            var result = new NativeApplyJournalStorage(database).Commit(verification, checkpoint, (intent, _) =>
            {
                if (CommitDesktopNativeApplyEffects(intent, verification.Mutation, checkpoint) is { } failure)
                    return failure;
                if (frame.Delivery.ImportMedia is { } media &&
                    RecordNativeImportAudioGeneration(admission.Binding, intent, media, DirectImportAudio, frame.Delivery.Position) is { } mediaFailure)
                    return mediaFailure;
                original["State"] = "Accepted";
                original["AcceptedNativeRevision"] = (intent.ExpectedNativeRevision ?? 0) + 1;
                return operations.Update(original) ? null : "direct-native-edit-receipt-write-failed";
            });
            return result.Failure == NativeJournalFailure.None ? new Outcome<DirectNativeEditAck>.Success(DirectNativeEditOriginalAck(frame, original)) :
                NativeBaselineFailure<NativeApplyRecord, DirectNativeEditAck>(NativeJournalOutcome(result));
        }, token), token);

    /// <summary>Holds independently observed competing state on the approved recipient journal without advancing the author cursor.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation retains both exact variants for review after restart.</remarks>
    internal Task<Outcome<NativeApplyRecord>> HoldDirectNativeEditConflictAsync(DirectNativeEditFrame frame, NativeApplyConflict conflict,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity authenticatedAuthor, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<NativeApplyRecord>(repository =>
        {
            var checkedScope = ReadDirectNativeEditAdmission(repository, frame, local, authenticatedAuthor);
            if (checkedScope is not Outcome<DirectNativeEditAdmission>.Success { Value: var admission })
                return NativeBaselineFailure<DirectNativeEditAdmission, NativeApplyRecord>(checkedScope);
            if (admission.Journal is not { State: NativeApplyState.Prepared or NativeApplyState.Conflict } journal ||
                conflict.Operation != journal.Approval.Intent.Key || conflict.ApprovedIntentDigest != journal.Approval.ApprovedIntentDigest)
                return new Outcome<NativeApplyRecord>.Conflict("direct-native-edit-approval-unavailable", admission.Position);
            return NativeJournalOutcome(new NativeApplyJournalStorage(database).HoldConflict(conflict));
        }, token), token);

    /// <summary>Checks the current peer, admitted cursor and independent source/destination receipts for each inbound attempt.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract rejects replay under a different source digest, snapshot or operation position.</remarks>
    private Outcome<DirectNativeEditAdmission> ReadDirectNativeEditAdmission(DirectPeerAgreements repository, DirectNativeEditFrame frame,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity authenticatedAuthor)
    {
        if (!IsDirectNativeEditFrame(frame) || !DirectNativeEditDirection(frame.Scope, authenticatedAuthor, local))
            return new Outcome<DirectNativeEditAdmission>.Invalid([new("direct-native-edit-frame-invalid")]);
        var scope = frame.Scope;
        if (ResolveDirectNativeEditBinding(repository, scope, local, authenticatedAuthor) is not { } authority ||
            !TryDirectNativeEditCursor(scope, scope.AuthorInstanceId, authority.IsBaselineSource, out var position))
            return NativeEditDenied<DirectNativeEditAdmission>();

        var operations = database.GetCollection<BsonDocument>("pending_operations");
        var original = operations.FindById(DirectNativeEditReceiptId(frame));
        if (original is not null && (original["CommandType"].AsString != DirectNativeEditReceiptType ||
            original["SourceFrameDigest"].AsString != DirectNativeEditJson.Fingerprint(frame) || original["SnapshotId"].AsGuid != scope.BaselineSnapshotId ||
            original["RecipientInstanceId"].AsGuid != scope.RecipientInstanceId || original["Position"].AsInt64 != frame.Delivery.Position ||
            original["OriginalApprovalDigest"].AsString != frame.Delivery.Approval.ApprovedIntentDigest))
            return new Outcome<DirectNativeEditAdmission>.Conflict("direct-native-edit-source-replay-mismatch", position);
        if (original is null && operations.Find(Query.EQ("DirectAgreementId", scope.AgreementId)).Any(row =>
                row["CommandType"].AsString == DirectNativeEditReceiptType && row["LibraryId"].AsGuid == scope.LibraryId &&
                row["OriginInstanceId"].AsGuid == scope.AuthorInstanceId && row["RecipientInstanceId"].AsGuid == scope.RecipientInstanceId &&
                row["SnapshotId"].AsGuid == scope.BaselineSnapshotId && row["Position"].AsInt64 == frame.Delivery.Position))
            return new Outcome<DirectNativeEditAdmission>.Conflict("direct-native-edit-position-reserved", position);

        var reread = new NativeApplyJournalStorage(database).Read(DirectNativeEditRecipientKey(frame));
        if (reread.Failure != NativeJournalFailure.None)
            return NativeBaselineFailure<NativeApplyRecord?, DirectNativeEditAdmission>(NativeJournalOutcome(reread));
        var journal = reread.Value;
        if ((journal is null) != (original is null) || journal is not null &&
            (original!["RecipientApprovalDigest"].AsString != journal.Approval.ApprovedIntentDigest || journal.Approval.Intent.LocalCatalogId != authority.Binding.LocalCatalogId))
            return new Outcome<DirectNativeEditAdmission>.Conflict("direct-native-edit-existing-operation-mismatch", position);

        if (journal is { State: NativeApplyState.Prepared } &&
            !NativeInboundRecoveryEnvelope.CanReadPrepared(original![NativeInboundRecoveryEnvelope.Column], authority.Binding))
            return new Outcome<DirectNativeEditAdmission>.Conflict("direct-native-edit-inbound-recovery-owner-changed", position);

        if (journal is { State: NativeApplyState.Applied or NativeApplyState.Resolved })
        {
            if (position < frame.Delivery.Position || ReadDirectNativeEditAcceptedReceipt(scope, authority.Binding.LocalCatalogId,
                    frame.Delivery.Position) is not Outcome<DirectNativeEditAck?>.Success { Value: { } accepted })
                return new Outcome<DirectNativeEditAdmission>.Conflict("direct-native-edit-existing-receipt-mismatch", position);
            return new Outcome<DirectNativeEditAdmission>.Success(new(authority.Binding, position, null, null, null, journal, accepted));
        }
        if (journal is { State: NativeApplyState.Superseded })
            return new Outcome<DirectNativeEditAdmission>.Conflict("direct-native-edit-source-operation-superseded", position);
        if (position != frame.Delivery.Position - 1)
            return new Outcome<DirectNativeEditAdmission>.Conflict("direct-native-edit-position-changed", position);

        var intent = frame.Delivery.Approval.Intent;
        var owner = ReadDirectNativeEditMapping(authority.Binding, intent.TargetKind, intent.StableEntityId);
        var before = ReadDirectNativeEditMapping(authority.Binding, NativeEntityKind.Album, frame.BeforeAlbumContextId);
        var after = ReadDirectNativeEditMapping(authority.Binding, NativeEntityKind.Album, frame.AcceptedAlbumContextId);
        if (journal is not null)
            return new Outcome<DirectNativeEditAdmission>.Success(new(authority.Binding, position, owner, before, after, journal, null));
        if ((intent.Before is null) != (owner is null) || (frame.BeforeAlbumContextId is null) != (before is null) ||
            (frame.AcceptedAlbumContextId is null) != (after is null))
            return new Outcome<DirectNativeEditAdmission>.Conflict("direct-native-edit-target-mapping-unavailable", position);
        return new Outcome<DirectNativeEditAdmission>.Success(new(authority.Binding, position, owner, before, after, null, null));
    }

    /// <summary>Checks exact metadata-only author proof without treating an author-local key as a recipient's identity.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract authenticates the complete immutable approved author effect and rejects file-side changes.</remarks>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-organize-remove admits the same scoped catalog-only path proof used by Registered delivery.</remarks>
    private static bool IsDirectNativeEditFrame(DirectNativeEditFrame frame)
    {
        if (frame is null || frame.Scope is not { } scope || !scope.IsValid() || frame.Delivery is not { Key: { } key, Approval: { } approval,
                Readback: { } readback, Position: > 0, AcknowledgedNativeRevision: null } delivery ||
            delivery.RecipientInstanceId != scope.RecipientInstanceId || delivery.AgreementId != scope.AgreementId ||
            key.LibraryId != scope.LibraryId || key.OriginInstanceId != scope.AuthorInstanceId || key.OperationId == Guid.Empty ||
            approval.Intent is not { Key: { } operation } intent || !RegisteredNativePathTransfer.IsAuthorIntent(intent) ||
            operation.LibraryId != key.LibraryId || operation.OriginInstanceId != key.OriginInstanceId || operation.OperationId != key.OperationId ||
            delivery.ImportMedia is { } media && !media.Matches(intent) ||
            !NativeApplyJournalStorage.ValidApproval(approval) || delivery.AcceptedNativeRevision != (intent.ExpectedNativeRevision ?? 0) + 1 ||
            frame.BeforeAlbumContextId == Guid.Empty || frame.AcceptedAlbumContextId == Guid.Empty ||
            (intent.Before?.AlbumNativeKey is null) != (frame.BeforeAlbumContextId is null) || (readback.Record?.AlbumNativeKey is null) != (frame.AcceptedAlbumContextId is null))
            return false;
        return NativeApplyJournalStorage.NativeEffectFailure(approval, new(operation, approval.ApprovedIntentDigest, readback)) is null;
    }

    /// <summary>Fences recipient-specific native identity against current scoped mappings when pinning approval.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract preserves the original operation and separately mapped Item and Album.</remarks>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-organize-remove preserves the source approval digest and the same receiving-side media guard.</remarks>
    private static bool MatchesDirectNativeRecipientIntent(DirectNativeEditFrame frame, DirectNativeEditAdmission admission, NativeApplyIntent proposed) =>
        proposed.Key == DirectNativeEditRecipientKey(frame) && proposed.LocalCatalogId == admission.Binding.LocalCatalogId &&
        proposed.TargetKind == frame.Delivery.Approval.Intent.TargetKind && proposed.StableEntityId == frame.Delivery.Approval.Intent.StableEntityId &&
        RegisteredNativePathTransfer.MatchesDestination(frame.Delivery.Approval, proposed) &&
        proposed.ExpectedNativeRevision == admission.Target?.LastObservedRevision && proposed.Before?.NativeKey == admission.Target?.NativeKey &&
        proposed.Before?.AlbumNativeKey == admission.BeforeAlbum?.NativeKey &&
        (proposed.Accepted is not { } accepted || accepted.NativeKey == (admission.Target?.NativeKey ?? 0) &&
            accepted.AlbumNativeKey == admission.AcceptedAlbum?.NativeKey) &&
        NativeMetadataReplicaValues.SameEditableValues(frame.Delivery.Approval.Intent.Before, proposed.Before) &&
        NativeMetadataReplicaValues.SameEditableValues(frame.Delivery.Readback.Record, proposed.Accepted);

    /// <summary>Reads a stable native key only within the exact recipient catalog binding.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories refuses fallback resolution across library, catalog and entity kind.</remarks>
    private NativeEntityKey? ReadDirectNativeEditMapping(NativeLibraryBinding binding, NativeEntityKind kind, Guid? stable)
    {
        var row = stable is { } id ? database.GetCollection<BsonDocument>(NativeEntityKeys).FindById(NativeEntityKeyId(binding.LibraryId, kind, id)) : null;
        return row is not null && ReadNativeKey(row) is { } mapping && mapping.LocalCatalogId == binding.LocalCatalogId ? mapping : null;
    }

    private static NativeReplicaOperationKey DirectNativeEditRecipientKey(DirectNativeEditFrame frame) =>
        new(frame.Scope.LibraryId, frame.Scope.AgreementId, frame.Scope.AuthorInstanceId, frame.Delivery.Key.OperationId);

    private static string DirectNativeEditReceiptId(DirectNativeEditFrame frame) =>
        PlaylistOperationKey(new(frame.Scope.AuthorInstanceId, frame.Delivery.Key.OperationId), frame.Scope.AgreementId);

    private static NativeApplyCheckpoint DirectNativeEditCheckpoint(DirectNativeEditFrame frame) => new(NativeApplyRoute.DirectPeer,
        frame.Scope.RecipientInstanceId, frame.Scope.BaselineSnapshotId, frame.Delivery.Position - 1, frame.Delivery.Position);

    private static DirectNativeEditAck DirectNativeEditOriginalAck(DirectNativeEditFrame frame, BsonDocument receipt) => new(frame.Scope,
        new(frame.Delivery.Key, frame.Scope.AgreementId, frame.Scope.RecipientInstanceId, frame.Delivery.Position,
            receipt["OriginalApprovalDigest"].AsString, receipt["AcceptedNativeRevision"].AsInt64));
}

/// <summary>Describes the exact receiving native owner and any already-durable local apply state.</summary>
/// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract derives local native and Album identities from the currently admitted catalog.</remarks>
internal sealed record DirectNativeEditAdmission(NativeLibraryBinding Binding, long Position, NativeEntityKey? Target,
    NativeEntityKey? BeforeAlbum, NativeEntityKey? AcceptedAlbum, NativeApplyRecord? Journal, DirectNativeEditAck? Receipt);
