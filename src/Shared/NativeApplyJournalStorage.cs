using System.Security.Cryptography;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Native.Persistence;

/// <summary>Identifies validation, conflict and durable storage failures without coupling the two application outcomes.</summary>
/// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract preserves rejection meaning across both owning stores.</remarks>
internal enum NativeJournalFailure { None, Invalid, Conflict, Unavailable }

/// <summary>Returns a detached journal result to the owning Desktop or Host transaction lane.</summary>
/// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories keeps related commits inside the role-owned transaction.</remarks>
internal sealed record NativeJournalResult<T>(T? Value, NativeJournalFailure Failure = NativeJournalFailure.None, string? Code = null)
{
    internal NativeJournalResult<TResult> AsFailure<TResult>() => new(default, Failure, Code);
}

/// <summary>Stores typed native apply intent and verified outcomes using the exact C4 keys in the caller's transaction.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation, TR-LIBRARYREPLICA-ARCH-001#ac-contract, and TR-RECORDS-ARCH-001#ac-litedb-c4-entities retain independent restart and checkpoint evidence.</remarks>
internal sealed class NativeApplyJournalStorage(ILiteDatabase database, bool isHost = false)
{
    private const int SchemaVersion = 1;
    private ILiteCollection<BsonDocument> Journal => database.GetCollection<BsonDocument>("native_apply_journal");
    private ILiteCollection<BsonDocument> Conflicts => database.GetCollection<BsonDocument>("native_edit_conflicts");

    /// <summary>Reads a complete record by its exact scoped operation key.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation checks stored versions, scope and durable evidence before recovery.</remarks>
    /// <param name="key">The approved library, agreement, origin and operation.</param>
    /// <returns>A detached journal record, an absent result, or a typed rejection.</returns>
    internal NativeJournalResult<NativeApplyRecord?> Read(NativeReplicaOperationKey key)
    {
        if (!ValidKey(key)) return Invalid<NativeApplyRecord?>("native-apply-key-invalid");
        var row = Journal.FindById(ScopeKey(key));
        if (row is null) return new(null);
        try
        {
            var pinned = ReadApproval(row, key);
            if (pinned is null) return Unavailable<NativeApplyRecord?>("native-apply-approval-unreadable");
            return row["State"].AsString switch
            {
                nameof(NativeApplyState.Prepared) when row["VerifiedOutcome"].IsNull && row["ConflictId"].IsNull =>
                    new(new(pinned, NativeApplyState.Prepared)),
                nameof(NativeApplyState.Applied) => ReadApplied(row, pinned),
                nameof(NativeApplyState.Conflict) => ReadConflict(row, pinned, resolved: false),
                nameof(NativeApplyState.Resolved) when !isHost => ReadConflict(row, pinned, resolved: true),
                nameof(NativeApplyState.Superseded) when !isHost => ReadConflict(row, pinned, resolved: true, superseded: true),
                _ => Unavailable<NativeApplyRecord?>("native-apply-state-invalid")
            };
        }
        catch (InvalidDataException)
        {
            return Unavailable<NativeApplyRecord?>("native-apply-bson-unreadable");
        }
    }

    /// <summary>Pins a detached copy of the complete typed approval before external effects can start.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract prevents mutating an existing approval or using a same-key replay with changed intent.</remarks>
    /// <param name="approval">The exact operation and reviewed canonical digest.</param>
    /// <param name="matchesCurrentOwner">Checks the exact scoped native mapping on the enclosing database transaction.</param>
    /// <returns>The prepared or already recorded operation.</returns>
    internal NativeJournalResult<NativeApplyRecord> Prepare(NativeApprovedOperation approval, Func<NativeApplyIntent, bool> matchesCurrentOwner)
    {
        if (!ValidApproval(approval)) return Invalid<NativeApplyRecord>("native-apply-approval-invalid");
        var intent = approval.Intent;
        var payload = WriteIntent(intent);
        var detachedIntent = ReadIntent(payload);
        var detached = new NativeApprovedOperation(detachedIntent, approval.ApprovedIntentDigest);
        if (!ValidApproval(detached)) return Invalid<NativeApplyRecord>("native-apply-approval-invalid");
        var existing = Read(intent.Key);
        if (existing.Failure != NativeJournalFailure.None) return existing.AsFailure<NativeApplyRecord>();
        if (existing.Value is { } prior)
            return Matches(prior.Approval.ApprovedIntentDigest, approval.ApprovedIntentDigest)
                ? new(prior) : Conflict<NativeApplyRecord>("native-apply-approval-changed");
        if (!matchesCurrentOwner(intent)) return Conflict<NativeApplyRecord>("native-apply-owner-revision-changed");

        var row = new BsonDocument(ScopeKey(intent.Key))
        {
            ["_id"] = ScopeKey(intent.Key), ["TargetKind"] = (int)intent.TargetKind, ["StableEntityId"] = intent.StableEntityId,
            ["ApprovedIntentVersion"] = intent.Version, ["ApprovedIntent"] = payload, ["ApprovedIntentDigest"] = approval.ApprovedIntentDigest,
            ["State"] = nameof(NativeApplyState.Prepared)
        };
        Journal.Insert(row);
        return new(new(detached, NativeApplyState.Prepared));
    }

