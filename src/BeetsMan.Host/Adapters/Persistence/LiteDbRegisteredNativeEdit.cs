using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Native.Persistence;
using LiteDB;

namespace BeetsMan.Host.Adapters.Persistence;

public sealed partial class LiteDbHostPlaylistStore : IHostRegisteredNativeEditStore
{
    private const string RegisteredNativeEditProof = "RegisteredNativeEditProof";

    /// <inheritdoc />
    Task<HostOutcome<HostNativeEditAdmission>> IHostRegisteredNativeEditStore.ReadNativeEditAdmissionAsync(SubmitRegisteredNativeEdit submission,
        AuthenticatedHostInstance caller, CancellationToken token, bool requirePreparedAuthority) =>
        ExecuteAsync(_ => ReadRegisteredNativeEditAdmission(submission, caller, requirePreparedAuthority), token);

    /// <inheritdoc />
    Task<HostOutcome<NativeApplyRecord>> IHostRegisteredNativeEditStore.PrepareNativeEditAsync(SubmitRegisteredNativeEdit submission,
        NativeApprovedOperation approval, NativeLibraryLocations physicalOwner, AuthenticatedHostInstance caller, CancellationToken token) => ExecuteAsync<NativeApplyRecord>(_ =>
    {
        var current = ReadRegisteredNativeEditAdmission(submission, caller);
        if (current is not HostOutcome<HostNativeEditAdmission>.Success { Value: var admission })
            return current.PropagateFailure<NativeApplyRecord>();
        if (admission.Journal is { } prior)
            return prior.Approval.ApprovedIntentDigest == approval.ApprovedIntentDigest && admission.MatchesPhysicalOwner(physicalOwner) ?
                new HostOutcome<NativeApplyRecord>.Success(prior) :
                new HostOutcome<NativeApplyRecord>.Rejected("registered-native-edit-host-approval-changed", Conflict: true);
        if (!MatchesRegisteredHostEditIntent(submission, admission, approval.Intent))
            return new HostOutcome<NativeApplyRecord>.Rejected("registered-native-edit-host-approval-changed", Conflict: true);

        var result = new NativeApplyJournalStorage(database, isHost: true).Prepare(approval, MatchesHostNativeApplyOwner);
        if (result.Failure != NativeJournalFailure.None)
            return NativeJournalOutcome(result);
        var table = database.GetCollection<BsonDocument>("native_apply_journal");
        var row = table.FindById(RegisteredNativeEditJournalKey(approval.Intent.Key));
        row[RegisteredNativeEditProof] = new BsonDocument
        {
            ["SourceFingerprint"] = RegisteredNativeEditJson.Fingerprint(submission), ["OriginalApprovalDigest"] = submission.Edit.Approval.ApprovedIntentDigest,
            ["AuthorPosition"] = submission.Edit.Position, ["SnapshotId"] = submission.Access.SnapshotId,
            [RegisteredSourceEnvelope] = WriteRegisteredSourceEnvelope(submission),
            [RegisteredNativeEditPhysicalOwner] = WriteRegisteredPhysicalOwner(physicalOwner)
        };
        return table.Update(row) ? NativeJournalOutcome(result) : new HostOutcome<NativeApplyRecord>.Unavailable("registered-native-edit-proof-write-failed");
    }, token);

