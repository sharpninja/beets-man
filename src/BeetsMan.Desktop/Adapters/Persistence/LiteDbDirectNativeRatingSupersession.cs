using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string RatingAuthorChoiceType = "DirectNativeRatingAuthorResolution";
    private const string RatingSupersessionField = "DirectRatingSupersession";

    internal Task<Outcome<DirectNativeRatingResolutionOffer?>> ReadPendingDirectNativeRatingResolutionAsync(DirectNativeEditScope scope,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity author, CancellationToken token) => OnLaneAsync(() =>
        TransactPeerAgreement<DirectNativeRatingResolutionOffer?>(repository =>
        {
            if (!DirectNativeEditDirection(scope, author, local) || ResolveDirectNativeEditBinding(repository, scope, local, author) is not { } owner)
                return NativeEditDenied<DirectNativeRatingResolutionOffer?>();
            var held = ReadHeldDirectNativeRating(scope, owner.Binding, active: true);
            if (held is not Outcome<HeldDirectNativeRating?>.Success found)
                return NativeBaselineFailure<HeldDirectNativeRating?, DirectNativeRatingResolutionOffer?>(held);
            if (found.Value is not { Review.ReviewState: DirectNativeConflictReviewState.AwaitingAuthor } selected)
                return new Outcome<DirectNativeRatingResolutionOffer?>.Success(null);
            return ReadApprovedDirectNativeRatingOffer(selected) is { } offer
                ? new Outcome<DirectNativeRatingResolutionOffer?>.Success(offer) : StaleRatingChoice<DirectNativeRatingResolutionOffer?>();
        }, token), token);

    internal Task<Outcome<DirectNativeRatingResolutionResult>> ConfirmDirectNativeRatingResolutionAsAuthorAsync(DirectNativeRatingResolutionOffer offer,
        DirectPeerPublicIdentity author, DirectPeerPublicIdentity recipient, CancellationToken token) => OnLaneAsync(() =>
        TransactPeerAgreement<DirectNativeRatingResolutionResult>(repository =>
        {
            var expected = offer.Expected;
            var scope = expected.Scope;
            if (!DirectNativeRatingResolutionJson.IsOffer(offer) || !DirectNativeEditDirection(scope, author, recipient) ||
                ResolveDirectNativeEditBinding(repository, scope, author, recipient) is not { } owner ||
                owner.IsBaselineSource && !MatchesDirectRatingReceiverCatalog(scope, recipient.InstanceId, expected.LocalCatalogId))
                return NativeEditDenied<DirectNativeRatingResolutionResult>();

            var rows = PendingRecords();
            var key = AuthorRatingResolutionKey(scope, expected.Position);
            if (rows.FindById(key) is { } saved)
                return ReadDirectNativeRatingAuthorEvidence(saved, scope, expected.Position) is { } replay && DirectNativeRatingResolutionJson.Matches(offer, replay)
                    ? new Outcome<DirectNativeRatingResolutionResult>.Success(replay) : StaleRatingChoice<DirectNativeRatingResolutionResult>();
            var entries = NativeRatingDeliveries(scope.LibraryId, scope.AgreementId, scope.AuthorInstanceId);
            var original = entries.SingleOrDefault(item => item.Delivery.Position == expected.Position &&
                item.Delivery.Operation.OperationId == expected.OriginalOperationId);
            if (original is null || original.Delivery.StableTrackId != expected.StableTrackId || !MatchesDirectNativeRatingDelivery(scope, original.Delivery) ||
                original.Delivery.AuthorCatalogId != owner.Binding.LocalCatalogId || !original.Row[DirectNativeRatingAcknowledged].IsNull ||
                !original.Row[RatingSupersessionField].IsNull ||
                !string.Equals(NativeRatingDeliveryProtocol.Digest(original.Delivery), expected.DeliveryDigest, StringComparison.Ordinal) ||
                entries.Any(item => item.Delivery.Position < expected.Position && !HasDirectNativeRatingSettlement(scope, item)) ||
                ReadDirectNativeEditMapping(owner.Binding, NativeEntityKind.Item, expected.StableTrackId) is not { } mapping)
                return StaleRatingChoice<DirectNativeRatingResolutionResult>();

            var before = ReadDirectNativeRatingConflictOwner(owner.Binding, mapping);
            var unchanged = before.Accepted == original.Delivery.Accepted;
            if (unchanged)
            {
                var written = WriteResolvedDirectNativeRating(owner.Binding, mapping, expected.Local.Accepted);
                if (written is not Outcome<DirectNativeRatingConflictOwner>.Success verified)
                    return NativeBaselineFailure<DirectNativeRatingConflictOwner, DirectNativeRatingResolutionResult>(written);
                before = verified.Value;
            }
            var result = new DirectNativeRatingResolutionResult(1, offer.ResolutionOperationId, expected, DirectNativeRatingResolutionJson.Digest(offer),
                unchanged ? DirectNativeRatingResolutionState.AuthorSuperseded : DirectNativeRatingResolutionState.Competing, before);
            rows.Insert(new BsonDocument
            {
                ["_id"] = key, ["CommandType"] = RatingAuthorChoiceType, ["LibraryId"] = scope.LibraryId, ["AgreementId"] = scope.AgreementId,
                ["OriginInstanceId"] = scope.AuthorInstanceId, ["OperationId"] = offer.ResolutionOperationId, ["Position"] = expected.Position,
                ["Result"] = JsonSerializer.Serialize(result, DirectNativeRatingResolutionJson.Default.DirectNativeRatingResolutionResult)
            });
            if (unchanged)
            {
                original.Row[RatingSupersessionField] = JsonSerializer.Serialize(DirectNativeRatingResolutionJson.Confirmation(result),
                    DirectNativeRatingResolutionJson.Default.DirectNativeRatingSupersession);
                if (!rows.Update(original.Row))
                    return new Outcome<DirectNativeRatingResolutionResult>.DependencyFailure("direct-native-rating-resolution-unavailable", true);
            }
            return new Outcome<DirectNativeRatingResolutionResult>.Success(result);
        }, token), token);

    internal Task<Outcome<bool>> CompleteDirectNativeRatingResolutionAsync(DirectNativeRatingResolutionOffer offer, DirectNativeRatingResolutionResult result,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity author, CancellationToken token) => OnLaneAsync(() =>
        TransactPeerAgreement<bool>(repository =>
        {
            var expected = offer.Expected;
            var scope = expected.Scope;
            if (!DirectNativeRatingResolutionJson.Matches(offer, result) || !DirectNativeEditDirection(scope, author, local) ||
                ResolveDirectNativeEditBinding(repository, scope, local, author) is not { } owner || owner.Binding.LocalCatalogId != expected.LocalCatalogId)
                return NativeEditDenied<bool>();
            var rows = PendingRecords();
            var choiceRow = rows.FindById(DirectNativeRatingChoiceKey(scope, offer.ResolutionOperationId));
            var choice = choiceRow is null ? null : ReadDirectNativeRatingChoice(choiceRow, scope, offer.ResolutionOperationId);
            if (choice is null || choiceRow is null || choice.Expected != expected || choice.Choice != DirectNativeMetadataChoice.KeepLocal)
                return StaleRatingChoice<bool>();
            if (ReadDirectNativeRatingAuthorResult(choiceRow) is { } prior)
                return prior == result ? new Outcome<bool>.Success(true) : StaleRatingChoice<bool>();
            if (ReadHeldDirectNativeRating(scope, owner.Binding, active: true) is not Outcome<HeldDirectNativeRating?>.Success { Value: { } held } ||
                ReadApprovedDirectNativeRatingOffer(held, requireCurrent: result.State == DirectNativeRatingResolutionState.AuthorSuperseded) != offer)
                return StaleRatingChoice<bool>();
            if (result.State == DirectNativeRatingResolutionState.AuthorSuperseded)
            {
                held.Row["State"] = "Superseded";
                held.Row[RatingSupersessionField] = JsonSerializer.Serialize(DirectNativeRatingResolutionJson.Confirmation(result),
                    DirectNativeRatingResolutionJson.Default.DirectNativeRatingSupersession);
            }
            choiceRow["State"] = result.State.ToString();
            choiceRow["Payload"] = JsonSerializer.Serialize(choice with { State = result.State },
                DirectNativeRatingResolutionJson.Default.DirectNativeRatingResolutionReceipt);
            choiceRow["AuthorResult"] = JsonSerializer.Serialize(result, DirectNativeRatingResolutionJson.Default.DirectNativeRatingResolutionResult);
            return rows.Update(held.Row) && rows.Update(choiceRow) ? new Outcome<bool>.Success(true) :
                new Outcome<bool>.DependencyFailure("direct-native-rating-resolution-unavailable", true);
        }, token), token);

    private DirectNativeRatingResolutionOffer? ReadApprovedDirectNativeRatingOffer(HeldDirectNativeRating held, bool requireCurrent = true)
    {
        if (!held.Row["RatingResolutionOperationId"].IsGuid)
            return null;
        var operation = held.Row["RatingResolutionOperationId"].AsGuid;
        var now = held.Review.Token;
        var row = PendingRecords().FindById(DirectNativeRatingChoiceKey(now.Scope, operation));
        if (row is null || ReadDirectNativeRatingChoice(row, now.Scope, operation) is not
            { State: DirectNativeRatingResolutionState.AwaitingAuthor, Choice: DirectNativeMetadataChoice.KeepLocal } approved)
            return null;
        var offer = new DirectNativeRatingResolutionOffer(1, operation, approved.Expected);
        if (!requireCurrent)
            now = now with { Local = approved.Expected.Local };
        return now == approved.Expected && DirectNativeRatingResolutionJson.IsOffer(offer) ? offer : null;
    }

    private bool HasDirectNativeRatingSettlement(DirectNativeEditScope scope, NativeRatingDeliveryRow row) =>
        HasExactDirectNativeRatingAcknowledgment(row) && row.Row[RatingSupersessionField].IsNull ||
        row.Row[DirectNativeRatingAcknowledged].IsNull && ReadProvenDirectNativeRatingSupersession(row.Row, scope, row.Delivery.Position,
            row.Delivery.Operation.OperationId, NativeRatingDeliveryProtocol.Digest(row.Delivery), author: true) is not null;

    private DirectNativeRatingSupersession? ReadProvenDirectNativeRatingSupersession(BsonDocument row, DirectNativeEditScope scope, long position,
        Guid operation, string deliveryDigest, bool author)
    {
        var proof = ReadPersistedNativeRating(row[RatingSupersessionField], DirectNativeRatingResolutionJson.Default.DirectNativeRatingSupersession);
        if (proof is null || proof.Scope != scope || proof.Position != position || proof.OriginalOperationId != operation ||
            !string.Equals(proof.DeliveryDigest, deliveryDigest, StringComparison.Ordinal) || proof.ResolutionOperationId == Guid.Empty)
            return null;
        var key = author ? AuthorRatingResolutionKey(scope, position) : DirectNativeRatingChoiceKey(scope, proof.ResolutionOperationId);
        var stored = PendingRecords().FindById(key);
        if (stored is null)
            return null;
        var accepted = author ? ReadDirectNativeRatingAuthorEvidence(stored, scope, position) :
            ReadDirectNativeRatingChoice(stored, scope, proof.ResolutionOperationId) is { State: DirectNativeRatingResolutionState.AuthorSuperseded }
                ? ReadDirectNativeRatingAuthorResult(stored) : null;
        return accepted is { State: DirectNativeRatingResolutionState.AuthorSuperseded } &&
            DirectNativeRatingResolutionJson.Matches(new(1, proof.ResolutionOperationId, accepted.Expected), accepted) &&
            DirectNativeRatingResolutionJson.Confirmation(accepted) == proof ? proof : null;
    }

    private static string AuthorRatingResolutionKey(DirectNativeEditScope scope, long position) => FormattableString.Invariant(
        $"direct-native-rating-author-choice/{scope.LibraryId:N}/{scope.AgreementId:N}/{scope.BaselineSnapshotId:N}/{scope.AuthorInstanceId:N}/{scope.RecipientInstanceId:N}/{position}");

    private static DirectNativeRatingResolutionResult? ReadDirectNativeRatingAuthorEvidence(BsonDocument row, DirectNativeEditScope scope, long position) =>
        RegisteredRevocationText(row, "CommandType", RatingAuthorChoiceType) && RegisteredRevocationText(row, "_id", AuthorRatingResolutionKey(scope, position)) &&
        NativeBaselineGuid(row["LibraryId"], scope.LibraryId) && NativeBaselineGuid(row["AgreementId"], scope.AgreementId) &&
        NativeBaselineGuid(row["OriginInstanceId"], scope.AuthorInstanceId) && row["Position"].IsInt64 && row["Position"].AsInt64 == position &&
        ReadPersistedNativeRating(row["Result"], DirectNativeRatingResolutionJson.Default.DirectNativeRatingResolutionResult) is { } result &&
        result.Expected.Scope == scope && result.Expected.Position == position && NativeBaselineGuid(row["OperationId"], result.ResolutionOperationId) ? result : null;

    private static DirectNativeRatingResolutionResult? ReadDirectNativeRatingAuthorResult(BsonDocument row) =>
        ReadPersistedNativeRating(row["AuthorResult"], DirectNativeRatingResolutionJson.Default.DirectNativeRatingResolutionResult);
}