    /// <summary>Commits the verified native and applicable file result with progress written by the same owning transaction.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories and FR-LIBRARYREPLICA-001#ac-durable-reconciliation prevent acknowledgment of partial or misattributed effects.</remarks>
    /// <param name="verification">Independent native and file evidence from the approved operation.</param>
    /// <param name="checkpoint">The exact applicable transport position and its approved predecessor.</param>
    /// <param name="commitEffects">Writes the role-owned mapping and progress inside the caller's transaction, returning any conflict code.</param>
    /// <returns>The committed outcome, an identical prior outcome, or a typed rejection.</returns>
    internal NativeJournalResult<NativeApplyRecord> Commit(NativeApplyVerification verification, NativeApplyCheckpoint checkpoint,
        Func<NativeApplyIntent, BsonDocument, string?> commitEffects)
    {
        var existing = Read(verification.Operation);
        if (existing.Failure != NativeJournalFailure.None) return existing.AsFailure<NativeApplyRecord>();
        if (existing.Value is not { } current || !Matches(current.Approval.ApprovedIntentDigest, verification.ApprovedIntentDigest))
            return Conflict<NativeApplyRecord>("native-apply-approval-changed");
        if (NativeEffectFailure(current.Approval, verification) is { } failure)
            return failure == "native-apply-attribution-conflict" ? Conflict<NativeApplyRecord>(failure) : Invalid<NativeApplyRecord>(failure);
        if (!ValidCheckpoint(checkpoint))
            return Invalid<NativeApplyRecord>("native-apply-readback-invalid");

        var outcome = WriteVerification(verification, checkpoint);
        var readbackDigest = Fingerprint(outcome);
        if (current.State == NativeApplyState.Applied)
            return current.Verification is { } prior && current.Checkpoint is { } saved &&
                Matches(Fingerprint(WriteVerification(prior, saved)), readbackDigest)
                ? new(current) : Conflict<NativeApplyRecord>("native-apply-readback-changed");
        if (current.State != NativeApplyState.Prepared)
            return Conflict<NativeApplyRecord>("native-apply-conflict-held");

        outcome["ReadbackDigest"] = readbackDigest;
        if (commitEffects(current.Approval.Intent, outcome) is { } conflict)
            return Conflict<NativeApplyRecord>(conflict);
        var row = Journal.FindById(ScopeKey(verification.Operation));
        row["VerifiedOutcome"] = outcome;
        row["State"] = nameof(NativeApplyState.Applied);
        if (!Journal.Update(row)) return Unavailable<NativeApplyRecord>("native-apply-commit-failed");
        return new(new(current.Approval, NativeApplyState.Applied, verification, checkpoint));
    }

    /// <summary>Persists the competing owner readback without recording an applied outcome or advancing transport progress.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation and TR-RECORDS-ARCH-001#ac-litedb-c4-entities preserve exact competing variants for review.</remarks>
    /// <param name="conflict">The retained approved operation and independently observed competing state.</param>
    /// <returns>The held conflict or a typed rejection.</returns>
    internal NativeJournalResult<NativeApplyRecord> HoldConflict(NativeApplyConflict conflict)
    {
        if (conflict.ConflictId == Guid.Empty || conflict.ObservedNative is null && conflict.ObservedFile is null ||
            conflict.CompetingOperation is { } competing && (!ValidKey(competing) || competing.LibraryId != conflict.Operation.LibraryId ||
                competing.AgreementId != conflict.Operation.AgreementId))
            return Invalid<NativeApplyRecord>("native-apply-conflict-invalid");
        var existing = Read(conflict.Operation);
        if (existing.Failure != NativeJournalFailure.None) return existing.AsFailure<NativeApplyRecord>();
        if (existing.Value is not { } current || !Matches(current.Approval.ApprovedIntentDigest, conflict.ApprovedIntentDigest))
            return Conflict<NativeApplyRecord>("native-apply-approval-changed");
        if (current.State == NativeApplyState.Conflict)
            return current.Conflict is { } prior && Matches(Fingerprint(WriteConflict(prior, current.Approval.Intent)),
                Fingerprint(WriteConflict(conflict, current.Approval.Intent)))
                ? new(current) : Conflict<NativeApplyRecord>("native-apply-conflict-changed");
        if (current.State != NativeApplyState.Prepared)
            return Conflict<NativeApplyRecord>("native-apply-already-committed");
        var key = ConflictKey(conflict.Operation, conflict.ConflictId);
        if (Conflicts.FindById(key) is not null) return Conflict<NativeApplyRecord>("native-apply-conflict-id-reused");
        Conflicts.Insert(WriteConflict(conflict, current.Approval.Intent));
        var row = Journal.FindById(ScopeKey(conflict.Operation));
        row["ConflictId"] = conflict.ConflictId;
        row["State"] = nameof(NativeApplyState.Conflict);
        if (!Journal.Update(row)) return Unavailable<NativeApplyRecord>("native-apply-conflict-commit-failed");
        return new(new(current.Approval, NativeApplyState.Conflict, Conflict: conflict));
    }

    /// <summary>Closes the specific Direct conflict using the new local operation's already verified peer value.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation retains competing values and distinguishes a resolved author operation from a native write.</remarks>
    internal NativeJournalResult<NativeApplyRecord> ResolveDirectMetadataConflict(NativeReplicaOperationKey original, Guid conflictId,
        NativeReplicaOperationKey resolution)
    {
        if (isHost || conflictId == Guid.Empty || !ValidKey(original) || !ValidKey(resolution) || original == resolution)
            return Invalid<NativeApplyRecord>("native-apply-resolution-invalid");
        var held = Read(original);
        if (held.Failure != NativeJournalFailure.None) return held.AsFailure<NativeApplyRecord>();
        var applied = Read(resolution);
        if (applied.Failure != NativeJournalFailure.None) return applied.AsFailure<NativeApplyRecord>();
        if (held.Value is not { Conflict: { } conflict } incoming || conflict.ConflictId != conflictId ||
            applied.Value is not { } local || !IsDirectMetadataResolution(incoming, local))
            return Conflict<NativeApplyRecord>("native-apply-resolution-evidence-changed");
        if (incoming.State == NativeApplyState.Resolved)
            return incoming.ResolutionOperation == resolution ? new(incoming) : Conflict<NativeApplyRecord>("native-apply-resolution-changed");

        var originalRow = Journal.FindById(ScopeKey(original));
        var conflictRow = Conflicts.FindById(ConflictKey(original, conflictId));
        originalRow["State"] = nameof(NativeApplyState.Resolved);
        originalRow["ResolutionOperation"] = ScopeKey(resolution);
        conflictRow["State"] = "Resolved";
        conflictRow["ResolutionOperationId"] = resolution.OperationId;
        return Journal.Update(originalRow) && Conflicts.Update(conflictRow) ? new(incoming with
        {
            State = NativeApplyState.Resolved,
            ResolutionOperation = resolution
        }) : Unavailable<NativeApplyRecord>("native-apply-resolution-commit-failed");
    }

