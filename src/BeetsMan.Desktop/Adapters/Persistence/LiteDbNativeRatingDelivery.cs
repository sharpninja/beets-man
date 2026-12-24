using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string NativeRatingDeliveryField = "RatingDelivery";
    private const string NativeRatingRegisteredAcknowledged = "RegisteredRatingAcknowledgment";

    /// <summary>Queues one immutable sidecar effect with its exact author outbox position in the accepted local transaction.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-003#ac-rating-batch and FR-LIBRARYREPLICA-001#ac-durable-reconciliation restrict delivery to completed approved work.</remarks>
    private bool QueueSelectedNativeRating(BsonDocument row, LibraryBatchScope scope, NativeTrackRatingSelection selection,
        NativeAcceptedTrackRating? before, NativeAcceptedTrackRating accepted, Guid operation)
    {
        if (selection.AgreementId is not { } agreement)
            return true;
        var grant = database.GetCollection<BsonDocument>(NativeReplicaBindings)
            .FindById(NativeReplicaEnrollmentId(scope.LibraryId, agreement));
        if (ReadNativeOutboxAgreement(grant, scope.LibraryId) is not { } enrollment || enrollment.LocalCatalogId != selection.Track.LocalCatalogId ||
            enrollment.RecipientInstanceId == scope.OriginInstanceId || selection.SnapshotId is not { } snapshot)
            return false;

        var existing = NativeRatingDeliveries(scope.LibraryId, agreement, scope.OriginInstanceId);
        var previousPosition = existing.Select(item => item.Delivery.Position).DefaultIfEmpty().Max();
        if (previousPosition == long.MaxValue || existing.LongLength != previousPosition)
            return false;
        var predecessor = before is null ? null : existing.Where(item => item.Delivery.StableTrackId == selection.Track.StableTrackId &&
            (item.Delivery.Accepted == before || ReadRegisteredRatingAcknowledgment(item.Row)?.Accepted == before))
            .OrderByDescending(item => item.Delivery.Position).FirstOrDefault()?.Delivery.Operation.OperationId;
        var delivery = new NativeRatingDelivery(1, new(scope.LibraryId, agreement, scope.OriginInstanceId, operation), selection.Track.LocalCatalogId,
            snapshot, enrollment.RecipientInstanceId, selection.Track.StableTrackId, previousPosition + 1, enrollment.ApprovalRevision, enrollment.ScopeDigest,
            before, accepted, predecessor);
        if (!NativeRatingDeliveryProtocol.IsValid(delivery))
            return false;
        row["AgreementId"] = agreement;
        row[NativeRatingDeliveryField] = JsonSerializer.Serialize(delivery, NativeRatingDeliveryJson.Default.NativeRatingDelivery);
        return true;
    }

    /// <summary>Reopens the next completed rating and delegates only to the current approved Registered Host.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment refuses rating disclosure to stale or foreign scopes.</remarks>
    internal Task<Outcome<NativeRatingDelivery?>> ReadRegisteredNativeRatingOutboundAsync(RegisteredNativeEditAuthority requested, CancellationToken token) =>
        OnLaneAsync<NativeRatingDelivery?>(() =>
        {
            var scope = CheckRegisteredNativeEditAuthority(requested);
            if (scope is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var authority })
                return NativeBaselineFailure<RegisteredNativeEditAuthority, NativeRatingDelivery?>(scope);
            var current = NextRegisteredRatingAuthor(authority);
            if (current is null)
                return new Outcome<NativeRatingDelivery?>.Success(null);
            return MatchesRegisteredRatingAuthority(current.Delivery, authority) ? new Outcome<NativeRatingDelivery?>.Success(current.Delivery) :
                new Outcome<NativeRatingDelivery?>.Conflict("registered-native-rating-scope-changed", authority.Position);
        }, token);

    /// <summary>Commits the exact original delivery acknowledgment after the Host transaction succeeds.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation preserves the first acknowledged nullable rating and source scope across restarts.</remarks>
    internal Task<Outcome<bool>> AcknowledgeRegisteredNativeRatingAsync(RegisteredNativeEditAuthority requested, NativeRatingDelivery sent,
        RegisteredNativeRatingReceipt accepted, CancellationToken token) =>
        OnLaneAsync(() => Transact(() =>
        {
            var scope = CheckRegisteredNativeEditAuthority(requested);
            return scope is Outcome<RegisteredNativeEditAuthority>.Success { Value: var authority }
                ? AcknowledgeRegisteredNativeRating(authority, sent, accepted)
                : NativeBaselineFailure<RegisteredNativeEditAuthority, bool>(scope);
        }, token), token);

    /// <summary>Consumes one approved Host rating without duplicating local authored effects or overwriting an independently competing value.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation shares the Host cursor transaction and prevents native rating echo.</remarks>
    private Outcome<bool> ApplyRegisteredNativeRatingPublication(RegisteredNativeEditAuthority authority, RegisteredNativeRatingPublication publication)
    {
        var author = publication.Author;
        var receipt = publication.Receipt;
        if (!NativeRatingDeliveryProtocol.IsReceipt(author, receipt))
            return new Outcome<bool>.Invalid([new("registered-native-rating-publication-invalid")]);
        if (RegisteredRatingWasResolved(authority, receipt.HostPosition, receipt.Operation.OperationId))
            return new Outcome<bool>.Success(true);
        if (receipt.Operation.OriginInstanceId == authority.Recipient)
        {
            var acknowledged = AcknowledgeRegisteredNativeRating(authority, author, receipt);
            if (acknowledged is not Outcome<bool>.Success)
                return acknowledged;
        }

        var library = authority.Access.Enrollment.LibraryId;
        var mapping = ReadDirectNativeEditMapping(authority.Binding, NativeEntityKind.Item, receipt.StableTrackId);
        if (mapping is null)
            return new Outcome<bool>.Conflict("registered-native-rating-owner-unavailable", authority.Position);
        var current = ReadAcceptedNativeTrackRating(library, receipt.StableTrackId);
        var own = receipt.Operation.OriginInstanceId == authority.Recipient;
        if (own && current != author.Accepted)
            return current is not null && current.AcceptedTrackRevision >= author.Accepted.AcceptedTrackRevision
                ? new Outcome<bool>.Success(true) : new Outcome<bool>.Conflict("registered-native-rating-author-effect-changed", authority.Position);
        if (!own && current != publication.HostBefore)
            return HoldRegisteredRatingPublication(authority, receipt.StableTrackId, publication);
        if (current == receipt.Accepted)
            return new Outcome<bool>.Success(true);

        SaveAcceptedNativeTrackRating(library, mapping.StableEntityId, receipt.Accepted);
        var revised = mapping with { LastObservedRevision = Math.Max(mapping.LastObservedRevision, receipt.Accepted.AcceptedTrackRevision) };
        return database.GetCollection<BsonDocument>(NativeEntityKeys).Update(WriteNativeKey(revised))
            ? new Outcome<bool>.Success(true) : new Outcome<bool>.DependencyFailure("registered-native-rating-owner-unavailable", true);
    }

    /// <summary>Matches and retains one acknowledged local receipt, including cases where the original HTTP response was lost.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories keeps original and independently accepted authority distinct.</remarks>
    private Outcome<bool> AcknowledgeRegisteredNativeRating(RegisteredNativeEditAuthority authority, NativeRatingDelivery sent,
        RegisteredNativeRatingReceipt accepted)
    {
        if (!MatchesRegisteredRatingAuthority(sent, authority) || !NativeRatingDeliveryProtocol.IsReceipt(sent, accepted))
            return new Outcome<bool>.Conflict("registered-native-rating-receipt-mismatch", authority.Position);
        var key = sent.Operation;
        var found = NativeRatingDeliveries(key.LibraryId, key.AgreementId, key.OriginInstanceId).SingleOrDefault(item =>
            item.Delivery.Position == sent.Position && item.Delivery.Operation == key);
        if (found is null || !found.Row[RegisteredRatingSupersededField].IsNull ||
            !string.Equals(NativeRatingDeliveryProtocol.Digest(found.Delivery), accepted.SourceDigest, StringComparison.Ordinal))
            return new Outcome<bool>.Conflict("registered-native-rating-receipt-mismatch", authority.Position);
        if (ReadRegisteredRatingAcknowledgment(found.Row) is { } prior)
            return prior == accepted ? new Outcome<bool>.Success(true) : new Outcome<bool>.Conflict("registered-native-rating-receipt-changed", authority.Position);
        found.Row[NativeRatingRegisteredAcknowledged] = JsonSerializer.Serialize(accepted, NativeRatingDeliveryJson.Default.RegisteredNativeRatingReceipt);
        return PendingRecords().Update(found.Row) ? new Outcome<bool>.Success(true) :
            new Outcome<bool>.DependencyFailure("registered-native-rating-receipt-write-failed", true);
    }

    private static bool MatchesRegisteredRatingAuthority(NativeRatingDelivery delivery, RegisteredNativeEditAuthority authority) =>
        delivery.Operation.LibraryId == authority.Access.Enrollment.LibraryId && delivery.Operation.AgreementId == authority.Access.Enrollment.AgreementId &&
        delivery.Operation.OriginInstanceId == authority.Recipient && delivery.RecipientInstanceId == authority.Host &&
        delivery.AuthorCatalogId == authority.Access.LocalCatalogId && delivery.SnapshotId == authority.Access.SnapshotId &&
        delivery.AgreementRevision == authority.Access.Enrollment.AgreementRevision &&
        string.Equals(delivery.ScopeDigest, authority.Access.Enrollment.ScopeDigest, StringComparison.Ordinal);

    /// <summary>Reads only exact finalized authored rating slots and refuses malformed or substituted evidence.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories preserves contiguous author positions and scope.</remarks>
    private NativeRatingDeliveryRow[] NativeRatingDeliveries(Guid library, Guid agreement, Guid author)
    {
        var rows = PendingRecords().Find(Query.And(Query.EQ("LibraryId", library), Query.EQ("OriginInstanceId", author), Query.EQ("AgreementId", agreement)))
            .Where(row => RegisteredRevocationText(row, "CommandType", SelectedNativeTrackRatingType)).Select(row =>
            {
                var delivery = ReadPersistedNativeRating(row[NativeRatingDeliveryField], NativeRatingDeliveryJson.Default.NativeRatingDelivery);
                if (!NativeRatingDeliveryProtocol.IsValid(delivery) || delivery!.Operation.LibraryId != library || delivery.Operation.AgreementId != agreement ||
                    delivery.Operation.OriginInstanceId != author || !NativeBaselineGuid(row["OperationId"], delivery.Operation.OperationId) ||
                    !RegisteredRevocationText(row, "State", "Accepted"))
                    throw new IOException("Invalid persisted native rating delivery.");
                return new NativeRatingDeliveryRow(row, delivery);
            }).OrderBy(item => item.Delivery.Position).ToArray();
        if (rows.Where((item, index) => item.Delivery.Position != index + 1L).Any())
            throw new IOException("Invalid authored native rating position.");
        return rows;
    }

    private static RegisteredNativeRatingReceipt? ReadRegisteredRatingAcknowledgment(BsonDocument row) =>
        ReadPersistedNativeRating(row[NativeRatingRegisteredAcknowledged], NativeRatingDeliveryJson.Default.RegisteredNativeRatingReceipt);

    private static T? ReadPersistedNativeRating<T>(BsonValue value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) where T : class
    {
        if (value.IsNull)
            return null;
        if (!value.IsString)
            throw new IOException("Invalid native rating evidence.");
        try { return JsonSerializer.Deserialize(value.AsString, type) ?? throw new IOException("Invalid native rating evidence."); }
        catch (System.Text.Json.JsonException error) { throw new IOException("Invalid native rating evidence.", error); }
    }

    private sealed record NativeRatingDeliveryRow(BsonDocument Row, NativeRatingDelivery Delivery);
}