    /// <inheritdoc />
    Task<HostOutcome<RegisteredNativeEditReceipt>> IHostRegisteredNativeEditStore.CommitNativeEditAsync(SubmitRegisteredNativeEdit submission,
        NativeApplyVerification verified, AuthenticatedHostInstance caller, CancellationToken token, bool requirePreparedAuthority) => ExecuteAsync<RegisteredNativeEditReceipt>(_ =>
    {
        var current = ReadRegisteredNativeEditAdmission(submission, caller, requirePreparedAuthority);
        if (current is not HostOutcome<HostNativeEditAdmission>.Success { Value: var admission })
            return current.PropagateFailure<RegisteredNativeEditReceipt>();
        if (admission.Receipt is { } prior)
            return new HostOutcome<RegisteredNativeEditReceipt>.Success(prior);
        if (admission.Journal is not { State: NativeApplyState.Prepared } prepared || prepared.Approval.Intent.Key != verified.Operation ||
            prepared.Approval.ApprovedIntentDigest != verified.ApprovedIntentDigest)
            return new HostOutcome<RegisteredNativeEditReceipt>.Rejected("registered-native-edit-host-approval-unavailable", Conflict: true);

        var key = prepared.Approval.Intent.Key;
        var head = ReadFeedHead(database, key.LibraryId);
        if (!head["CurrentRevision"].IsInt64 || head["CurrentRevision"].AsInt64 is < 0 or long.MaxValue)
            return new HostOutcome<RegisteredNativeEditReceipt>.Unavailable("registered-native-edit-feed-position-invalid");
        var previous = head["CurrentRevision"].AsInt64;
        var checkpoint = new NativeApplyCheckpoint(NativeApplyRoute.HostPublication, caller.InstanceId, null, previous, previous + 1);
        var receipt = new RegisteredNativeEditReceipt(key.LibraryId, key.AgreementId, key.OriginInstanceId, key.OperationId, submission.Edit.Position,
            checkpoint.Position, (prepared.Approval.Intent.ExpectedNativeRevision ?? 0) + 1, submission.Edit.Approval.ApprovedIntentDigest);
        var journal = new NativeApplyJournalStorage(database, isHost: true);
        var result = journal.Commit(verified, checkpoint, (intent, outcome) =>
        {
            if (CommitHostNativeApplyEffects(intent, verified, checkpoint, outcome) is { } failure)
                return failure;
            if (!WriteRegisteredNativeEditPublication(head, submission, prepared.Approval, verified.Mutation, receipt))
                return "registered-native-edit-publication-write-failed";
            return null;
        });
        return result.Failure == NativeJournalFailure.None ? new HostOutcome<RegisteredNativeEditReceipt>.Success(receipt) :
            NativeJournalOutcome(result).PropagateFailure<RegisteredNativeEditReceipt>();
    }, token);

    /// <inheritdoc />
    Task<HostOutcome<NativeApplyRecord>> IHostRegisteredNativeEditStore.HoldNativeEditConflictAsync(SubmitRegisteredNativeEdit submission,
        NativeApplyConflict conflict, AuthenticatedHostInstance caller, CancellationToken token, bool requirePreparedAuthority) => ExecuteAsync<NativeApplyRecord>(_ =>
    {
        var current = ReadRegisteredNativeEditAdmission(submission, caller, requirePreparedAuthority);
        if (current is not HostOutcome<HostNativeEditAdmission>.Success { Value: var admission })
            return current.PropagateFailure<NativeApplyRecord>();
        if (admission.Journal is not { State: NativeApplyState.Prepared or NativeApplyState.Conflict } journal || conflict.Operation != journal.Approval.Intent.Key ||
            conflict.ApprovedIntentDigest != journal.Approval.ApprovedIntentDigest)
            return new HostOutcome<NativeApplyRecord>.Rejected("registered-native-edit-host-approval-unavailable", Conflict: true);
        return NativeJournalOutcome(new NativeApplyJournalStorage(database, isHost: true).HoldConflict(conflict));
    }, token);