    /// <summary>Closes a held Direct conflict after the original author confirmed its distinct owning supersession.</summary>
    /// <remarks>2026-12-05: The caller stores the authenticated remote proof and cursor in the same transaction. No original apply outcome is asserted.</remarks>
    internal NativeJournalResult<NativeApplyRecord> SupersedeDirectMetadataConflict(NativeReplicaOperationKey original, Guid conflictId,
        NativeReplicaOperationKey authorResolution)
    {
        if (isHost || conflictId == Guid.Empty || !ValidKey(original) || !ValidKey(authorResolution) || original == authorResolution ||
            authorResolution.LibraryId != original.LibraryId || authorResolution.AgreementId != original.AgreementId ||
            authorResolution.OriginInstanceId != original.OriginInstanceId || authorResolution.OperationId != conflictId)
            return Invalid<NativeApplyRecord>("native-apply-supersession-invalid");
        var saved = Read(original);
        if (saved.Failure != NativeJournalFailure.None) return saved.AsFailure<NativeApplyRecord>();
        if (saved.Value is not { State: NativeApplyState.Conflict, Conflict: { } conflict } held || conflict.ConflictId != conflictId)
            return Conflict<NativeApplyRecord>("native-apply-supersession-conflict-changed");
        var row = Journal.FindById(ScopeKey(original));
        var proof = Conflicts.FindById(ConflictKey(original, conflictId));
        row["State"] = nameof(NativeApplyState.Superseded);
        row["ResolutionOperation"] = ScopeKey(authorResolution);
        proof["State"] = "Resolved";
        proof["ResolutionOperationId"] = authorResolution.OperationId;
        return Journal.Update(row) && Conflicts.Update(proof) ? new(held with
        {
            State = NativeApplyState.Superseded,
            ResolutionOperation = authorResolution
        }) : Unavailable<NativeApplyRecord>("native-apply-supersession-commit-failed");
    }

    /// <summary>Checks that a verified local operation applied the exact held peer value under its own attribution.</summary>
    internal static bool IsDirectMetadataResolution(NativeApplyRecord incoming, NativeApplyRecord local)
    {
        var old = incoming.Approval.Intent;
        var chosen = local.Approval.Intent;
        return incoming.State is NativeApplyState.Conflict or NativeApplyState.Resolved &&
            incoming.Conflict is { ObservedNative.Record: { } observed, ObservedFile: null } held &&
            NativeMetadataReplicaValues.IsCatalogOnlyIntent(old) && NativeMetadataReplicaValues.IsCatalogOnlyIntent(chosen) &&
            local is { State: NativeApplyState.Applied, Verification: { } verification,
                Checkpoint: { Route: NativeApplyRoute.DirectPeer } checkpoint } &&
            NativeEffectFailure(local.Approval, verification) is null &&
            chosen.Key.LibraryId == old.Key.LibraryId && chosen.Key.AgreementId == old.Key.AgreementId &&
            chosen.Key.OperationId == held.ConflictId && chosen.Key.OriginInstanceId == checkpoint.RecipientInstanceId &&
            chosen.Key.OriginInstanceId != old.Key.OriginInstanceId && chosen.LocalCatalogId == old.LocalCatalogId &&
            chosen.TargetKind == old.TargetKind && chosen.StableEntityId == old.StableEntityId && chosen.FileEffect is null &&
            chosen.ExpectedNativeRevision == held.ObservedNativeRevision && chosen.Before is { } before &&
            WriteRecord(before).Equals(WriteRecord(observed)) &&
            (old.Accepted is { } peer
                ? verification.Mutation.Record is { } accepted && MatchesAcceptedNativeRecord(peer, accepted, created: true)
                : verification.Mutation is { WasRemoved: true, Record: null } && chosen.Accepted is null);
    }

    /// <summary>Checks the outcome's persisted type, scope and readback fingerprint before returning a receipt.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract prevents corrupted completion evidence from being replayed.</remarks>
    private static NativeJournalResult<NativeApplyRecord?> ReadApplied(BsonDocument row, NativeApprovedOperation approval)
    {
        if (row["ConflictId"].IsGuid || !row["VerifiedOutcome"].IsDocument)
            return Unavailable<NativeApplyRecord?>("native-apply-outcome-unreadable");
        var stored = row["VerifiedOutcome"].AsDocument;
        if (!stored["Version"].IsInt32 || stored["Version"].AsInt32 != SchemaVersion || !stored["Operation"].IsDocument ||
            !stored["Checkpoint"].IsDocument || !stored["Mutation"].IsDocument) return Unavailable<NativeApplyRecord?>("native-apply-outcome-unreadable");
        var fingerprint = stored["ReadbackDigest"].AsString;
        var payload = new BsonDocument(stored);
        payload.Remove("ReadbackDigest");
        if (!Matches(Fingerprint(payload), fingerprint)) return Unavailable<NativeApplyRecord?>("native-apply-outcome-unreadable");
        var verification = new NativeApplyVerification(ReadScope(stored["Operation"].AsDocument), stored["ApprovedIntentDigest"].AsString,
            ReadMutation(stored["Mutation"]), ReadFileVerification(stored["File"]));
        var checkpoint = ReadCheckpoint(stored["Checkpoint"].AsDocument);
        return ValidVerification(approval, verification) && ValidCheckpoint(checkpoint)
            ? new(new(approval, NativeApplyState.Applied, verification, checkpoint))
            : Unavailable<NativeApplyRecord?>("native-apply-outcome-unreadable");
    }

