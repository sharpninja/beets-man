using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Native.Persistence;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore : IDirectNativeMetadataConflictReader
{
    /// <inheritdoc />
    Task<Outcome<ImmutableArray<DirectNativeMetadataConflict>>> IDirectNativeMetadataConflictReader.ReadAsync(DirectPeerCatalogTarget target,
        Guid localInstanceId, bool requireActiveConsent, CancellationToken token) => OnLaneAsync(() => TransactPeerAgreement<ImmutableArray<DirectNativeMetadataConflict>>(
        repository => ReadDirectNativeMetadataConflicts(repository, target, localInstanceId, requireActiveConsent, token), token), token);

    private Outcome<ImmutableArray<DirectNativeMetadataConflict>> ReadDirectNativeMetadataConflicts(DirectPeerAgreements repository,
        DirectPeerCatalogTarget target, Guid localInstanceId, bool requireActiveConsent, CancellationToken token)
    {
        var authority = ResolveDirectNativeCatalog(repository, target, writable: false, token);
        if (authority is not Outcome<SelectedDirectNativeCatalog?>.Success { Value: var admitted })
            return NativeBaselineFailure<SelectedDirectNativeCatalog?, ImmutableArray<DirectNativeMetadataConflict>>(authority);
        if (admitted is null || admitted.LocalInstanceId != localInstanceId || repository.Find(target.AgreementId) is not { } agreement)
            return new Outcome<ImmutableArray<DirectNativeMetadataConflict>>.Invalid([new("direct-native-conflict-scope-invalid")]);
        if (requireActiveConsent && !agreement.IsActive)
            return new Outcome<ImmutableArray<DirectNativeMetadataConflict>>.Conflict("direct-peer-agreement-revoked", agreement.Revision);

        var transcript = agreement.Transcript;
        var author = localInstanceId == transcript.Initiator.InstanceId ? transcript.Responder.InstanceId : transcript.Initiator.InstanceId;
        var approvedRevision = agreement.IsActive ? agreement.Revision : agreement.Revision - 1;
        var scope = new DirectNativeEditScope(admitted.Binding.LibraryId, target.AgreementId, admitted.SnapshotId, author, localInstanceId,
            approvedRevision, agreement.TermsDigest);
        return ReadHeldDirectNativeMetadata(scope, admitted.Binding, agreement.IsActive, requireActiveConsent, token);
    }

    private Outcome<ImmutableArray<DirectNativeMetadataConflict>> ReadHeldDirectNativeMetadata(DirectNativeEditScope scope,
        NativeLibraryBinding binding, bool activeConsent, bool requireCurrentRevision, CancellationToken token)
    {
        var operations = PendingRecords().Find(Query.And(Query.EQ("DirectAgreementId", scope.AgreementId), Query.EQ("CommandType", DirectNativeEditReceiptType),
            Query.EQ("SnapshotId", scope.BaselineSnapshotId), Query.EQ("State", nameof(NativeApplyState.Prepared))));
        var journal = new NativeApplyJournalStorage(database);
        var reviews = ImmutableArray.CreateBuilder<DirectNativeMetadataConflict>();
        foreach (var row in operations)
        {
            token.ThrowIfCancellationRequested();
            if (!MatchesDirectNativeConflictReceipt(row, scope))
                return DirectNativeConflictEvidenceUnavailable();
            var operationId = row["OperationId"].AsGuid;
            var key = new NativeReplicaOperationKey(scope.LibraryId, scope.AgreementId, scope.AuthorInstanceId, operationId);
            var saved = journal.Read(key);
            if (saved.Failure != NativeJournalFailure.None || saved.Value is not { } entry || entry.Approval.Intent.LocalCatalogId != binding.LocalCatalogId ||
                !string.Equals(entry.Approval.ApprovedIntentDigest, row["RecipientApprovalDigest"].AsString, StringComparison.Ordinal))
                return DirectNativeConflictEvidenceUnavailable();
            if (entry.State == NativeApplyState.Prepared)
                continue;
            if (entry.State != NativeApplyState.Conflict || BuildDirectNativeConflict(scope, entry, row, operationId, activeConsent) is not { } review ||
                reviews.Any(existing => existing.Token.ConflictId == review.Token.ConflictId || existing.Token.IncomingPosition == review.Token.IncomingPosition))
                return DirectNativeConflictEvidenceUnavailable();
            if (requireCurrentRevision)
            {
                var owner = ReadDirectNativeEditMapping(binding, review.Kind, review.StableEntityId);
                if (owner?.LastObservedRevision != review.ObservedNativeRevision || owner is not null &&
                    (review.Base is not { } original || original.NativeKey != owner.NativeKey ||
                     !string.Equals(original.IdentityDigest, owner.NativeIdentityDigest, StringComparison.OrdinalIgnoreCase)))
                    return new Outcome<ImmutableArray<DirectNativeMetadataConflict>>.Conflict("direct-native-conflict-version-changed", owner?.LastObservedRevision);
            }
            reviews.Add(review);
        }
        return new Outcome<ImmutableArray<DirectNativeMetadataConflict>>.Success(reviews.ToImmutable());
    }

    private DirectNativeMetadataConflict? BuildDirectNativeConflict(DirectNativeEditScope scope, NativeApplyRecord entry, BsonDocument row,
        Guid operationId, bool activeConsent)
    {
        var intent = entry.Approval.Intent;
        var position = row["Position"].AsInt64;
        if (entry.Conflict is not { ObservedNative: { } observed, ObservedFile: null } held || held.Operation != intent.Key ||
            held.ExpectedNativeRevision != intent.ExpectedNativeRevision || !NativeMetadataReplicaValues.IsCatalogOnlyIntent(intent) ||
            observed.NativeKey <= 0 || observed.Kind != intent.TargetKind || observed.WasRemoved != (observed.Record is null) ||
            observed.Record is { } local && (local.NativeKey != observed.NativeKey || local.Kind != observed.Kind) ||
            entry.State != NativeApplyState.Resolved && !HasDirectNativeHeldCursor(scope, position - 1))
            return null;
        var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(held, DirectNativeConflictEvidenceJson.Default.NativeApplyConflict)));
        var pin = new DirectNativeMetadataConflictToken(held.ConflictId, scope, intent.LocalCatalogId, operationId, position,
            row["SourceFrameDigest"].AsString, row["OriginalApprovalDigest"].AsString, entry.Approval.ApprovedIntentDigest, digest);
        var choice = PendingRecords().FindById(DirectNativeLocalResolutionKey(pin));
        var state = DirectNativeConflictReviewState.Available;
        DirectNativeLocalResolutionResult? competing = null;
        if (choice is not null && TryReadDirectNativeLocalOffer(choice, scope, out var offer) && offer.Expected == pin)
        {
            if (TryReadDirectNativeLocalResult(choice, offer, out var result) && result.Status == DirectNativeLocalResolutionStatus.Competing)
            {
                competing = result;
                state = DirectNativeConflictReviewState.AuthorCompeting;
            }
            else if (RegisteredRevocationText(choice, "State", "Prepared"))
                state = DirectNativeConflictReviewState.AwaitingAuthor;
        }
        else if (entry.State == NativeApplyState.Conflict && new NativeApplyJournalStorage(database)
                .Read(new(scope.LibraryId, scope.AgreementId, scope.RecipientInstanceId, held.ConflictId)) is
                { Failure: NativeJournalFailure.None, Value.State: NativeApplyState.Prepared })
            state = DirectNativeConflictReviewState.KeepPeerPrepared;
        return new(pin, intent.StableEntityId, intent.TargetKind, position - 1, held.ExpectedNativeRevision, held.ObservedNativeRevision,
            intent.Before, observed.Record, intent.Accepted, activeConsent, competing, state);
    }

    private bool HasDirectNativeHeldCursor(DirectNativeEditScope scope, long expected)
    {
        var cursor = database.GetCollection<BsonDocument>("direct_peer_checkpoints").FindById($"{scope.AgreementId:N}:{scope.AuthorInstanceId:N}");
        return cursor is not null && cursor["LibraryId"] == new BsonValue(scope.LibraryId) && cursor["AgreementId"] == new BsonValue(scope.AgreementId) &&
            cursor["OriginInstanceId"] == new BsonValue(scope.AuthorInstanceId) && cursor["ActiveSnapshotId"] == new BsonValue(scope.BaselineSnapshotId) &&
            cursor["ThroughSequence"].IsInt64 && cursor["ThroughSequence"].AsInt64 == expected;
    }

    private static bool MatchesDirectNativeConflictReceipt(BsonDocument row, DirectNativeEditScope scope) =>
        row["LibraryId"] == new BsonValue(scope.LibraryId) && row["OriginInstanceId"] == new BsonValue(scope.AuthorInstanceId) &&
        row["RecipientInstanceId"] == new BsonValue(scope.RecipientInstanceId) && row["OperationId"].IsGuid && row["OperationId"].AsGuid != Guid.Empty &&
        row["Position"].IsInt64 && row["Position"].AsInt64 > 0 && row["SourceFrameDigest"].IsString && IsNativeDigest(row["SourceFrameDigest"].AsString) &&
        row["RecipientApprovalDigest"].IsString && IsNativeDigest(row["RecipientApprovalDigest"].AsString) &&
        row["OriginalApprovalDigest"].IsString && IsNativeDigest(row["OriginalApprovalDigest"].AsString) &&
        row["_id"] == new BsonValue(PlaylistOperationKey(new(scope.AuthorInstanceId, row["OperationId"].AsGuid), scope.AgreementId));

    private static Outcome<ImmutableArray<DirectNativeMetadataConflict>> DirectNativeConflictEvidenceUnavailable() =>
        new Outcome<ImmutableArray<DirectNativeMetadataConflict>>.DependencyFailure("direct-native-conflict-evidence-unavailable", false);
}

/// <summary>Hashes the exact held scope and independently observed value for a reviewed choice.</summary>
[JsonSerializable(typeof(NativeApplyConflict))]
internal sealed partial class DirectNativeConflictEvidenceJson : JsonSerializerContext;
