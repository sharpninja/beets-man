using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Native.Persistence;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

internal sealed record DirectNativeAuthorChoice(NativeLibraryBinding Binding, NativeEntityRecord OriginalValue,
    long? CurrentRevision, NativeApprovedOperation? Approval, DirectNativeLocalResolutionResult? Receipt = null, bool RestoringRemovedItem = false);

public sealed partial class LiteDbDesktopPlaylistStore
{
    internal Task<Outcome<DirectNativeAuthorChoice>> PrepareDirectAuthorSupersessionAsync(DirectNativeLocalResolutionOffer offer,
        DirectPeerPublicIdentity author, DirectPeerPublicIdentity recipient, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<DirectNativeAuthorChoice>(repository =>
            PrepareDirectAuthorSupersession(repository, offer, author, recipient, token), token), token);

    internal Task<Outcome<DirectNativeLocalResolutionResult>> CompleteDirectAuthorSupersessionAsync(DirectNativeLocalResolutionOffer offer,
        DirectPeerPublicIdentity author, DirectPeerPublicIdentity recipient, NativeApplyVerification? verified, NativeEntityRecord? competing,
        CancellationToken token) => OnLaneAsync(() => TransactPeerAgreement<DirectNativeLocalResolutionResult>(repository =>
    {
        var checkedState = PrepareDirectAuthorSupersession(repository, offer, author, recipient, token);
        if (checkedState is not Outcome<DirectNativeAuthorChoice>.Success { Value: var choice })
            return NativeBaselineFailure<DirectNativeAuthorChoice, DirectNativeLocalResolutionResult>(checkedState);
        if (choice.Receipt is { } replay)
            return new Outcome<DirectNativeLocalResolutionResult>.Success(replay);
        var expected = offer.Expected;
        var scope = expected.Scope;
        var original = ReadNativeDelivery(scope.LibraryId, scope.AgreementId, scope.AuthorInstanceId, scope.RecipientInstanceId,
            expected.IncomingPosition, out var storage, token);
        if (original is not Outcome<NativeEditDelivery?>.Success { Value: { } delivered } || storage is not { } target)
            return DirectNativeResolutionChanged<DirectNativeLocalResolutionResult>();
        var journal = new NativeApplyJournalStorage(database);
        if (verified is not null)
        {
            if (choice.Approval is not { } approval || approval.Intent.Key != verified.Operation ||
                !string.Equals(approval.ApprovedIntentDigest, verified.ApprovedIntentDigest, StringComparison.Ordinal))
                return DirectNativeResolutionChanged<DirectNativeLocalResolutionResult>();
            var checkpoint = new NativeApplyCheckpoint(NativeApplyRoute.DirectPeer, scope.RecipientInstanceId, scope.BaselineSnapshotId,
                expected.IncomingPosition - 1, expected.IncomingPosition);
            var applied = journal.Commit(verified, checkpoint, (intent, outcome) => choice.RestoringRemovedItem
                ? RestoreDirectNativeAuthorMapping(choice.Binding, delivered, intent, verified.Mutation)
                : CommitDesktopNativeApplyMapping(intent, verified.Mutation, out _));
            if (applied.Failure != NativeJournalFailure.None)
                return NativeBaselineFailure<NativeApplyRecord, DirectNativeLocalResolutionResult>(NativeJournalOutcome(applied));
        }
        else if (choice.Approval is { } prepared)
        {
            if (!choice.RestoringRemovedItem && competing is not null && DirectNativeKeepLocalEvidence.ExactValue(competing, choice.OriginalValue) &&
                choice.CurrentRevision == delivered.AcceptedNativeRevision)
                return new Outcome<DirectNativeLocalResolutionResult>.DependencyFailure("direct-native-author-competition-unconfirmed", true);
            var observed = new NativeMutationReadback(competing?.NativeKey ?? choice.OriginalValue.NativeKey,
                choice.OriginalValue.Kind, competing, competing is null);
            var held = journal.HoldConflict(new(prepared.Intent.Key, expected.ConflictId, prepared.ApprovedIntentDigest, delivered.Approval.Intent.Key,
                observed, null, prepared.Intent.ExpectedNativeRevision, choice.CurrentRevision));
            if (held.Failure != NativeJournalFailure.None)
                return NativeBaselineFailure<NativeApplyRecord, DirectNativeLocalResolutionResult>(NativeJournalOutcome(held));
        }
        var result = new DirectNativeLocalResolutionResult(1, expected, DirectNativeLocalResolutionJson.Digest(offer),
            verified is null ? DirectNativeLocalResolutionStatus.Competing : DirectNativeLocalResolutionStatus.Superseded,
            verified is null ? choice.CurrentRevision : delivered.AcceptedNativeRevision + 1, verified, competing);
        if (!DirectNativeKeepLocalEvidence.IsResult(offer, result))
            return DirectNativeResolutionChanged<DirectNativeLocalResolutionResult>();
        target.Target["SupersessionResult"] = JsonSerializer.SerializeToUtf8Bytes(result, DirectNativeLocalResolutionJson.Default.DirectNativeLocalResolutionResult);
        return database.GetCollection<BsonDocument>(NativeEditOutboxCollection).Update(target.Row)
            ? new Outcome<DirectNativeLocalResolutionResult>.Success(result)
            : new Outcome<DirectNativeLocalResolutionResult>.DependencyFailure("direct-native-author-supersession-write-failed", true);
    }, token), token);