    /// <summary>Reads the durable conflict attached to the exact prepared operation.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation keeps conflicts bound to the original intent during recovery.</remarks>
    private NativeJournalResult<NativeApplyRecord?> ReadConflict(BsonDocument row, NativeApprovedOperation approval, bool resolved, bool superseded = false)
    {
        var key = approval.Intent.Key;
        var conflictId = row["ConflictId"].AsGuid;
        var stored = Conflicts.FindById(ConflictKey(key, conflictId));
        if (conflictId == Guid.Empty || !row["VerifiedOutcome"].IsNull || stored is null || !stored["Operation"].IsDocument ||
            ReadScope(stored["Operation"].AsDocument) != key || !Matches(approval.ApprovedIntentDigest, stored["ApprovedIntentDigest"].AsString) ||
            !Matches(stored["State"].AsString, resolved ? "Resolved" : "Pending") || !stored["StableEntityId"].IsGuid ||
            stored["StableEntityId"].AsGuid != approval.Intent.StableEntityId || !stored["BothNativeRevisions"].IsArray)
            return Unavailable<NativeApplyRecord?>("native-apply-conflict-unreadable");
        var resolution = row["ResolutionOperation"].IsDocument ? ReadScope(row["ResolutionOperation"].AsDocument) : null;
        if (resolved ? !ValidKey(resolution) || resolution!.LibraryId != key.LibraryId || resolution.AgreementId != key.AgreementId ||
                (resolution.OriginInstanceId == key.OriginInstanceId) != superseded || resolution.OperationId != conflictId ||
                stored["ResolutionOperationId"] != new BsonValue(resolution.OperationId)
            : resolution is not null || !stored["ResolutionOperationId"].IsNull)
            return Unavailable<NativeApplyRecord?>("native-apply-resolution-unreadable");
        var competing = stored["CompetingOperation"].IsDocument ? ReadScope(stored["CompetingOperation"].AsDocument) : null;
        var observed = stored["ObservedNative"].IsDocument ? ReadMutation(stored["ObservedNative"]) : null;
        var media = ReadFileVerification(stored["ObservedFile"]);
        var revisions = stored["BothNativeRevisions"].AsArray;
        if (revisions.Count != 2) return Unavailable<NativeApplyRecord?>("native-apply-conflict-unreadable");
        var state = superseded ? NativeApplyState.Superseded : resolved ? NativeApplyState.Resolved : NativeApplyState.Conflict;
        return new(new(approval, state,
            Conflict: new(key, conflictId, approval.ApprovedIntentDigest, competing, observed, media, NullableLong(revisions[0]), NullableLong(revisions[1])),
            ResolutionOperation: resolution));
    }

    /// <summary>Checks that an approval envelope and its immutable nested intent have the supported identity and digest.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities keeps the Int32 intent version and full typed approval bound together.</remarks>
    private static NativeApprovedOperation? ReadApproval(BsonDocument row, NativeReplicaOperationKey key)
    {
        if (!row["ApprovedIntentVersion"].IsInt32 || row["ApprovedIntentVersion"].AsInt32 != SchemaVersion ||
            !row["ApprovedIntent"].IsDocument || !row["_id"].IsDocument || ReadScope(row) != key ||
            ReadScope(row["_id"].AsDocument) != key || !row["TargetKind"].IsInt32 || !row["StableEntityId"].IsGuid) return null;
        var intent = ReadIntent(row["ApprovedIntent"].AsDocument);
        var approval = new NativeApprovedOperation(intent, row["ApprovedIntentDigest"].AsString);
        return intent.Key == key && (int)intent.TargetKind == row["TargetKind"].AsInt32 &&
            intent.StableEntityId == row["StableEntityId"].AsGuid && ValidApproval(approval) ? approval : null;
    }

    /// <summary>Validates the actual owning native and file effects against the immutable approval.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract rejects wrong records, values, file scope and attribution before a checkpoint.</remarks>
    private static bool ValidVerification(NativeApprovedOperation approval, NativeApplyVerification verification)
    {
        var intent = approval.Intent;
        var native = verification.Mutation;
        if (verification.Operation != intent.Key || !Matches(verification.ApprovedIntentDigest, approval.ApprovedIntentDigest) ||
            native is null || native.Kind != intent.TargetKind || native.NativeKey <= 0 || native.OwningOperation != intent.Key ||
            !Matches(native.OwningApprovalDigest, approval.ApprovedIntentDigest) || native.Configuration != intent.Configuration) return false;
        if (intent.Accepted is { } accepted)
        {
            if (native.WasRemoved || native.Record is not { } actual || !ValidRecord(actual, intent.TargetKind) || !IsDigest(actual.IdentityDigest) ||
                actual.NativeKey != native.NativeKey || accepted.NativeKey > 0 && accepted.NativeKey != actual.NativeKey ||
                intent.Before is { } before && !Matches(before.IdentityDigest, actual.IdentityDigest) ||
                intent.Restoration is { } restoration && !restoration.HasFreshIdentity(actual) ||
                !MatchesAcceptedNativeRecord(accepted, actual, intent.Before is null))
                return false;
        }
        else if (!native.WasRemoved || native.Record is not null || intent.Before?.NativeKey != native.NativeKey)
        {
            return false;
        }
        return intent.FileEffect is { } expected
            ? verification.File is { } file && file.Operation == intent.Key && file.FileId == expected.FileId &&
                Matches(file.RelativePath, expected.RelativePath) && Matches(file.Sha256, expected.AcceptedSha256) && file.Size == expected.AcceptedSize
            : verification.File is null;
    }

