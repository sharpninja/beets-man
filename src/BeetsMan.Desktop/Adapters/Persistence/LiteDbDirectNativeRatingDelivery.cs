using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string DirectNativeRatingReceiptType = "DirectNativeRatingReceipt";
    private const string DirectNativeRatingAcknowledged = "DirectRatingAcknowledgment";

    /// <summary>Reads one immutable post-baseline rating under the exact selected author and mutually authenticated recipient.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment and ac-durable-reconciliation surface only approved, contiguous, completed app rating effects.</remarks>
    internal Task<Outcome<NativeRatingDelivery?>> ReadNextDirectNativeRatingAsync(DirectNativeEditScope scope, long through,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity authenticatedRecipient, CancellationToken token,
        DirectNativeRatingSupersession? supersession = null) =>
        OnLaneAsync(() => TransactPeerAgreement<NativeRatingDelivery?>(repository =>
        {
            if (through < 0 || !DirectNativeEditDirection(scope, local, authenticatedRecipient) ||
                ResolveDirectNativeEditBinding(repository, scope, local, authenticatedRecipient) is not { } current)
                return NativeEditDenied<NativeRatingDelivery?>();
            var ratings = NativeRatingDeliveries(scope.LibraryId, scope.AgreementId, scope.AuthorInstanceId);
            var newest = ratings.Select(item => item.Delivery.Position).DefaultIfEmpty().Max();
            if (through > newest || ratings.Any(item => item.Delivery.Position <= through && !HasDirectNativeRatingSettlement(scope, item)))
                return new Outcome<NativeRatingDelivery?>.Conflict("direct-native-rating-position-changed", newest);
            var latest = through == 0 ? null : ratings.Single(item => item.Delivery.Position == through);
            if (latest is null && supersession is not null || latest is not null && ReadProvenDirectNativeRatingSupersession(latest.Row, scope,
                latest.Delivery.Position, latest.Delivery.Operation.OperationId, NativeRatingDeliveryProtocol.Digest(latest.Delivery), author: true) != supersession)
                return new Outcome<NativeRatingDelivery?>.Conflict("direct-native-rating-position-changed", newest);
            if (through == newest)
                return new Outcome<NativeRatingDelivery?>.Success(null);
            var next = ratings.Single(item => item.Delivery.Position == through + 1).Delivery;
            return MatchesDirectNativeRatingDelivery(scope, next) && next.AuthorCatalogId == current.Binding.LocalCatalogId
                ? new Outcome<NativeRatingDelivery?>.Success(next) : NativeEditDenied<NativeRatingDelivery?>();
        }, token), token);

    /// <summary>Reopens the exact accepted rating residue and its original acknowledgment after a connection interruption.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume does not synthesize acknowledgments from the inherited native baseline.</remarks>
    internal Task<Outcome<DirectNativeRatingProgress>> ReadDirectNativeRatingProgressAsync(DirectNativeEditScope scope, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity authenticatedAuthor, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<DirectNativeRatingProgress>(repository =>
        {
            if (!DirectNativeEditDirection(scope, authenticatedAuthor, local) ||
                ResolveDirectNativeEditBinding(repository, scope, local, authenticatedAuthor) is not { } authority)
                return NativeEditDenied<DirectNativeRatingProgress>();
            return ReadDirectNativeRatingProgress(scope, authority.Binding.LocalCatalogId);
        }, token), token);

    /// <summary>Accepts one isolated app-owned rating and durable acknowledgment or records the competing state.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation never writes beets metadata or queues a new author echo on inbound effects.</remarks>
    internal async Task<Outcome<DirectNativeRatingAck>> ApplyDirectNativeRatingAsync(DirectNativeEditScope scope, NativeRatingDelivery delivery,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity authenticatedAuthor, CancellationToken token)
    {
        var applied = await OnLaneAsync(() => TransactPeerAgreement<DirectNativeRatingResult>(repository =>
        {
            if (!MatchesDirectNativeRatingDelivery(scope, delivery) || !DirectNativeEditDirection(scope, authenticatedAuthor, local) ||
                ResolveDirectNativeEditBinding(repository, scope, local, authenticatedAuthor) is not { } authority)
                return NativeEditDenied<DirectNativeRatingResult>();
            if (authority.IsBaselineSource && !MatchesDirectRatingReceiverCatalog(scope, authenticatedAuthor.InstanceId, delivery.AuthorCatalogId))
                return NativeEditDenied<DirectNativeRatingResult>();

            var id = DirectNativeRatingReceiptKey(scope, delivery.Operation.OperationId);
            var receipts = PendingRecords();
            var digest = NativeRatingDeliveryProtocol.Digest(delivery);
            var progress = ReadDirectNativeRatingProgress(scope, authority.Binding.LocalCatalogId);
            if (progress is not Outcome<DirectNativeRatingProgress>.Success { Value: var committed })
                return NativeBaselineFailure<DirectNativeRatingProgress, DirectNativeRatingResult>(progress);
            if (receipts.FindById(id) is { } saved)
            {
                if (!MatchesDirectNativeRatingReceipt(saved, scope, authority.Binding.LocalCatalogId) || saved["Position"].AsInt64 != delivery.Position ||
                    !RegisteredRevocationText(saved, "IntentDigest", digest))
                    return new Outcome<DirectNativeRatingResult>.Conflict("direct-native-rating-original-changed", committed.ThroughPosition);
                if (RegisteredRevocationText(saved, "State", "Held"))
                    return new Outcome<DirectNativeRatingResult>.Success(new(null, committed.ThroughPosition));
                if (RegisteredRevocationText(saved, "State", "Superseded"))
                    return new Outcome<DirectNativeRatingResult>.Conflict("direct-native-rating-original-superseded", committed.ThroughPosition);
                return RegisteredRevocationText(saved, "State", "Accepted") && committed.ThroughPosition >= delivery.Position
                    ? new Outcome<DirectNativeRatingResult>.Success(new(new(scope, delivery.Position, delivery.Operation.OperationId, digest), committed.ThroughPosition)) :
                        new Outcome<DirectNativeRatingResult>.Conflict("direct-native-rating-receipt-unavailable", committed.ThroughPosition);
            }
            if (committed.ThroughPosition == long.MaxValue || delivery.Position != committed.ThroughPosition + 1 || DirectRatingScopeRows(scope)
                    .Any(row => row["Position"].AsInt64 == delivery.Position))
                return new Outcome<DirectNativeRatingResult>.Conflict("direct-native-rating-position-changed", committed.ThroughPosition);

            var before = ReadAcceptedNativeTrackRating(scope.LibraryId, delivery.StableTrackId);
            var mapping = ReadDirectNativeEditMapping(authority.Binding, NativeEntityKind.Item, delivery.StableTrackId);
            if (mapping is null)
                return new Outcome<DirectNativeRatingResult>.Conflict("direct-native-rating-owner-unavailable", committed.ThroughPosition);
            var localScope = scope with { AuthorInstanceId = scope.RecipientInstanceId, RecipientInstanceId = scope.AuthorInstanceId };
            var localWork = NativeRatingDeliveries(scope.LibraryId, scope.AgreementId, scope.RecipientInstanceId).Any(item =>
                item.Delivery.StableTrackId == delivery.StableTrackId && !HasDirectNativeRatingSettlement(localScope, item));
            var held = before != delivery.Before || localWork;
            var row = WriteDirectNativeRatingReceipt(scope, delivery, authority.Binding.LocalCatalogId, digest, held, before);
            if (held)
            {
                receipts.Insert(row);
                return new Outcome<DirectNativeRatingResult>.Success(new(null, committed.ThroughPosition));
            }
            SaveAcceptedNativeTrackRating(scope.LibraryId, delivery.StableTrackId, delivery.Accepted);
            var advance = mapping with { LastObservedRevision = Math.Max(mapping.LastObservedRevision, delivery.Accepted.AcceptedTrackRevision) };
            if (!database.GetCollection<BsonDocument>(NativeEntityKeys).Update(WriteNativeKey(advance)))
                return new Outcome<DirectNativeRatingResult>.DependencyFailure("direct-native-rating-owner-unavailable", true);
            receipts.Insert(row);
            return new Outcome<DirectNativeRatingResult>.Success(new(new(scope, delivery.Position, delivery.Operation.OperationId, digest), delivery.Position));
        }, token), token).ConfigureAwait(false);
        return applied is Outcome<DirectNativeRatingResult>.Success { Value: var result }
            ? result.Acknowledgment is { } acknowledgment ? new Outcome<DirectNativeRatingAck>.Success(acknowledgment) :
                new Outcome<DirectNativeRatingAck>.Conflict("direct-native-rating-conflict-held", result.Position)
            : NativeBaselineFailure<DirectNativeRatingResult, DirectNativeRatingAck>(applied);
    }

    /// <summary>Retains the current authenticated recipient's original rating acknowledgment against the actual local delivery.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation permits an unchanged replay without extending the author position.</remarks>
    internal Task<Outcome<bool>> AcknowledgeDirectNativeRatingAsync(DirectNativeRatingAck ack, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity authenticatedRecipient, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<bool>(repository =>
        {
            var scope = ack.Scope;
            if (ack.Position <= 0 || ack.OperationId == Guid.Empty || !DirectNativeEditDirection(scope, local, authenticatedRecipient) ||
                ResolveDirectNativeEditBinding(repository, scope, local, authenticatedRecipient) is not { } authority)
                return NativeEditDenied<bool>();
            var entries = NativeRatingDeliveries(scope.LibraryId, scope.AgreementId, scope.AuthorInstanceId);
            var original = entries.SingleOrDefault(item => item.Delivery.Position == ack.Position && item.Delivery.Operation.OperationId == ack.OperationId);
            if (original is null || !original.Row[RatingSupersessionField].IsNull || !MatchesDirectNativeRatingDelivery(scope, original.Delivery) ||
                original.Delivery.AuthorCatalogId != authority.Binding.LocalCatalogId ||
                !string.Equals(NativeRatingDeliveryProtocol.Digest(original.Delivery), ack.DeliveryDigest, StringComparison.Ordinal) ||
                entries.Any(item => item.Delivery.Position < ack.Position && !HasDirectNativeRatingSettlement(scope, item)))
                return new Outcome<bool>.Conflict("direct-native-rating-ack-mismatch", null);
            var recorded = original.Row[DirectNativeRatingAcknowledged];
            if (!recorded.IsNull)
                return recorded.IsString && string.Equals(recorded.AsString, ack.DeliveryDigest, StringComparison.Ordinal)
                    ? new Outcome<bool>.Success(true) : new Outcome<bool>.Conflict("direct-native-rating-ack-changed", null);
            original.Row[DirectNativeRatingAcknowledged] = ack.DeliveryDigest;
            return PendingRecords().Update(original.Row) ? new Outcome<bool>.Success(true) :
                new Outcome<bool>.DependencyFailure("direct-native-rating-ack-unavailable", true);
        }, token), token);

    /// <summary>Computes contiguous receipt progress from independently accepted local effects bound to the same active snapshot.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories uses no synthetic baseline or approval for a held effect.</remarks>
    private Outcome<DirectNativeRatingProgress> ReadDirectNativeRatingProgress(DirectNativeEditScope scope, Guid localCatalog)
    {
        var receipts = DirectRatingScopeRows(scope).Where(row => RegisteredRevocationText(row, "State", "Accepted") || RegisteredRevocationText(row, "State", "Superseded"))
            .OrderBy(row => row["Position"].AsInt64).ToArray();
        DirectNativeRatingProgress progress = new(0, null);
        foreach (var row in receipts)
        {
            if (!MatchesDirectNativeRatingReceipt(row, scope, localCatalog) || row["Position"].AsInt64 != progress.ThroughPosition + 1)
                return InvalidDirectNativeRatingProgress();
            var position = row["Position"].AsInt64;
            var operation = row["OperationId"].AsGuid;
            var digest = row["IntentDigest"].AsString;
            if (RegisteredRevocationText(row, "State", "Superseded"))
            {
                if (ReadProvenDirectNativeRatingSupersession(row, scope, position, operation, digest, author: false) is not { } proof)
                    return InvalidDirectNativeRatingProgress();
                progress = new(position, null, proof);
            }
            else
            {
                if (!row[RatingSupersessionField].IsNull)
                    return InvalidDirectNativeRatingProgress();
                progress = new(position, new(scope, position, operation, digest));
            }
        }
        return new Outcome<DirectNativeRatingProgress>.Success(progress);
    }

    private static Outcome<DirectNativeRatingProgress> InvalidDirectNativeRatingProgress() =>
        new Outcome<DirectNativeRatingProgress>.DependencyFailure("direct-native-rating-receipt-unavailable", false);

    private IEnumerable<BsonDocument> DirectRatingScopeRows(DirectNativeEditScope scope) => PendingRecords()
        .Find(Query.And(Query.EQ("LibraryId", scope.LibraryId), Query.EQ("AgreementId", scope.AgreementId), Query.EQ("OriginInstanceId", scope.AuthorInstanceId)))
        .Where(row => RegisteredRevocationText(row, "CommandType", DirectNativeRatingReceiptType));

    private bool MatchesDirectRatingReceiverCatalog(DirectNativeEditScope scope, Guid author, Guid catalog)
    {
        var receipt = database.GetCollection<BsonDocument>("direct_peer_admissions").FindById($"{author:N}:{scope.BaselineSnapshotId:N}");
        return receipt is not null && receipt["Result"].IsDocument && NativeBaselineGuid(receipt["Result"]["ReceiverCatalogId"], catalog);
    }

    private static bool MatchesDirectNativeRatingDelivery(DirectNativeEditScope scope, NativeRatingDelivery delivery) =>
        scope.IsValid() && NativeRatingDeliveryProtocol.IsValid(delivery) && delivery.Operation.LibraryId == scope.LibraryId &&
        delivery.Operation.AgreementId == scope.AgreementId && delivery.Operation.OriginInstanceId == scope.AuthorInstanceId &&
        delivery.RecipientInstanceId == scope.RecipientInstanceId && delivery.SnapshotId == scope.BaselineSnapshotId &&
        delivery.AgreementRevision == scope.AgreementRevision && string.Equals(delivery.ScopeDigest, scope.ScopeDigest, StringComparison.Ordinal);

    private static bool MatchesDirectNativeRatingReceipt(BsonDocument row, DirectNativeEditScope scope, Guid localCatalog) =>
        RegisteredRevocationText(row, "CommandType", DirectNativeRatingReceiptType) && NativeBaselineGuid(row["LibraryId"], scope.LibraryId) &&
        NativeBaselineGuid(row["AgreementId"], scope.AgreementId) && NativeBaselineGuid(row["OriginInstanceId"], scope.AuthorInstanceId) &&
        NativeBaselineGuid(row["RecipientInstanceId"], scope.RecipientInstanceId) && NativeBaselineGuid(row["SnapshotId"], scope.BaselineSnapshotId) &&
        NativeBaselineGuid(row["LocalCatalogId"], localCatalog) && row["Position"].IsInt64 && row["Position"].AsInt64 > 0 &&
        row["OperationId"].IsGuid && row["OperationId"].AsGuid != Guid.Empty && row["IntentDigest"].IsString && IsNativeDigest(row["IntentDigest"].AsString) &&
        ReadPersistedNativeRating(row["OriginalRating"], NativeRatingDeliveryJson.Default.NativeRatingDelivery) is { } original &&
        MatchesDirectNativeRatingDelivery(scope, original) && original.Operation.OperationId == row["OperationId"].AsGuid &&
        original.Position == row["Position"].AsInt64 && RegisteredRevocationText(row, "IntentDigest", NativeRatingDeliveryProtocol.Digest(original));

    private static bool HasExactDirectNativeRatingAcknowledgment(NativeRatingDeliveryRow item) =>
        RegisteredRevocationText(item.Row, DirectNativeRatingAcknowledged, NativeRatingDeliveryProtocol.Digest(item.Delivery));

    private static BsonDocument WriteDirectNativeRatingReceipt(DirectNativeEditScope scope, NativeRatingDelivery delivery, Guid localCatalog,
        string digest, bool held, NativeAcceptedTrackRating? observed) => new()
    {
        ["_id"] = DirectNativeRatingReceiptKey(scope, delivery.Operation.OperationId), ["CommandType"] = DirectNativeRatingReceiptType,
        ["State"] = held ? "Held" : "Accepted", ["LibraryId"] = scope.LibraryId, ["AgreementId"] = scope.AgreementId,
        ["OriginInstanceId"] = scope.AuthorInstanceId, ["OperationId"] = delivery.Operation.OperationId, ["RecipientInstanceId"] = scope.RecipientInstanceId,
        ["SnapshotId"] = scope.BaselineSnapshotId, ["LocalCatalogId"] = localCatalog, ["Position"] = delivery.Position, ["IntentDigest"] = digest,
        ["OriginalRating"] = JsonSerializer.Serialize(delivery, NativeRatingDeliveryJson.Default.NativeRatingDelivery),
        ["ObservedRating"] = observed is { } rating ? new BsonDocument { ["Rating"] = rating.Rating is { } star ? new BsonValue(star) : BsonValue.Null,
            ["AcceptedTrackRevision"] = rating.AcceptedTrackRevision } : BsonValue.Null
    };

    private static string DirectNativeRatingReceiptKey(DirectNativeEditScope scope, Guid operation) =>
        $"direct-native-rating/{scope.LibraryId:N}/{scope.AgreementId:N}/{scope.AuthorInstanceId:N}/{operation:N}";

    private sealed record DirectNativeRatingResult(DirectNativeRatingAck? Acknowledgment, long Position);
}