    internal Task<Outcome<bool>> VerifyDirectAuthorSupersessionAsync(DirectNativeSupersession proof, DirectPeerPublicIdentity author,
        DirectPeerPublicIdentity recipient, CancellationToken token) => OnLaneAsync(() => TransactPeerAgreement<bool>(repository =>
    {
        var scope = proof.Scope;
        if (!DirectNativeEditDirection(scope, author, recipient) || ResolveDirectNativeEditBinding(repository, scope, author, recipient) is null ||
            ReadNativeDelivery(scope.LibraryId, scope.AgreementId, scope.AuthorInstanceId, scope.RecipientInstanceId, proof.Position,
                out var target, token) is not Outcome<NativeEditDelivery?>.Success { Value: { } delivered } || target is not { } saved ||
            delivered.Key.OperationId != proof.OriginalOperationId || delivered.AcknowledgedNativeRevision is not null ||
            ReadAuthorSupersessionResult(saved.Target) is not { Status: DirectNativeLocalResolutionStatus.Superseded } result ||
            saved.Target["SupersessionOfferDigest"] != new BsonValue(result.OfferDigest) ||
            DirectNativeKeepLocalEvidence.Confirmation(result) != proof || !HasAppliedDirectAuthorSupersession(result, delivered))
            return NativeEditDenied<bool>();
        return new Outcome<bool>.Success(true);
    }, token), token);