    /// <summary>Compares every approved and observed field, excluding only stock owner timestamps assigned during a create.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract keeps strict verified update values and permits independently assigned create identity, added and mtime.</remarks>
    private static bool MatchesAcceptedNativeRecord(NativeEntityRecord approved, NativeEntityRecord actual, bool created)
    {
        var expected = approved with { NativeKey = actual.NativeKey, IdentityDigest = actual.IdentityDigest };
        if (created)
        {
            expected = expected with { Fields = [.. expected.Fields.Where(field => field.Name is not ("added" or "mtime"))] };
            actual = actual with { Fields = [.. actual.Fields.Where(field => field.Name is not ("added" or "mtime"))] };
        }
        return WriteRecord(expected).Equals(WriteRecord(actual));
    }

    /// <summary>Verifies readback and its physical attribution independently of the owning progress route.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation uses the same acceptance proof for a local edit and an inbound replica operation.</remarks>
    internal static string? NativeEffectFailure(NativeApprovedOperation approval, NativeApplyVerification verification)
    {
        if (verification.Mutation is not { OwningOperation: not null, OwningApprovalDigest: not null } attributed ||
            !ValidKey(attributed.OwningOperation) || !IsDigest(attributed.OwningApprovalDigest))
            return "native-apply-attribution-unavailable";
        if (attributed.OwningOperation != verification.Operation || !Matches(attributed.OwningApprovalDigest, verification.ApprovedIntentDigest))
            return "native-apply-attribution-conflict";
        return ValidVerification(approval, verification) ? null : "native-apply-readback-invalid";
    }

    /// <summary>Checks that a route-specific checkpoint is monotonic and bound to its selected peer or snapshot.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract separates native revision from verified transport progress.</remarks>
    private static bool ValidCheckpoint(NativeApplyCheckpoint checkpoint) =>
        checkpoint.RecipientInstanceId != Guid.Empty && checkpoint.ExpectedPosition >= 0 &&
        (checkpoint.Route == NativeApplyRoute.RegisteredLocalSettlement
            ? checkpoint.Position == checkpoint.ExpectedPosition && checkpoint.SnapshotId is { } localSnapshot && localSnapshot != Guid.Empty
            : checkpoint.Position > checkpoint.ExpectedPosition && checkpoint.Position - checkpoint.ExpectedPosition == 1 &&
              (checkpoint.Route == NativeApplyRoute.DirectPeer
                  ? checkpoint.SnapshotId is { } snapshot && snapshot != Guid.Empty
                  : checkpoint.Route is NativeApplyRoute.RegisteredHost or NativeApplyRoute.HostPublication && checkpoint.SnapshotId is null));

    /// <summary>Checks approvals and all nested typed values before admitting or replaying a native operation.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract retains exact bounds and denies malformed approved file effects.</remarks>
    internal static bool ValidApproval(NativeApprovedOperation approval)
    {
        var intent = approval.Intent;
        return intent is not null && intent.Version == SchemaVersion && ValidKey(intent.Key) && intent.LocalCatalogId != Guid.Empty &&
            intent.StableEntityId != Guid.Empty && intent.TargetKind is NativeEntityKind.Item or NativeEntityKind.Album &&
            (intent.Before is not null || intent.Accepted is not null) &&
            (intent.Restoration is { } restoration ? restoration.Matches(intent) :
                intent.Before is null ? intent.ExpectedNativeRevision is null or 0 : intent.ExpectedNativeRevision is > 0 and < long.MaxValue &&
                    intent.Before.NativeKey > 0 && IsDigest(intent.Before.IdentityDigest) && ValidRecord(intent.Before, intent.TargetKind)) &&
            (intent.Accepted is null || ValidRecord(intent.Accepted, intent.TargetKind)) &&
            (intent.Before is null || intent.Accepted is null || intent.Accepted.NativeKey == intent.Before.NativeKey) &&
            (intent.Configuration is not { } configured || intent.TargetKind == NativeEntityKind.Item &&
                intent.Before is not null && intent.Accepted is not null && intent.Restoration is null && intent.FileEffect is null &&
                IsDigest(configured.ConfigurationDigest) && configured.ImportModeOverride is null or "copy" or "inplace" &&
                (configured.DefaultPathOverride is null || !string.IsNullOrWhiteSpace(configured.DefaultPathOverride) &&
                    !configured.DefaultPathOverride.Any(char.IsControl))) &&
            (intent.RegisteredSourceApprovalDigest is null || RegisteredNativePathTransfer.IsDestinationRepoint(intent)) &&
            (intent.FileEffect is null || intent.FileEffect is { } file && file.FileId != Guid.Empty && ValidRelativePath(file.RelativePath) &&
                file.AcceptedSize >= 0 && IsDigest(file.AcceptedSha256) && (file.ExpectedBeforeSha256 is null || IsDigest(file.ExpectedBeforeSha256))) &&
            Matches(NativeApprovalDigest.Compute(intent), approval.ApprovedIntentDigest);
    }

    private static bool ValidKey(NativeReplicaOperationKey? key) => key is not null && key.LibraryId != Guid.Empty && key.AgreementId != Guid.Empty &&
        key.OriginInstanceId != Guid.Empty && key.OperationId != Guid.Empty;

    private static bool ValidRecord(NativeEntityRecord record, NativeEntityKind kind) => record.Kind == kind && record.NativeKey >= 0 &&
        record.Title is not null && record.Artist is not null && record.Album is not null && record.AlbumArtist is not null &&
        record.Genre is not null && record.IdentityDigest is not null && double.IsFinite(record.DurationSeconds) && record.Fields is not null &&
        record.Fields.All(field => field is not null && !string.IsNullOrEmpty(field.Name) && Enum.IsDefined(field.Kind));

