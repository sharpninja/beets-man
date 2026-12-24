using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Native.Persistence;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Describes a pinned Keep Peer operation or its already verified recipient receipt.</summary>
internal sealed record DirectNativeKeepPeerAdmission(NativeLibraryBinding Binding, NativeApprovedOperation? Approval,
    DirectNativeMetadataResolutionReceipt? Receipt = null);

public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Admits explicit Keep Peer and retains its deterministic local operation before a worker can change the catalog.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation reuses the conflict identity across retries and restart.</remarks>
    internal Task<Outcome<DirectNativeKeepPeerAdmission>> PrepareDirectNativeKeepPeerAsync(KeepDirectNativePeerMetadata command,
        Guid localInstanceId, CancellationToken token) => OnLaneAsync(() => TransactPeerAgreement<DirectNativeKeepPeerAdmission>(repository =>
        PrepareDirectNativeKeepPeer(repository, command, localInstanceId, token), token), token);

    /// <summary>Atomically finalizes the verified new local operation, original conflict, scoped mapping, author cursor and acknowledgment.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation preserves original author proof separately from the resolution worker marker.</remarks>
    internal Task<Outcome<DirectNativeMetadataResolutionReceipt>> CommitDirectNativeKeepPeerAsync(KeepDirectNativePeerMetadata command,
        Guid localInstanceId, NativeApplyVerification verified, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<DirectNativeMetadataResolutionReceipt>(repository =>
        {
            var checkedState = PrepareDirectNativeKeepPeer(repository, command, localInstanceId, token);
            if (checkedState is not Outcome<DirectNativeKeepPeerAdmission>.Success { Value: var admitted })
                return NativeBaselineFailure<DirectNativeKeepPeerAdmission, DirectNativeMetadataResolutionReceipt>(checkedState);
            if (admitted.Receipt is { } replay)
                return new Outcome<DirectNativeMetadataResolutionReceipt>.Success(replay);
            if (admitted.Approval is not { } approved || approved.Intent.Key != verified.Operation ||
                !string.Equals(approved.ApprovedIntentDigest, verified.ApprovedIntentDigest, StringComparison.Ordinal))
                return DirectNativeResolutionChanged<DirectNativeMetadataResolutionReceipt>();

            var expected = command.Expected;
            var scope = expected.Scope;
            var original = OriginalDirectNativeConflictKey(expected);
            var checkpoint = new NativeApplyCheckpoint(NativeApplyRoute.DirectPeer, scope.RecipientInstanceId, scope.BaselineSnapshotId,
                expected.IncomingPosition - 1, expected.IncomingPosition);
            var storage = new NativeApplyJournalStorage(database);
            var applied = storage.Commit(verified, checkpoint, (intent, outcome) => CommitDesktopNativeApplyMapping(intent, verified.Mutation, out _) ??
                (AdvanceNativeDesktopCheckpoint(original, checkpoint) ? null : "native-apply-checkpoint-conflict"));
            if (applied.Failure != NativeJournalFailure.None)
                return NativeBaselineFailure<NativeApplyRecord, DirectNativeMetadataResolutionReceipt>(NativeJournalOutcome(applied));
            var resolved = storage.ResolveDirectMetadataConflict(original, expected.ConflictId, approved.Intent.Key);
            if (resolved.Failure != NativeJournalFailure.None)
                return NativeBaselineFailure<NativeApplyRecord, DirectNativeMetadataResolutionReceipt>(NativeJournalOutcome(resolved));

            var operations = PendingRecords();
            var row = operations.FindById(DirectNativeConflictReceiptId(original));
            row["State"] = "Accepted";
            row["AcceptedNativeRevision"] = (approved.Intent.ExpectedNativeRevision ?? 0) + 1;
            if (!operations.Update(row))
                return new Outcome<DirectNativeMetadataResolutionReceipt>.DependencyFailure("direct-native-resolution-receipt-write-failed", true);
            return ReadDirectNativeEditAcceptedReceipt(scope, command.Target.LocalCatalogId, expected.IncomingPosition) is
                Outcome<DirectNativeEditAck?>.Success { Value: { } acknowledgment }
                ? new Outcome<DirectNativeMetadataResolutionReceipt>.Success(new(approved.Intent.Key, acknowledgment))
                : DirectNativeResolutionChanged<DirectNativeMetadataResolutionReceipt>();
        }, token), token);

    private Outcome<DirectNativeKeepPeerAdmission> PrepareDirectNativeKeepPeer(DirectPeerAgreements repository, KeepDirectNativePeerMetadata command,
        Guid localInstanceId, CancellationToken token)
    {
        var expected = command.Expected;
        var scope = expected.Scope;
        var selection = ResolveDirectNativeCatalog(repository, command.Target, writable: true, token);
        if (selection is not Outcome<SelectedDirectNativeCatalog?>.Success { Value: { } selected })
            return selection is Outcome<SelectedDirectNativeCatalog?>.Success ? DirectNativeResolutionChanged<DirectNativeKeepPeerAdmission>() :
                NativeBaselineFailure<SelectedDirectNativeCatalog?, DirectNativeKeepPeerAdmission>(selection);
        var agreement = repository.Find(scope.AgreementId);
        if (agreement is not { IsActive: true } || selected.LocalInstanceId != localInstanceId || scope.RecipientInstanceId != localInstanceId ||
            scope.AgreementId != command.Target.AgreementId || scope.BaselineSnapshotId != selected.SnapshotId ||
            scope.LibraryId != selected.Binding.LibraryId || scope.AgreementRevision != agreement.Revision ||
            !string.Equals(scope.ScopeDigest, agreement.TermsDigest, StringComparison.Ordinal) || selected.Binding.LocalCatalogId != expected.LocalCatalogId)
            return DirectNativeResolutionChanged<DirectNativeKeepPeerAdmission>();
        var author = agreement.Transcript.Initiator.InstanceId == localInstanceId ? agreement.Transcript.Responder.InstanceId : agreement.Transcript.Initiator.InstanceId;
        if (author != scope.AuthorInstanceId || expected.IncomingPosition <= 0)
            return DirectNativeResolutionChanged<DirectNativeKeepPeerAdmission>();

        var original = OriginalDirectNativeConflictKey(expected);
        var row = PendingRecords().FindById(DirectNativeConflictReceiptId(original));
        var storage = new NativeApplyJournalStorage(database);
        var journal = storage.Read(original);
        if (row is null || row["CommandType"].AsString != DirectNativeEditReceiptType || row["SnapshotId"] != new BsonValue(scope.BaselineSnapshotId) ||
            row["DirectAgreementId"] != new BsonValue(scope.AgreementId) || !MatchesDirectNativeConflictReceipt(row, scope) ||
            journal.Failure != NativeJournalFailure.None || journal.Value is not { State: NativeApplyState.Conflict or NativeApplyState.Resolved } entry ||
            entry.Approval.Intent.LocalCatalogId != expected.LocalCatalogId ||
            !string.Equals(entry.Approval.ApprovedIntentDigest, row["RecipientApprovalDigest"].AsString, StringComparison.Ordinal) ||
            BuildDirectNativeConflict(scope, entry, row, original.OperationId, activeConsent: true) is not { } held || held.Token != expected)
            return DirectNativeResolutionChanged<DirectNativeKeepPeerAdmission>();
        if (entry.State == NativeApplyState.Resolved)
            return ReplayDirectNativeKeepPeer(selected.Binding, held.Token, entry, row);
        if (row["State"].AsString != "Prepared" || PendingRecords().FindById(DirectNativeLocalResolutionKey(expected)) is not null)
            return DirectNativeResolutionChanged<DirectNativeKeepPeerAdmission>();
        return PinDirectNativeKeepPeer(storage, selected.Binding, held);
    }

    private Outcome<DirectNativeKeepPeerAdmission> PinDirectNativeKeepPeer(NativeApplyJournalStorage storage, NativeLibraryBinding owner,
        DirectNativeMetadataConflict held)
    {
        if (held.Local is not { } local || held.ObservedNativeRevision is not (> 0 and < long.MaxValue) ||
            held.Peer is { } incoming && !string.Equals(local.RelativeAudioPath, incoming.RelativeAudioPath, StringComparison.Ordinal))
            return new Outcome<DirectNativeKeepPeerAdmission>.Invalid([new("direct-native-resolution-local-owner-unavailable")]);
        if (!TryFindDirectNativeAlbum(owner, local.AlbumNativeKey, out _) || !TryFindDirectNativeAlbum(owner, held.Peer?.AlbumNativeKey, out _))
            return DirectNativeResolutionChanged<DirectNativeKeepPeerAdmission>();
        var expected = held.Token;
        var scope = expected.Scope;
        var chosen = held.Peer is { } value
            ? NativeMetadataReplicaValues.Translate(value, local.NativeKey, local.IdentityDigest, value.AlbumNativeKey, local) : null;
        var operation = new NativeReplicaOperationKey(scope.LibraryId, scope.AgreementId, scope.RecipientInstanceId, expected.ConflictId);
        var intent = new NativeApplyIntent(1, operation, owner.LocalCatalogId, held.Kind, held.StableEntityId, local, chosen, FileEffect: null,
            ExpectedNativeRevision: held.ObservedNativeRevision);
        if (!NativeMetadataReplicaValues.IsCatalogOnlyIntent(intent) || !MatchesDesktopNativeApplyOwner(intent))
            return new Outcome<DirectNativeKeepPeerAdmission>.Conflict("direct-native-conflict-version-changed", held.ObservedNativeRevision);
        var prepared = storage.Prepare(new(intent, NativeApprovalDigest.Compute(intent)), MatchesDesktopNativeApplyOwner);
        return prepared.Failure == NativeJournalFailure.None && prepared.Value is { State: NativeApplyState.Prepared } accepted
            ? new Outcome<DirectNativeKeepPeerAdmission>.Success(new(owner, accepted.Approval))
            : prepared.Failure == NativeJournalFailure.None ? DirectNativeResolutionChanged<DirectNativeKeepPeerAdmission>() :
                NativeBaselineFailure<NativeApplyRecord, DirectNativeKeepPeerAdmission>(NativeJournalOutcome(prepared));
    }

    private Outcome<DirectNativeKeepPeerAdmission> ReplayDirectNativeKeepPeer(NativeLibraryBinding binding, DirectNativeMetadataConflictToken expected,
        NativeApplyRecord original, BsonDocument row)
    {
        var scope = expected.Scope;
        return row["State"].AsString == "Accepted" && original.ResolutionOperation is { } applied &&
            ReadDirectNativeEditAcceptedReceipt(scope, binding.LocalCatalogId, expected.IncomingPosition) is Outcome<DirectNativeEditAck?>.Success
                { Value: { } acknowledgment } && acknowledgment.Acknowledgment.Key.OperationId == expected.IncomingOperationId
            ? new Outcome<DirectNativeKeepPeerAdmission>.Success(new(binding, null, new(applied, acknowledgment)))
            : DirectNativeResolutionChanged<DirectNativeKeepPeerAdmission>();
    }

    private static NativeReplicaOperationKey OriginalDirectNativeConflictKey(DirectNativeMetadataConflictToken expected) =>
        new(expected.Scope.LibraryId, expected.Scope.AgreementId, expected.Scope.AuthorInstanceId, expected.IncomingOperationId);

    private static string DirectNativeConflictReceiptId(NativeReplicaOperationKey original) =>
        PlaylistOperationKey(new(original.OriginInstanceId, original.OperationId), original.AgreementId);

    private static Outcome<T> DirectNativeResolutionChanged<T>() => new Outcome<T>.Conflict("direct-native-conflict-review-stale", null);
}