    private Outcome<DirectNativeAuthorChoice> PrepareDirectAuthorSupersession(DirectPeerAgreements repository, DirectNativeLocalResolutionOffer offer,
        DirectPeerPublicIdentity author, DirectPeerPublicIdentity recipient, CancellationToken token)
    {
        if (!DirectNativeKeepLocalEvidence.IsOffer(offer))
            return NativeEditDenied<DirectNativeAuthorChoice>();
        var expected = offer.Expected;
        var scope = expected.Scope;
        if (!DirectNativeEditDirection(scope, author, recipient) || ResolveDirectNativeEditBinding(repository, scope, author, recipient) is not { } authority ||
            ReadNativeDelivery(scope.LibraryId, scope.AgreementId, scope.AuthorInstanceId, scope.RecipientInstanceId, expected.IncomingPosition,
                out var storage, token) is not Outcome<NativeEditDelivery?>.Success { Value: { } delivered } || storage is not { } target ||
            !MatchesOriginalDirectAuthorChoice(offer, authority.Binding, delivered))
            return NativeEditDenied<DirectNativeAuthorChoice>();
        var digest = DirectNativeLocalResolutionJson.Digest(offer);
        if (!target.Target["SupersessionOfferDigest"].IsNull && target.Target["SupersessionOfferDigest"] != new BsonValue(digest))
            return DirectNativeResolutionChanged<DirectNativeAuthorChoice>();
        var restoring = delivered.Readback.WasRemoved;
        var before = delivered.Readback.Record ?? delivered.Approval.Intent.Before!;
        if (delivered.AcceptedNativeRevision == long.MaxValue)
            return DirectNativeResolutionChanged<DirectNativeAuthorChoice>();
        if (ReadAuthorSupersessionResult(target.Target) is { } saved)
        {
            if (!DirectNativeKeepLocalEvidence.IsResult(offer, saved) || saved.Status == DirectNativeLocalResolutionStatus.Superseded &&
                !HasAppliedDirectAuthorSupersession(saved, delivered))
                return DirectNativeResolutionChanged<DirectNativeAuthorChoice>();
            return new Outcome<DirectNativeAuthorChoice>.Success(new(authority.Binding, before, saved.AuthorNativeRevision, null, saved, restoring));
        }
        if (!target.Target["SupersessionResult"].IsNull)
            return DirectNativeResolutionChanged<DirectNativeAuthorChoice>();
        if (target.Target["SupersessionOfferDigest"].IsNull)
        {
            target.Target["SupersessionOfferDigest"] = digest;
            if (!database.GetCollection<BsonDocument>(NativeEditOutboxCollection).Update(target.Row))
                return new Outcome<DirectNativeAuthorChoice>.DependencyFailure("direct-native-author-supersession-write-failed", true);
        }
        var owner = ReadDirectNativeEditMapping(authority.Binding, before.Kind, offer.StableEntityId);
        if (!OwnsOriginalDirectNativeResult(delivered, before, owner))
            return new Outcome<DirectNativeAuthorChoice>.Success(new(authority.Binding, before, owner?.LastObservedRevision, null,
                RestoringRemovedItem: restoring));
        var album = ReadDirectNativeEditMapping(authority.Binding, NativeEntityKind.Album, offer.StableAlbumId);
        if ((album is null) != (offer.StableAlbumId is null) || !string.Equals(before.RelativeAudioPath, offer.LocalValue.RelativeAudioPath, StringComparison.Ordinal))
            return DirectNativeResolutionChanged<DirectNativeAuthorChoice>();
        var operation = DirectNativeKeepLocalEvidence.AuthorOperation(expected);
        var chosen = restoring ? NativeMetadataReplicaValues.Translate(offer.LocalValue, null, null, album?.NativeKey, null) :
            DirectNativeKeepLocalEvidence.Translate(offer.LocalValue, before, album?.NativeKey);
        var intent = new NativeApplyIntent(1, operation, authority.Binding.LocalCatalogId, before.Kind, offer.StableEntityId,
            restoring ? null : before, chosen, null, restoring ? null : delivered.AcceptedNativeRevision);
        var pinned = new NativeApplyJournalStorage(database).Prepare(new(intent, NativeApprovalDigest.Compute(intent)), restoring
            ? _ => OwnsOriginalDirectNativeResult(delivered, before, ReadDirectNativeEditMapping(authority.Binding, before.Kind, offer.StableEntityId))
            : MatchesDesktopNativeApplyOwner);
        return pinned.Failure == NativeJournalFailure.None && pinned.Value is { State: NativeApplyState.Prepared } pending
            ? new Outcome<DirectNativeAuthorChoice>.Success(new(authority.Binding, before, delivered.AcceptedNativeRevision, pending.Approval,
                RestoringRemovedItem: restoring))
            : pinned.Failure == NativeJournalFailure.None ? DirectNativeResolutionChanged<DirectNativeAuthorChoice>() :
                NativeBaselineFailure<NativeApplyRecord, DirectNativeAuthorChoice>(NativeJournalOutcome(pinned));
    }

    private bool MatchesOriginalDirectAuthorChoice(DirectNativeLocalResolutionOffer offer, NativeLibraryBinding owner, NativeEditDelivery delivered)
    {
        var expected = offer.Expected;
        var intent = delivered.Approval.Intent;
        if (delivered.AcknowledgedNativeRevision is not null || delivered.Key.OperationId != expected.IncomingOperationId ||
            intent.LocalCatalogId != owner.LocalCatalogId || intent.StableEntityId != offer.StableEntityId || intent.TargetKind != offer.LocalValue.Kind ||
            !string.Equals(delivered.Approval.ApprovedIntentDigest, expected.AuthorApprovalDigest, StringComparison.Ordinal) ||
            !TryFindDirectNativeAlbum(owner, intent.Before?.AlbumNativeKey, out var before) ||
            !TryFindDirectNativeAlbum(owner, delivered.Readback.Record?.AlbumNativeKey, out var after))
            return false;
        var frame = new DirectNativeEditFrame(expected.Scope, delivered, before, after);
        return IsDirectNativeEditFrame(frame) && string.Equals(DirectNativeEditJson.Fingerprint(frame), expected.AuthoredFrameDigest, StringComparison.Ordinal);
    }

    private static bool OwnsOriginalDirectNativeResult(NativeEditDelivery original, NativeEntityRecord before, NativeEntityKey? owner) =>
        owner is not null && owner.LastObservedRevision == original.AcceptedNativeRevision && owner.NativeKey == before.NativeKey &&
        string.Equals(owner.NativeIdentityDigest, before.IdentityDigest, StringComparison.OrdinalIgnoreCase);