    private static bool ValidRelativePath(string? value) => !string.IsNullOrEmpty(value) && value.IndexOfAny(['\\', ':', '\0']) < 0 &&
        value.Split('/').All(segment => segment is not ("" or "." or ".."));

    private static bool IsDigest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitUpper);
    private static bool Matches(string? left, string? right) => string.Equals(left, right, StringComparison.Ordinal);
    private static string Fingerprint(BsonDocument document) => Convert.ToHexString(SHA256.HashData(BsonSerializer.Serialize(document)));

    /// <summary>Creates the ordered BSON operation tuple shared by both C4 role owners.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities keeps GUID identity components typed at every lookup.</remarks>
    private static BsonDocument ScopeKey(NativeReplicaOperationKey key) => new()
    {
        ["LibraryId"] = key.LibraryId, ["AgreementId"] = key.AgreementId,
        ["OriginInstanceId"] = key.OriginInstanceId, ["OperationId"] = key.OperationId
    };

    private static NativeReplicaOperationKey ReadScope(BsonDocument row) =>
        new(row["LibraryId"].AsGuid, row["AgreementId"].AsGuid, row["OriginInstanceId"].AsGuid, row["OperationId"].AsGuid);

    private static BsonDocument ConflictKey(NativeReplicaOperationKey key, Guid conflict) => new()
    {
        ["LibraryId"] = key.LibraryId, ["AgreementId"] = key.AgreementId, ["ConflictId"] = conflict
    };

    /// <summary>Writes every reviewed owning-store input as a detached BSON value.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract persists expected and accepted values and the exact file verification predicates.</remarks>
    internal static BsonDocument WriteIntent(NativeApplyIntent intent) => WithRegisteredSource(WithConfiguration(WithRestoration(new()
    {
        ["Version"] = intent.Version, ["Key"] = ScopeKey(intent.Key), ["LocalCatalogId"] = intent.LocalCatalogId,
        ["TargetKind"] = (int)intent.TargetKind, ["StableEntityId"] = intent.StableEntityId,
        ["ExpectedNativeRevision"] = LongOrNull(intent.ExpectedNativeRevision), ["Before"] = WriteRecord(intent.Before),
        ["Accepted"] = WriteRecord(intent.Accepted), ["FileEffect"] = intent.FileEffect is { } file ? new BsonDocument
        {
            ["FileId"] = file.FileId, ["RelativePath"] = file.RelativePath, ["ExpectedBeforeSha256"] = TextOrNull(file.ExpectedBeforeSha256),
            ["AcceptedSha256"] = file.AcceptedSha256, ["AcceptedSize"] = file.AcceptedSize
        } : BsonValue.Null
    }, intent.Restoration), intent.Configuration), intent.RegisteredSourceApprovalDigest);

    private static BsonDocument WithRegisteredSource(BsonDocument document, string? sourceApproval)
    {
        if (sourceApproval is not null)
            document["RegisteredSourceApprovalDigest"] = sourceApproval;
        return document;
    }

    private static BsonDocument WithConfiguration(BsonDocument document, NativeConfiguredItemPolicy? policy)
    {
        if (policy is not null)
            document["Configuration"] = new BsonDocument
            {
                ["ConfigurationDigest"] = policy.ConfigurationDigest,
                ["DefaultPathOverride"] = TextOrNull(policy.DefaultPathOverride),
                ["ImportModeOverride"] = TextOrNull(policy.ImportModeOverride)
            };
        return document;
    }

    private static NativeConfiguredItemPolicy? ReadConfiguration(BsonValue value)
    {
        if (value.IsNull)
            return null;
        if (!value.IsDocument || !value["ConfigurationDigest"].IsString || !IsDigest(value["ConfigurationDigest"].AsString) ||
            !value["DefaultPathOverride"].IsString && !value["DefaultPathOverride"].IsNull ||
            !value["ImportModeOverride"].IsString && !value["ImportModeOverride"].IsNull)
            throw InvalidStored();
        return new(value["ConfigurationDigest"].AsString, NullableText(value["DefaultPathOverride"]), NullableText(value["ImportModeOverride"]));
    }

    /// <summary>Appends an independently reviewed restoration fence only when the exact operation has one.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities preserves earlier native intent BSON and approval digests.</remarks>
    private static BsonDocument WithRestoration(BsonDocument document, NativeRestorationFence? restoration)
    {
        if (restoration is not null)
            document["Restoration"] = new BsonDocument
            {
                ["RetiredNativeKey"] = restoration.RetiredNativeKey, ["RetiredIdentityDigest"] = restoration.RetiredIdentityDigest,
                ["RetiredNativeRevision"] = restoration.RetiredNativeRevision
            };
        return document;
    }

    /// <summary>Restores the complete versioned native intent without rebuilding it from runtime defaults.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation replays the actual persisted approval by scope.</remarks>
    internal static NativeApplyIntent ReadIntent(BsonDocument row)
    {
        if (!row["Version"].IsInt32 || !row["Key"].IsDocument || !row["LocalCatalogId"].IsGuid ||
            !row["TargetKind"].IsInt32 || !row["StableEntityId"].IsGuid || !row["FileEffect"].IsNull && !row["FileEffect"].IsDocument)
            throw InvalidStored();
        var file = row["FileEffect"].IsDocument ? row["FileEffect"].AsDocument : null;
        var restore = row["Restoration"];
        var sourceApproval = row["RegisteredSourceApprovalDigest"];
        if (!sourceApproval.IsNull && (!sourceApproval.IsString || !IsDigest(sourceApproval.AsString)))
            throw InvalidStored();
        if (file is not null && (!file["FileId"].IsGuid || !file["RelativePath"].IsString || !file["AcceptedSha256"].IsString ||
            !file["AcceptedSize"].IsInt64)) throw InvalidStored();
        if (!restore.IsNull && (!restore.IsDocument || !restore["RetiredNativeKey"].IsInt64 || !restore["RetiredIdentityDigest"].IsString ||
            !restore["RetiredNativeRevision"].IsInt64))
            throw InvalidStored();
        return new(row["Version"].AsInt32, ReadScope(row["Key"].AsDocument), row["LocalCatalogId"].AsGuid,
            (NativeEntityKind)row["TargetKind"].AsInt32, row["StableEntityId"].AsGuid, ReadRecord(row["Before"]), ReadRecord(row["Accepted"]),
            file is null ? null : new(file["FileId"].AsGuid, file["RelativePath"].AsString, NullableText(file["ExpectedBeforeSha256"]),
                file["AcceptedSha256"].AsString, file["AcceptedSize"].AsInt64), NullableLong(row["ExpectedNativeRevision"]),
            restore.IsNull ? null : new(restore["RetiredNativeKey"].AsInt64, restore["RetiredIdentityDigest"].AsString, restore["RetiredNativeRevision"].AsInt64),
            ReadConfiguration(row["Configuration"]), NullableText(sourceApproval));
    }

    /// <summary>Writes the exact native record with typed scalar and optional fields.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities retains typed before and accepted metadata.</remarks>
    private static BsonValue WriteRecord(NativeEntityRecord? record) => record is null ? BsonValue.Null : new BsonDocument
    {
        ["Kind"] = (int)record.Kind, ["NativeKey"] = record.NativeKey, ["Title"] = record.Title, ["Artist"] = record.Artist,
        ["Album"] = record.Album, ["AlbumArtist"] = record.AlbumArtist, ["AlbumNativeKey"] = LongOrNull(record.AlbumNativeKey),
        ["RelativeAudioPath"] = TextOrNull(record.RelativeAudioPath), ["Genre"] = record.Genre, ["Year"] = record.Year,
        ["TrackNumber"] = record.TrackNumber, ["DiscNumber"] = record.DiscNumber, ["DurationSeconds"] = record.DurationSeconds,
        ["IdentityDigest"] = record.IdentityDigest, ["Fields"] = new BsonArray(record.Fields.Select(static field => new BsonDocument
        {
            ["Name"] = field.Name, ["Kind"] = (int)field.Kind, ["Value"] = TextOrNull(field.Value)
        }))
    };

    /// <summary>Restores native IDs and metadata without coercing raw BSON types.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities distinguishes missing and incorrectly typed values in durable approvals.</remarks>
    private static NativeEntityRecord? ReadRecord(BsonValue value)
    {
        if (value.IsNull) return null;
        if (!value.IsDocument) throw InvalidStored();
        var row = value.AsDocument;
        if (!row["Kind"].IsInt32 || !row["NativeKey"].IsInt64 || !row["Title"].IsString || !row["Artist"].IsString ||
            !row["Album"].IsString || !row["AlbumArtist"].IsString || !row["Genre"].IsString || !row["Year"].IsInt32 ||
            !row["TrackNumber"].IsInt32 || !row["DiscNumber"].IsInt32 || !row["DurationSeconds"].IsDouble ||
            !row["IdentityDigest"].IsString || !row["Fields"].IsArray) throw InvalidStored();
        return new((NativeEntityKind)row["Kind"].AsInt32, row["NativeKey"].AsInt64, row["Title"].AsString, row["Artist"].AsString,
            row["Album"].AsString, row["AlbumArtist"].AsString, NullableLong(row["AlbumNativeKey"]), NullableText(row["RelativeAudioPath"]),
            row["Genre"].AsString, row["Year"].AsInt32, row["TrackNumber"].AsInt32, row["DiscNumber"].AsInt32, row["DurationSeconds"].AsDouble,
            row["IdentityDigest"].AsString, [.. row["Fields"].AsArray.Select(ReadField)]);
    }

    private static NativeField ReadField(BsonValue value)
    {
        if (!value.IsDocument || !value.AsDocument["Name"].IsString || !value.AsDocument["Kind"].IsInt32) throw InvalidStored();
        var field = value.AsDocument;
        return new(field["Name"].AsString, (NativeFieldKind)field["Kind"].AsInt32, NullableText(field["Value"]));
    }

    /// <summary>Writes the independently verified native and file outcome with its applicable transport cursor.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories retains the scope, outcome version and complete owning readback.</remarks>
    private static BsonDocument WriteVerification(NativeApplyVerification verification, NativeApplyCheckpoint checkpoint) => new()
    {
        ["Version"] = SchemaVersion, ["Operation"] = ScopeKey(verification.Operation), ["ApprovedIntentDigest"] = verification.ApprovedIntentDigest,
        ["Mutation"] = WriteMutation(verification.Mutation), ["File"] = WriteFileVerification(verification.File),
        ["Checkpoint"] = new BsonDocument
        {
            ["Route"] = (int)checkpoint.Route, ["RecipientInstanceId"] = checkpoint.RecipientInstanceId,
            ["SnapshotId"] = checkpoint.SnapshotId is { } snapshot ? new BsonValue(snapshot) : BsonValue.Null,
            ["ExpectedPosition"] = checkpoint.ExpectedPosition, ["Position"] = checkpoint.Position
        }
    };

    /// <summary>Persists independently observed physical ownership alongside the native values.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation retains provenance after interruption or same-value competing effects.</remarks>
    internal static BsonValue WriteMutation(NativeMutationReadback? native) => native is null ? BsonValue.Null : WithConfiguration(new()
    {
        ["NativeKey"] = native.NativeKey, ["TargetKind"] = (int)native.Kind, ["WasRemoved"] = native.WasRemoved,
        ["Record"] = WriteRecord(native.Record),
        ["OwningOperation"] = native.OwningOperation is { } operation ? ScopeKey(operation) : BsonValue.Null,
        ["OwningApprovalDigest"] = TextOrNull(native.OwningApprovalDigest)
    }, native.Configuration);

    /// <summary>Reads the original independent attribution without substituting the enclosing request identity.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation withholds acceptance for unsupported or altered provenance.</remarks>
    internal static NativeMutationReadback ReadMutation(BsonValue value)
    {
        if (!value.IsDocument) throw InvalidStored();
        var document = value.AsDocument;
        if (!document["NativeKey"].IsInt64 || !document["TargetKind"].IsInt32 || !document["WasRemoved"].IsBoolean ||
            !document["OwningOperation"].IsNull && !document["OwningOperation"].IsDocument) throw InvalidStored();
        return new(document["NativeKey"].AsInt64, (NativeEntityKind)document["TargetKind"].AsInt32,
            ReadRecord(document["Record"]), document["WasRemoved"].AsBoolean,
            document["OwningOperation"].IsDocument ? ReadScope(document["OwningOperation"].AsDocument) : null,
            NullableText(document["OwningApprovalDigest"]), ReadConfiguration(document["Configuration"]));
    }

    private static BsonValue WriteFileVerification(NativeApplyFileVerification? file) => file is null ? BsonValue.Null : new BsonDocument
    {
        ["Operation"] = file.Operation is { } operation ? ScopeKey(operation) : BsonValue.Null,
        ["FileId"] = file.FileId, ["RelativePath"] = file.RelativePath,
        ["Sha256"] = file.Sha256, ["Size"] = file.Size
    };

    private static NativeApplyFileVerification? ReadFileVerification(BsonValue value)
    {
        if (value.IsNull) return null;
        if (!value.IsDocument) throw InvalidStored();
        var file = value.AsDocument;
        if (!file["Operation"].IsDocument && !file["Operation"].IsNull || !file["FileId"].IsGuid || !file["RelativePath"].IsString ||
            !file["Sha256"].IsString || !file["Size"].IsInt64) throw InvalidStored();
        return new(file["Operation"].IsDocument ? ReadScope(file["Operation"].AsDocument) : null, file["FileId"].AsGuid, file["RelativePath"].AsString,
            file["Sha256"].AsString, file["Size"].AsInt64);
    }

    private static NativeApplyCheckpoint ReadCheckpoint(BsonDocument document)
    {
        var snapshot = document["SnapshotId"];
        if (!document["Route"].IsInt32 || !document["RecipientInstanceId"].IsGuid || !document["ExpectedPosition"].IsInt64 ||
            !document["Position"].IsInt64 || !snapshot.IsGuid && !snapshot.IsNull) throw InvalidStored();
        return new((NativeApplyRoute)document["Route"].AsInt32, document["RecipientInstanceId"].AsGuid, snapshot.IsGuid ? snapshot.AsGuid : null,
            document["ExpectedPosition"].AsInt64, document["Position"].AsInt64);
    }

    /// <summary>Maps the held competing versions using the exact role-owned conflict shape.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities preserves both operations and observed values without inferring unknown revisions.</remarks>
    private BsonDocument WriteConflict(NativeApplyConflict conflict, NativeApplyIntent approved)
    {
        var operations = new BsonArray { ScopeKey(conflict.Operation) };
        if (conflict.CompetingOperation is { } competing) operations.Add(ScopeKey(competing));
        return new BsonDocument
        {
            ["_id"] = ConflictKey(conflict.Operation, conflict.ConflictId), ["LibraryId"] = conflict.Operation.LibraryId,
            ["AgreementId"] = conflict.Operation.AgreementId, ["StableEntityId"] = approved.StableEntityId, ["ConflictId"] = conflict.ConflictId,
            ["Operation"] = ScopeKey(conflict.Operation), ["ApprovedIntentDigest"] = conflict.ApprovedIntentDigest,
            ["CompetingOperations"] = operations,
            ["CompetingOperation"] = conflict.CompetingOperation is { } key ? ScopeKey(key) : BsonValue.Null,
            ["BothNativeRevisions"] = new BsonArray { LongOrNull(conflict.ExpectedNativeRevision), LongOrNull(conflict.ObservedNativeRevision) },
            [isHost ? "NativeValues" : "BothValues"] = new BsonArray { WriteRecord(approved.Accepted), WriteRecord(conflict.ObservedNative?.Record) },
            ["ObservedNative"] = WriteMutation(conflict.ObservedNative), ["ObservedFile"] = WriteFileVerification(conflict.ObservedFile),
            ["ResolutionOperationId"] = BsonValue.Null, ["State"] = "Pending"
        };
    }

    private static BsonValue LongOrNull(long? value) => value is { } number ? new BsonValue(number) : BsonValue.Null;
    private static BsonValue TextOrNull(string? value) => value is not null ? new BsonValue(value) : BsonValue.Null;
    private static long? NullableLong(BsonValue value) => value.IsInt64 ? value.AsInt64 : value.IsNull ? null : throw InvalidStored();
    private static string? NullableText(BsonValue value) => value.IsString ? value.AsString : value.IsNull ? null : throw InvalidStored();
    private static InvalidDataException InvalidStored() => new("Unreadable native apply journal value.");

    private static NativeJournalResult<T> Invalid<T>(string code) => new(default, NativeJournalFailure.Invalid, code);
    private static NativeJournalResult<T> Conflict<T>(string code) => new(default, NativeJournalFailure.Conflict, code);
    private static NativeJournalResult<T> Unavailable<T>(string code) => new(default, NativeJournalFailure.Unavailable, code);
}
