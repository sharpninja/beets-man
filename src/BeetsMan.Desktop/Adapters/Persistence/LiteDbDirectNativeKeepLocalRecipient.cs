using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Native.Persistence;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

internal sealed record DirectNativeLocalResolutionWork(DirectNativeLocalResolutionOffer Offer, NativeLibraryBinding Binding,
    DirectPeerPublicIdentity Peer);

public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string DirectNativeLocalResolutionType = "DirectNativeMetadataKeepLocal";

    internal Task<Outcome<DirectNativeLocalResolutionWork>> ReadDirectNativeLocalChoiceAsync(KeepDirectNativeLocalMetadata command,
        Guid local, CancellationToken token) => OnLaneAsync(() => TransactPeerAgreement<DirectNativeLocalResolutionWork>(repository =>
        ReadDirectNativeLocalChoice(repository, command, local, token), token), token);

    internal Task<Outcome<DirectNativeLocalResolutionAdmission>> AdmitDirectNativeLocalChoiceAsync(KeepDirectNativeLocalMetadata command,
        Guid local, NativeEntityRecord observed, CancellationToken token) => OnLaneAsync(() => TransactPeerAgreement<DirectNativeLocalResolutionAdmission>(repository =>
    {
        var choice = ReadDirectNativeLocalChoice(repository, command, local, token);
        if (choice is not Outcome<DirectNativeLocalResolutionWork>.Success { Value: { Offer: var offer } })
            return NativeBaselineFailure<DirectNativeLocalResolutionWork, DirectNativeLocalResolutionAdmission>(choice);
        if (!DirectNativeKeepLocalEvidence.ExactValue(offer.LocalValue, observed))
            return DirectNativeResolutionChanged<DirectNativeLocalResolutionAdmission>();
        var key = DirectNativeLocalResolutionKey(offer.Expected);
        var rows = PendingRecords();
        if (rows.FindById(key) is { } existing)
        {
            if (!TryReadDirectNativeLocalOffer(existing, offer.Expected.Scope, out var saved) ||
                DirectNativeLocalResolutionJson.Digest(saved) != DirectNativeLocalResolutionJson.Digest(offer))
                return DirectNativeResolutionChanged<DirectNativeLocalResolutionAdmission>();
        }
        else
        {
            var expected = offer.Expected;
            rows.Insert(new BsonDocument
            {
                ["_id"] = key, ["LibraryId"] = expected.Scope.LibraryId, ["DirectAgreementId"] = expected.Scope.AgreementId,
                ["OriginInstanceId"] = local, ["OperationId"] = expected.ConflictId, ["SnapshotId"] = expected.Scope.BaselineSnapshotId,
                ["CommandType"] = DirectNativeLocalResolutionType, ["State"] = "Prepared", ["Offer"] = JsonSerializer.SerializeToUtf8Bytes(offer,
                    DirectNativeLocalResolutionJson.Default.DirectNativeLocalResolutionOffer)
            });
        }
        return new Outcome<DirectNativeLocalResolutionAdmission>.Success(new(offer.Expected.ConflictId, offer.Expected.IncomingOperationId,
            offer.Expected.IncomingPosition));
    }, token), token);

    internal Task<Outcome<DirectNativeLocalResolutionWork?>> ReadPendingDirectNativeLocalResolutionAsync(DirectNativeEditScope scope,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity author, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<DirectNativeLocalResolutionWork?>(repository =>
        {
            if (!DirectNativeEditDirection(scope, author, local) || ResolveDirectNativeEditBinding(repository, scope, local, author) is not { } admitted)
                return NativeEditDenied<DirectNativeLocalResolutionWork?>();
            var row = PendingRecords().Find(Query.EQ("DirectAgreementId", scope.AgreementId)).Where(row =>
                row["CommandType"].AsString == DirectNativeLocalResolutionType && row["State"].AsString == "Prepared" &&
                row["OriginInstanceId"].AsGuid == local.InstanceId && row["SnapshotId"].AsGuid == scope.BaselineSnapshotId).Take(2).ToArray();
            if (row.Length == 0)
                return new Outcome<DirectNativeLocalResolutionWork?>.Success(null);
            if (row.Length != 1 || !TryReadDirectNativeLocalOffer(row[0], scope, out var offer) || offer.Expected.LocalCatalogId != admitted.Binding.LocalCatalogId)
                return DirectNativeResolutionChanged<DirectNativeLocalResolutionWork?>();
            var current = ReadDirectNativeLocalChoice(repository,
                new(new(scope.AgreementId, offer.Expected.LocalCatalogId), offer.Expected), local.InstanceId, token);
            return current is Outcome<DirectNativeLocalResolutionWork>.Success { Value: var ready } &&
                DirectNativeLocalResolutionJson.Digest(offer) == DirectNativeLocalResolutionJson.Digest(ready.Offer)
                ? new Outcome<DirectNativeLocalResolutionWork?>.Success(ready) : DirectNativeResolutionChanged<DirectNativeLocalResolutionWork?>();
        }, token), token);

    internal Task<Outcome<bool>> CompleteDirectNativeLocalResolutionAsync(DirectNativeLocalResolutionOffer offer, DirectNativeLocalResolutionResult result,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity author, NativeEntityRecord? observed, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<bool>(repository =>
        {
            var expected = offer.Expected;
            var scope = expected.Scope;
            if (!DirectNativeKeepLocalEvidence.IsResult(offer, result) || !DirectNativeEditDirection(scope, author, local) ||
                ResolveDirectNativeEditBinding(repository, scope, local, author) is not { } authority || authority.Binding.LocalCatalogId != expected.LocalCatalogId)
                return NativeEditDenied<bool>();
            var rows = PendingRecords();
            var row = rows.FindById(DirectNativeLocalResolutionKey(expected));
            if (row is null || !TryReadDirectNativeLocalOffer(row, scope, out var saved) ||
                DirectNativeLocalResolutionJson.Digest(saved) != DirectNativeLocalResolutionJson.Digest(offer))
                return DirectNativeResolutionChanged<bool>();
            if (row["State"].AsString != "Prepared")
                return TryReadDirectNativeLocalResult(row, saved, out var prior) && DirectNativeLocalResolutionJson.Digest(prior) == DirectNativeLocalResolutionJson.Digest(result)
                    ? new Outcome<bool>.Success(true) : DirectNativeResolutionChanged<bool>();
            if (result.Status == DirectNativeLocalResolutionStatus.Superseded)
            {
                var current = ReadDirectNativeLocalChoice(repository, new(new(scope.AgreementId, expected.LocalCatalogId), expected), local.InstanceId, token);
                if (current is not Outcome<DirectNativeLocalResolutionWork>.Success { Value.Offer: var stillApproved } ||
                    DirectNativeLocalResolutionJson.Digest(offer) != DirectNativeLocalResolutionJson.Digest(stillApproved) ||
                    observed is null || !DirectNativeKeepLocalEvidence.ExactValue(offer.LocalValue, observed) || !SettleDirectNativeSupersession(rows, offer))
                    return DirectNativeResolutionChanged<bool>();
            }
            row["Result"] = JsonSerializer.SerializeToUtf8Bytes(result, DirectNativeLocalResolutionJson.Default.DirectNativeLocalResolutionResult);
            row["State"] = result.Status.ToString();
            return rows.Update(row) ? new Outcome<bool>.Success(true) : DirectNativeResolutionChanged<bool>();
        }, token), token);

    private bool SettleDirectNativeSupersession(ILiteCollection<BsonDocument> rows, DirectNativeLocalResolutionOffer offer)
    {
        var expected = offer.Expected;
        var scope = expected.Scope;
        var original = OriginalDirectNativeConflictKey(expected);
        var proof = new NativeApplyJournalStorage(database).SupersedeDirectMetadataConflict(original, expected.ConflictId,
            DirectNativeKeepLocalEvidence.AuthorOperation(expected));
        if (proof.Failure != NativeJournalFailure.None || !AdvanceNativeDesktopCheckpoint(original, new(NativeApplyRoute.DirectPeer,
                scope.RecipientInstanceId, scope.BaselineSnapshotId, expected.IncomingPosition - 1, expected.IncomingPosition)))
            return false;
        var receipt = rows.FindById(DirectNativeConflictReceiptId(original));
        if (receipt is null || !MatchesDirectNativeConflictReceipt(receipt, scope) || receipt["State"].AsString != "Prepared")
            return false;
        receipt["State"] = "Superseded";
        receipt["SupersessionConflictId"] = expected.ConflictId;
        return rows.Update(receipt);
    }

    private Outcome<DirectNativeLocalResolutionWork> ReadDirectNativeLocalChoice(DirectPeerAgreements repository, KeepDirectNativeLocalMetadata command,
        Guid local, CancellationToken token)
    {
        var expected = command.Expected;
        var reviewed = ReadDirectNativeMetadataConflicts(repository, command.Target, local, requireActiveConsent: true, token);
        if (reviewed is not Outcome<ImmutableArray<DirectNativeMetadataConflict>>.Success { Value: var conflicts })
            return NativeBaselineFailure<ImmutableArray<DirectNativeMetadataConflict>, DirectNativeLocalResolutionWork>(reviewed);
        if (conflicts.SingleOrDefault(conflict => conflict.Token == expected) is not { Local: { } localValue, ObservedNativeRevision: > 0 } held ||
            repository.Find(expected.Scope.AgreementId) is not { } agreement || ResolveDirectNativeCatalog(repository, command.Target, writable: true, token) is not
                Outcome<SelectedDirectNativeCatalog?>.Success { Value.Binding: { } binding } ||
            !TryFindDirectNativeAlbum(binding, localValue.AlbumNativeKey, out var album))
            return DirectNativeResolutionChanged<DirectNativeLocalResolutionWork>();
        var localResolution = new NativeReplicaOperationKey(expected.Scope.LibraryId, expected.Scope.AgreementId, local, expected.ConflictId);
        var opposite = new NativeApplyJournalStorage(database).Read(localResolution);
        if (opposite.Failure != NativeJournalFailure.None || opposite.Value is not null)
            return DirectNativeResolutionChanged<DirectNativeLocalResolutionWork>();
        var peer = agreement.Transcript.Initiator.InstanceId == local ? agreement.Transcript.Responder : agreement.Transcript.Initiator;
        var offer = new DirectNativeLocalResolutionOffer(1, expected, held.StableEntityId, album, held.ObservedNativeRevision!.Value, localValue);
        return peer.InstanceId == expected.Scope.AuthorInstanceId && DirectNativeKeepLocalEvidence.IsOffer(offer)
            ? new Outcome<DirectNativeLocalResolutionWork>.Success(new(offer, binding, peer)) : DirectNativeResolutionChanged<DirectNativeLocalResolutionWork>();
    }

    private static string DirectNativeLocalResolutionKey(DirectNativeMetadataConflictToken token) => DirectNativeLocalResolutionKey(token.Scope, token.ConflictId);

    private static string DirectNativeLocalResolutionKey(DirectNativeEditScope scope, Guid conflictId) =>
        $"native-direct-keep-local/{scope.LibraryId:N}/{scope.AgreementId:N}/{scope.RecipientInstanceId:N}/{conflictId:N}";

    private static bool TryReadDirectNativeLocalOffer(BsonDocument row, DirectNativeEditScope scope, out DirectNativeLocalResolutionOffer offer)
    {
        var saved = ReadDirectLocalResolution(row["Offer"], DirectNativeLocalResolutionJson.Default.DirectNativeLocalResolutionOffer);
        offer = saved!;
        return DirectNativeKeepLocalEvidence.IsOffer(saved) && saved!.Expected.Scope == scope &&
            row["_id"] == new BsonValue(DirectNativeLocalResolutionKey(saved.Expected)) && row["OperationId"] == new BsonValue(saved.Expected.ConflictId) &&
            row["LibraryId"] == new BsonValue(scope.LibraryId) && row["DirectAgreementId"] == new BsonValue(scope.AgreementId) &&
            row["OriginInstanceId"] == new BsonValue(scope.RecipientInstanceId) && row["SnapshotId"] == new BsonValue(scope.BaselineSnapshotId) &&
            row["CommandType"].AsString == DirectNativeLocalResolutionType;
    }

    private static T? ReadDirectLocalResolution<T>(BsonValue value, JsonTypeInfo<T> type) where T : class
    {
        if (!value.IsBinary)
            return null;
        try { return JsonSerializer.Deserialize(value.AsBinary, type); }
        catch (JsonException) { return null; }
    }

    private static bool TryReadDirectNativeLocalResult(BsonDocument row, DirectNativeLocalResolutionOffer offer, out DirectNativeLocalResolutionResult result)
    {
        var saved = ReadDirectLocalResolution(row["Result"], DirectNativeLocalResolutionJson.Default.DirectNativeLocalResolutionResult);
        result = saved!;
        return DirectNativeKeepLocalEvidence.IsResult(offer, saved) && string.Equals(row["State"].AsString, saved!.Status.ToString(), StringComparison.Ordinal);
    }
}
