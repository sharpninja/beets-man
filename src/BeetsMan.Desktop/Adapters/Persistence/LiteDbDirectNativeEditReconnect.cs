using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Native.Persistence;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Enumerates possible metadata polls from the active signed peers with a durable admitted baseline.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment restores only exact verified endpoint pairs after restart.</remarks>
    internal Task<Outcome<IReadOnlyList<DirectNativeEditPeerWork>>> ReadPendingDirectNativeEditScopesAsync(DirectPeerPublicIdentity local,
        CancellationToken token) => OnLaneAsync(() => TransactPeerAgreement<IReadOnlyList<DirectNativeEditPeerWork>>(repository =>
    {
        var pending = new List<DirectNativeEditPeerWork>();
        foreach (var state in repository.List())
        {
            token.ThrowIfCancellationRequested();
            if (NativeApprovedPeer(state, local) is not { } peer)
                continue;
            var active = ReadDirectNativeEditWork(repository, state, local, peer);
            if (active is not Outcome<DirectNativeEditPeerWork?>.Success { Value: var work })
                return NativeBaselineFailure<DirectNativeEditPeerWork?, IReadOnlyList<DirectNativeEditPeerWork>>(active);
            if (work is not null)
                pending.Add(work);
        }
        return new Outcome<IReadOnlyList<DirectNativeEditPeerWork>>.Success(pending);
    }, token), token);

    /// <summary>Restores durable progress and an actual last accepted acknowledgment before requesting the next position.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation retransmits a lost acknowledgment without rereading or mutating the native owner.</remarks>
    internal Task<Outcome<DirectNativeEditReceiveProgress>> ReadDirectNativeEditInboundProgressAsync(DirectNativeEditScope scope,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity authenticatedAuthor, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<DirectNativeEditReceiveProgress>(repository =>
    {
        if (!DirectNativeEditDirection(scope, authenticatedAuthor, local) ||
            ResolveDirectNativeEditBinding(repository, scope, local, authenticatedAuthor) is not { } authority)
            return NativeEditDenied<DirectNativeEditReceiveProgress>();
        return ReadDirectNativeEditProgress(scope, authority);
    }, token), token);

    /// <summary>Replays an exact earlier accepted position only while the same author and baseline are still current.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume and ac-durable-reconciliation forbid synthetic acknowledgments for inherited baseline positions.</remarks>
    internal Task<Outcome<DirectNativeEditAck?>> ReadDirectNativeEditInboundAcknowledgmentAsync(DirectNativeEditScope scope, long position,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity authenticatedAuthor, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<DirectNativeEditAck?>(repository =>
    {
        if (position <= 0 || !DirectNativeEditDirection(scope, authenticatedAuthor, local) ||
            ResolveDirectNativeEditBinding(repository, scope, local, authenticatedAuthor) is not { } authority ||
            !TryDirectNativeEditCursor(scope, scope.AuthorInstanceId, authority.IsBaselineSource, out var through) ||
            !TryDirectNativeEditStartingPosition(scope, authority, out var starting) || through < starting)
            return NativeEditDenied<DirectNativeEditAck?>();
        if (position <= starting || position > through)
            return new Outcome<DirectNativeEditAck?>.Success(null);
        var superseded = ReadDirectNativeSupersession(scope, authority.Binding.LocalCatalogId, position);
        if (superseded is not Outcome<DirectNativeSupersession?>.Success status)
            return NativeBaselineFailure<DirectNativeSupersession?, DirectNativeEditAck?>(superseded);
        return status.Value is null ? ReadDirectNativeEditAcceptedReceipt(scope, authority.Binding.LocalCatalogId, position)
            : new Outcome<DirectNativeEditAck?>.Success(null);
    }, token), token);

    /// <summary>Resolves the one proven baseline of the current pair without choosing among ambiguous receipts.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract enumerates only the established current scope and pinned cursor.</remarks>
    private Outcome<DirectNativeEditPeerWork?> ReadDirectNativeEditWork(DirectPeerAgreements repository, DirectPeerAgreementState state,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity peer)
    {
        var agreement = state.Transcript.ProposalId;
        var isSource = state.Transcript.Terms.BaselineSourceId == local.InstanceId;
        var localCursor = database.GetCollection<BsonDocument>("direct_peer_checkpoints").FindById($"{agreement:N}:{peer.InstanceId:N}");
        var pinnedSnapshot = localCursor is not null && localCursor["ActiveSnapshotId"].IsGuid ? localCursor["ActiveSnapshotId"].AsGuid : (Guid?)null;
        var admissions = database.GetCollection<BsonDocument>("direct_peer_admissions");
        var candidates = new List<(DirectNativeEditScope Scope, DirectNativeEditAuthority Authority)>();
        foreach (var row in admissions.Find(Query.EQ("ProposalId", agreement)))
        {
            if (row["RequestKind"].AsString != (isSource ? DirectNativeSourceReceiptCommand : DirectNativeAdmissionCommand) || !row["Result"].IsDocument)
                continue;
            var snapshot = row["Result"].AsDocument[isSource ? "SnapshotId" : "JobId"];
            if (!snapshot.IsGuid || pinnedSnapshot is { } selected && selected != snapshot.AsGuid)
                continue;
            var scope = new DirectNativeEditScope(state.Transcript.Terms.LibraryId, agreement, snapshot.AsGuid, peer.InstanceId,
                local.InstanceId, state.Revision, state.TermsDigest);
            if (scope.IsValid() && ResolveDirectNativeEditBinding(repository, scope, local, peer) is { } authority)
                candidates.Add((scope, authority));
        }
        if (candidates.Count == 0)
            return new Outcome<DirectNativeEditPeerWork?>.Success(null);
        if (candidates.Count != 1)
            return new Outcome<DirectNativeEditPeerWork?>.Conflict("direct-native-edit-baseline-ambiguous", null);
        var (inbound, allowed) = candidates[0];
        var restore = ReadDirectNativeEditProgress(inbound, allowed);
        if (restore is not Outcome<DirectNativeEditReceiveProgress>.Success { Value: var receive })
            return NativeBaselineFailure<DirectNativeEditReceiveProgress, DirectNativeEditPeerWork?>(restore);
        var outbound = inbound with { AuthorInstanceId = local.InstanceId, RecipientInstanceId = peer.InstanceId };
        return new Outcome<DirectNativeEditPeerWork?>.Success(new(peer, inbound, outbound, receive.StartingPosition, receive.ThroughPosition));
    }

    /// <summary>Reads the immutable baseline starting position independently of the mutable incoming cursor.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume does not manufacture a receipt for already inherited metadata.</remarks>
    private bool TryDirectNativeEditStartingPosition(DirectNativeEditScope scope, DirectNativeEditAuthority authority, out long starting)
    {
        starting = 0;
        if (authority.IsBaselineSource)
            return true;
        var key = PlaylistOperationKey(new(scope.RecipientInstanceId, scope.BaselineSnapshotId), scope.AgreementId);
        var baseline = database.GetCollection<BsonDocument>("pending_operations").FindById(key);
        if (baseline is null || baseline["CommandType"].AsString != DirectNativeBaselineCommand || baseline["State"].AsString != "Accepted" ||
            baseline["LibraryId"].AsGuid != scope.LibraryId || baseline["OriginInstanceId"].AsGuid != scope.RecipientInstanceId ||
            baseline["OperationId"].AsGuid != scope.BaselineSnapshotId || !baseline["NativeBaselineReceipt"].IsDocument)
            return false;
        var receipt = baseline["NativeBaselineReceipt"].AsDocument;
        if (receipt["LocalCatalogId"].AsGuid != authority.Binding.LocalCatalogId || receipt["ProfileId"].AsGuid != authority.Binding.ProfileId ||
            !receipt["StartingCheckpoint"].IsInt64 || receipt["StartingCheckpoint"].AsInt64 < 0)
            return false;
        starting = receipt["StartingCheckpoint"].AsInt64;
        return true;
    }

    /// <summary>Returns the committed receive state and an exact acknowledgment only for a genuinely applied operation.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation makes reconnect receipt replay independent of native worker calls.</remarks>
    private Outcome<DirectNativeEditReceiveProgress> ReadDirectNativeEditProgress(DirectNativeEditScope scope, DirectNativeEditAuthority authority)
    {
        if (!TryDirectNativeEditCursor(scope, scope.AuthorInstanceId, authority.IsBaselineSource, out var through) ||
            !TryDirectNativeEditStartingPosition(scope, authority, out var starting) || through < starting)
            return NativeEditDenied<DirectNativeEditReceiveProgress>();
        if (through == starting)
            return new Outcome<DirectNativeEditReceiveProgress>.Success(new(scope, starting, through, null));
        var superseded = ReadDirectNativeSupersession(scope, authority.Binding.LocalCatalogId, through);
        if (superseded is not Outcome<DirectNativeSupersession?>.Success status)
            return NativeBaselineFailure<DirectNativeSupersession?, DirectNativeEditReceiveProgress>(superseded);
        if (status.Value is { } proof)
            return new Outcome<DirectNativeEditReceiveProgress>.Success(new(scope, starting, through, null, proof));
        var replay = ReadDirectNativeEditAcceptedReceipt(scope, authority.Binding.LocalCatalogId, through);
        return replay switch
        {
            Outcome<DirectNativeEditAck?>.Success { Value: { } accepted } => new Outcome<DirectNativeEditReceiveProgress>.Success(new(scope, starting, through, accepted)),
            Outcome<DirectNativeEditAck?>.Success => new Outcome<DirectNativeEditReceiveProgress>.DependencyFailure("direct-native-edit-accepted-receipt-unavailable", false),
            _ => NativeBaselineFailure<DirectNativeEditAck?, DirectNativeEditReceiveProgress>(replay)
        };
    }

    /// <summary>Reconstructs the exact author acknowledgment from both the retained original proof and the applied journal.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories prevents an unrelated, partial or missing receipt from acknowledging progress.</remarks>
    private Outcome<DirectNativeEditAck?> ReadDirectNativeEditAcceptedReceipt(DirectNativeEditScope scope, Guid localCatalogId, long position)
    {
        var selected = database.GetCollection<BsonDocument>("pending_operations").Find(Query.EQ("DirectAgreementId", scope.AgreementId)).Where(row =>
            row["CommandType"].AsString == DirectNativeEditReceiptType && row["LibraryId"].AsGuid == scope.LibraryId &&
            row["OriginInstanceId"].AsGuid == scope.AuthorInstanceId && row["Position"].IsInt64 && row["Position"].AsInt64 == position &&
            row["RecipientInstanceId"].AsGuid == scope.RecipientInstanceId && row["SnapshotId"].AsGuid == scope.BaselineSnapshotId).Take(2).ToArray();
        if (selected.Length != 1 || selected[0]["State"].AsString != "Accepted" || !selected[0]["OperationId"].IsGuid ||
            selected[0]["OperationId"].AsGuid == Guid.Empty || !selected[0]["OriginalApprovalDigest"].IsString || !IsNativeDigest(selected[0]["OriginalApprovalDigest"].AsString) ||
            !selected[0]["SourceFrameDigest"].IsString || !IsNativeDigest(selected[0]["SourceFrameDigest"].AsString) ||
            !selected[0]["AcceptedNativeRevision"].IsInt64 || selected[0]["AcceptedNativeRevision"].AsInt64 <= 0)
            return new Outcome<DirectNativeEditAck?>.DependencyFailure("direct-native-edit-accepted-receipt-unavailable", false);
        var receipt = selected[0];
        var key = new NativeReplicaOperationKey(scope.LibraryId, scope.AgreementId, scope.AuthorInstanceId, receipt["OperationId"].AsGuid);
        var storage = new NativeApplyJournalStorage(database);
        var journal = storage.Read(key);
        var checkpoint = new NativeApplyCheckpoint(NativeApplyRoute.DirectPeer, scope.RecipientInstanceId, scope.BaselineSnapshotId, position - 1, position);
        if (journal.Failure != NativeJournalFailure.None || journal.Value is not { } original ||
            !string.Equals(original.Approval.ApprovedIntentDigest, receipt["RecipientApprovalDigest"].AsString, StringComparison.Ordinal) ||
            original.Approval.Intent.LocalCatalogId != localCatalogId ||
            ReadAppliedDirectNativeEdit(storage, original) is not { } applied || applied.Checkpoint != checkpoint ||
            (applied.Approval.Intent.ExpectedNativeRevision ?? 0) + 1 != receipt["AcceptedNativeRevision"].AsInt64)
            return new Outcome<DirectNativeEditAck?>.DependencyFailure("direct-native-edit-accepted-receipt-mismatch", false);
        return new Outcome<DirectNativeEditAck?>.Success(new(scope, new(new(scope.LibraryId, scope.AuthorInstanceId, key.OperationId), scope.AgreementId,
            scope.RecipientInstanceId, position, receipt["OriginalApprovalDigest"].AsString, receipt["AcceptedNativeRevision"].AsInt64)));
    }

    private static NativeApplyRecord? ReadAppliedDirectNativeEdit(NativeApplyJournalStorage storage, NativeApplyRecord original)
    {
        if (original.State == NativeApplyState.Applied)
            return original;
        if (original is not { State: NativeApplyState.Resolved, ResolutionOperation: { } key })
            return null;
        var local = storage.Read(key);
        return local.Failure == NativeJournalFailure.None && local.Value is { } resolved &&
            NativeApplyJournalStorage.IsDirectMetadataResolution(original, resolved) ? resolved : null;
    }

    private Outcome<DirectNativeSupersession?> ReadDirectNativeSupersession(DirectNativeEditScope scope, Guid catalog, long position)
    {
        var rows = PendingRecords();
        var receipts = rows.Find(Query.EQ("DirectAgreementId", scope.AgreementId)).Where(row => row["CommandType"].AsString == DirectNativeEditReceiptType &&
            row["State"].AsString == "Superseded" && row["SnapshotId"].AsGuid == scope.BaselineSnapshotId && row["Position"].AsInt64 == position &&
            row["OriginInstanceId"].AsGuid == scope.AuthorInstanceId && row["RecipientInstanceId"].AsGuid == scope.RecipientInstanceId).Take(2).ToArray();
        if (receipts.Length == 0)
            return new Outcome<DirectNativeSupersession?>.Success(null);
        if (receipts.Length != 1 || !MatchesDirectNativeConflictReceipt(receipts[0], scope) || !receipts[0]["SupersessionConflictId"].IsGuid)
            return DirectNativeResolutionChanged<DirectNativeSupersession?>();
        var original = new NativeReplicaOperationKey(scope.LibraryId, scope.AgreementId, scope.AuthorInstanceId, receipts[0]["OperationId"].AsGuid);
        var journal = new NativeApplyJournalStorage(database).Read(original);
        if (journal.Failure != NativeJournalFailure.None || journal.Value is not { State: NativeApplyState.Superseded,
                Conflict: { } held, ResolutionOperation: { } resolution } record || record.Approval.Intent.LocalCatalogId != catalog ||
            !string.Equals(record.Approval.ApprovedIntentDigest, receipts[0]["RecipientApprovalDigest"].AsString, StringComparison.Ordinal) ||
            held.ConflictId != receipts[0]["SupersessionConflictId"].AsGuid)
            return DirectNativeResolutionChanged<DirectNativeSupersession?>();
        var row = rows.FindById(DirectNativeLocalResolutionKey(scope, held.ConflictId));
        return row is not null && TryReadDirectNativeLocalOffer(row, scope, out var offer) && offer.Expected.IncomingOperationId == original.OperationId &&
            offer.Expected.IncomingPosition == position && offer.Expected.LocalCatalogId == catalog &&
            string.Equals(offer.Expected.AuthoredFrameDigest, receipts[0]["SourceFrameDigest"].AsString, StringComparison.Ordinal) &&
            TryReadDirectNativeLocalResult(row, offer, out var result) && result.Status == DirectNativeLocalResolutionStatus.Superseded &&
            result.AuthorVerification?.Operation == resolution ? new Outcome<DirectNativeSupersession?>.Success(DirectNativeKeepLocalEvidence.Confirmation(result))
            : DirectNativeResolutionChanged<DirectNativeSupersession?>();
    }
}