    /// <summary>Checks the exact original author position, scope and retained Host operation before permitting any owning effect.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract prevents another operation replacing a prepared position or reusing an older baseline.</remarks>
    private HostOutcome<HostNativeEditAdmission> ReadRegisteredNativeEditAdmission(SubmitRegisteredNativeEdit submission, AuthenticatedHostInstance caller,
        bool requirePreparedAuthority = false)
    {
        if (!ValidRegisteredNativeAuthorEdit(submission, caller))
            return new HostOutcome<HostNativeEditAdmission>.Rejected("registered-native-edit-submission-invalid");
        var access = CheckRegisteredNativeEditAccess(submission.Access, caller, allowNewClaim: !requirePreparedAuthority);
        if (access is not HostOutcome<bool>.Success)
            return access.PropagateFailure<HostNativeEditAdmission>();

        var position = submission.Edit.Position;
        var key = RegisteredNativeHostEditKey(submission);
        var proof = RegisteredNativeEditJson.Fingerprint(submission);
        var journals = database.GetCollection<BsonDocument>("native_apply_journal");
        var receipt = database.GetCollection<BsonDocument>("operation_receipts").FindById(OperationId(new HostOperationKey(key.OriginInstanceId, key.OperationId)));
        var existing = journals.FindById(RegisteredNativeEditJournalKey(key));
        if (existing is not null && (!existing[RegisteredNativeEditProof].IsDocument ||
            !string.Equals(Text(existing[RegisteredNativeEditProof].AsDocument, "SourceFingerprint"), proof, StringComparison.Ordinal)))
            return new HostOutcome<HostNativeEditAdmission>.Rejected("registered-native-edit-source-replay-changed", Conflict: true);
        var saved = new NativeApplyJournalStorage(database, isHost: true).Read(key);
        if (saved.Failure != NativeJournalFailure.None)
            return NativeJournalOutcome(saved).PropagateFailure<HostNativeEditAdmission>();
        if (existing is not null && !existing[RegisteredMetadataSettledAuthor].IsNull)
            return HasSettledRegisteredMetadataAuthorRow(existing, key.LibraryId, key.AgreementId, key.OriginInstanceId, position)
                ? new HostOutcome<HostNativeEditAdmission>.Rejected("registered-native-edit-author-settled", position, Conflict: true)
                : new HostOutcome<HostNativeEditAdmission>.Unavailable("registered-native-edit-settlement-receipt-unavailable");
        if (saved.Value is { State: NativeApplyState.Applied } applied)
        {
            var replay = ReadRegisteredNativeEditReceipt(receipt, submission, applied);
            return replay is null ? new HostOutcome<HostNativeEditAdmission>.Unavailable("registered-native-edit-receipt-unavailable") :
                new HostOutcome<HostNativeEditAdmission>.Success(new(null, null, null, applied, replay));
        }
        if (requirePreparedAuthority && (saved.Value is not { State: NativeApplyState.Prepared } || existing is null ||
                ReadRegisteredSourceEnvelope(existing) is not { } recovered ||
                !string.Equals(RegisteredNativeEditJson.Fingerprint(recovered), proof, StringComparison.Ordinal)))
            return new HostOutcome<HostNativeEditAdmission>.Unavailable("registered-native-edit-recovery-source-unavailable");
        if (receipt is not null)
            return new HostOutcome<HostNativeEditAdmission>.Rejected("registered-native-edit-operation-reused", Conflict: true);

        var authored = journals.Find(Query.EQ("LibraryId", key.LibraryId)).Where(row => row["AgreementId"].AsGuid == key.AgreementId &&
            row["OriginInstanceId"].AsGuid == key.OriginInstanceId && row[RegisteredNativeEditProof].IsDocument).ToArray();
        var through = authored.Where(row => Text(row, "State") == nameof(NativeApplyState.Applied) ||
                HasSettledRegisteredMetadataAuthorRow(row, key.LibraryId, key.AgreementId, key.OriginInstanceId,
                    row[RegisteredNativeEditProof]["AuthorPosition"].AsInt64))
            .Select(row => row[RegisteredNativeEditProof].AsDocument["AuthorPosition"].AsInt64).DefaultIfEmpty(0L).Max();
        if (through == long.MaxValue || position != through + 1 || authored.Any(row => row["OperationId"].AsGuid != key.OperationId &&
                row[RegisteredNativeEditProof].AsDocument["AuthorPosition"].AsInt64 == position))
            return new HostOutcome<HostNativeEditAdmission>.Rejected("registered-native-edit-author-position-changed", through, Conflict: true);

        var intent = submission.Edit.Approval.Intent;
        var mapping = ReadRegisteredHostNativeMapping(key.LibraryId, intent.TargetKind, intent.StableEntityId);
        var before = ReadRegisteredHostNativeMapping(key.LibraryId, NativeEntityKind.Album, submission.Edit.BeforeAlbumContextId);
        var after = ReadRegisteredHostNativeMapping(key.LibraryId, NativeEntityKind.Album, submission.Edit.AcceptedAlbumContextId);
        if (saved.Value is null && ((intent.Before is null) != (mapping is null) || (submission.Edit.BeforeAlbumContextId is null) != (before is null) ||
            (submission.Edit.AcceptedAlbumContextId is null) != (after is null)))
            return new HostOutcome<HostNativeEditAdmission>.Rejected("registered-native-edit-host-mapping-unavailable", Conflict: true);
        var physicalOwner = existing is null ? null : ReadRegisteredPhysicalOwner(existing[RegisteredNativeEditProof].AsDocument);
        if (!requirePreparedAuthority && physicalOwner is not null && saved.Value is { State: NativeApplyState.Prepared } && existing is not null &&
            !existing[RegisteredNativeEditProof].AsDocument.ContainsKey(RegisteredSourceEnvelope))
        {
            var existingProof = existing[RegisteredNativeEditProof].AsDocument;
            if (!MatchesRegisteredSourceProof(existing, existingProof, submission))
                return new HostOutcome<HostNativeEditAdmission>.Unavailable("registered-native-edit-source-proof-unavailable");
            existingProof[RegisteredSourceEnvelope] = WriteRegisteredSourceEnvelope(submission);
            if (!journals.Update(existing))
                return new HostOutcome<HostNativeEditAdmission>.Unavailable("registered-native-edit-proof-write-failed");
        }
        return new HostOutcome<HostNativeEditAdmission>.Success(new(mapping, before, after, saved.Value, null, physicalOwner));
    }