    /// <summary>Replaces only the exact retired local native placement after the author independently created its reviewed successor.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation keeps the stable Item and listener references while independently reserving the fresh physical key.</remarks>
    private string? RestoreDirectNativeAuthorMapping(NativeLibraryBinding binding, NativeEditDelivery original, NativeApplyIntent intent,
        NativeMutationReadback verified)
    {
        if (!original.Readback.WasRemoved || original.Approval.Intent is not { TargetKind: NativeEntityKind.Item, Before: { } retired, Accepted: null } ||
            intent is not { TargetKind: NativeEntityKind.Item, Before: null, Accepted: not null, FileEffect: null } ||
            verified is not { WasRemoved: false, Record: { } restored } ||
            string.Equals(restored.IdentityDigest, retired.IdentityDigest, StringComparison.Ordinal) ||
            intent.StableEntityId != original.Approval.Intent.StableEntityId || intent.LocalCatalogId != binding.LocalCatalogId ||
            !OwnsOriginalDirectNativeResult(original, retired, ReadDirectNativeEditMapping(binding, intent.TargetKind, intent.StableEntityId)))
            return "native-apply-owner-key-conflict";
        var keys = database.GetCollection<BsonDocument>(NativeEntityKeys);
        var replacement = new NativeEntityKey(intent.Key.LibraryId, intent.TargetKind, intent.StableEntityId, binding.LocalCatalogId,
            restored.NativeKey, original.AcceptedNativeRevision + 1, restored.IdentityDigest);
        var exclusivelyOwned = restored.NativeKey == retired.NativeKey
            ? OwnsReassignedDirectNativeKey(keys, replacement) : CheckNativeMappingOwner(keys, replacement, current: null) is null;
        return exclusivelyOwned && keys.Update(WriteNativeKey(replacement)) ? null : "native-apply-owner-key-conflict";
    }

    /// <summary>Allows a stock-allocated numeric key to recur only under its exact prior stable Item reservation.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract isolates numeric placement from the new independently verified creation identity.</remarks>
    private static bool OwnsReassignedDirectNativeKey(ILiteCollection<BsonDocument> keys, NativeEntityKey restored)
    {
        var owners = keys.Find(Query.EQ("NativeKey", restored.NativeKey)).Where(row =>
            NativeBaselineGuid(row["LibraryId"], restored.LibraryId) && NativeBaselineGuid(row["LocalCatalogId"], restored.LocalCatalogId) &&
            RegisteredRevocationText(row, "EntityKind", nameof(NativeEntityKind.Item))).Take(2).ToArray();
        return owners is [var reserved] && reserved["_id"].Equals(NativeEntityKeyId(restored.LibraryId, restored.EntityKind, restored.StableEntityId)) &&
            ReadNativeKey(reserved) is { } known && known.StableEntityId == restored.StableEntityId;
    }

    private bool HasAppliedDirectAuthorSupersession(DirectNativeLocalResolutionResult result, NativeEditDelivery original)
    {
        var expected = result.Expected;
        var scope = expected.Scope;
        var key = DirectNativeKeepLocalEvidence.AuthorOperation(expected);
        var applied = new NativeApplyJournalStorage(database).Read(key);
        return applied.Failure == NativeJournalFailure.None && applied.Value is { State: NativeApplyState.Applied, Verification: { } own } entry &&
            entry.Checkpoint == new NativeApplyCheckpoint(NativeApplyRoute.DirectPeer, scope.RecipientInstanceId, scope.BaselineSnapshotId,
                expected.IncomingPosition - 1, expected.IncomingPosition) && result.AuthorVerification is { Mutation.Record: { } record } verification &&
            own.Operation == verification.Operation && string.Equals(own.ApprovedIntentDigest, verification.ApprovedIntentDigest, StringComparison.Ordinal) &&
            own.Mutation.Record is { } actual && DirectNativeKeepLocalEvidence.ExactValue(actual, record) &&
            (original.Readback.WasRemoved
                ? entry.Approval.Intent.Before is null && entry.Approval.Intent.Accepted is not null &&
                    original.Approval.Intent.Before is { } retired && !string.Equals(actual.IdentityDigest, retired.IdentityDigest, StringComparison.Ordinal) &&
                    result.AuthorNativeRevision == original.AcceptedNativeRevision + 1
                : result.AuthorNativeRevision == (entry.Approval.Intent.ExpectedNativeRevision ?? 0) + 1);
    }

    private static DirectNativeLocalResolutionResult? ReadAuthorSupersessionResult(BsonDocument target) =>
        ReadDirectLocalResolution(target["SupersessionResult"], DirectNativeLocalResolutionJson.Default.DirectNativeLocalResolutionResult);
}