    /// <summary>Verifies complete independently owned author proof and exact scoped stable metadata identity.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract refuses file mutations, forged proof and incorrect origin before opening Host native data.</remarks>
    private static bool ValidRegisteredNativeAuthorEdit(SubmitRegisteredNativeEdit submission, AuthenticatedHostInstance caller)
    {
        if (submission is not { Access.Enrollment: { } access, Edit: { Version: 1, Position: > 0, Approval: { Intent: { Key: not null } intent } approval,
                Readback: { } visible } edit } || access.LibraryId != caller.LibraryId || intent.Key.LibraryId != access.LibraryId ||
            intent.Key.OriginInstanceId != caller.InstanceId || intent.LocalCatalogId != submission.Access.LocalCatalogId ||
            !RegisteredNativePathTransfer.IsAuthorIntent(intent) || !NativeApplyJournalStorage.ValidApproval(approval) || edit.AcceptedNativeRevision != (intent.ExpectedNativeRevision ?? 0) + 1 ||
            (intent.Before?.AlbumNativeKey is null) != (edit.BeforeAlbumContextId is null) || (visible.Record?.AlbumNativeKey is null) != (edit.AcceptedAlbumContextId is null) ||
            edit.BeforeAlbumContextId == Guid.Empty || edit.AcceptedAlbumContextId == Guid.Empty ||
            edit.ImportMedia is { } media && !media.Matches(intent))
            return false;
        return NativeApplyJournalStorage.NativeEffectFailure(approval, new(intent.Key, approval.ApprovedIntentDigest, visible)) is null;
    }

    /// <summary>Confines the recipient-specific transformation to the exact verified Host Item and Album mappings.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories records physical Host keys separately from the original Desktop operation.</remarks>
    private static bool MatchesRegisteredHostEditIntent(SubmitRegisteredNativeEdit submission, HostNativeEditAdmission admission, NativeApplyIntent intent) =>
        intent.Key == RegisteredNativeHostEditKey(submission) && intent.LocalCatalogId == intent.Key.LibraryId &&
        intent.StableEntityId == submission.Edit.Approval.Intent.StableEntityId && intent.TargetKind == submission.Edit.Approval.Intent.TargetKind &&
        intent.ExpectedNativeRevision == admission.Target?.Revision && intent.Before?.NativeKey == admission.Target?.NativeKey &&
        intent.Before?.AlbumNativeKey == admission.BeforeAlbum?.NativeKey &&
        RegisteredNativePathTransfer.MatchesDestination(submission.Edit.Approval, intent) &&
        (intent.Accepted is not { } accepted || accepted.NativeKey == (admission.Target?.NativeKey ?? 0) &&
            accepted.AlbumNativeKey == admission.AcceptedAlbum?.NativeKey) &&
        NativeMetadataReplicaValues.SameEditableValues(submission.Edit.Approval.Intent.Before, intent.Before) &&
        NativeMetadataReplicaValues.SameEditableValues(submission.Edit.Readback.Record, intent.Accepted);

    /// <summary>Reads the exact actual Host mapping for one stable typed entity.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities never resolves a local key using a different source Library or entity kind.</remarks>
    private HostNativeEditMapping? ReadRegisteredHostNativeMapping(Guid library, NativeEntityKind kind, Guid? stable)
    {
        if (stable is not { } id)
            return null;
        var key = new BsonDocument { ["LibraryId"] = library, ["EntityKind"] = kind.ToString(), ["StableEntityId"] = id };
        var row = database.GetCollection<BsonDocument>(NativeRatingKeyCollection).FindById(key);
        return row is not null && row["LibraryId"].AsGuid == library && row["StableEntityId"].AsGuid == id && Text(row, "EntityKind") == kind.ToString() &&
            row["NativeKey"].IsInt64 && row["NativeKey"].AsInt64 > 0 && row["PublishedRevision"].IsInt64 && row["PublishedRevision"].AsInt64 > 0 &&
            Text(row, "NativeIdentityDigest") is { } digest && NativeReplicaEnrollmentProtocol.IsScopeDigest(digest)
            ? new(row["NativeKey"].AsInt64, digest, row["PublishedRevision"].AsInt64) : null;
    }

    private static NativeReplicaOperationKey RegisteredNativeHostEditKey(SubmitRegisteredNativeEdit submission) => submission.Edit.Approval.Intent.Key with
    {
        AgreementId = submission.Access.Enrollment.AgreementId
    };

    private static BsonDocument RegisteredNativeEditJournalKey(NativeReplicaOperationKey key) => new()
    {
        ["LibraryId"] = key.LibraryId, ["AgreementId"] = key.AgreementId, ["OriginInstanceId"] = key.OriginInstanceId, ["OperationId"] = key.OperationId
    };
}
