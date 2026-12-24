using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Host.Adapters.Persistence;

public sealed partial class LiteDbHostPlaylistStore
{
    private const string RegisteredNativeRatingDeliveryType = "RegisteredNativeRating";
    private const string RegisteredNativeRatingFeedKind = "NativeRating";

    /// <summary>Applies one registered Desktop's original accepted sidecar rating against the scoped owning Host Item.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-003#ac-track-rating and TR-RECORDS-ARCH-001#ac-litedb-repositories commit the accepted rating, exact replay and one ordered publication atomically.</remarks>
    Task<HostOutcome<RegisteredNativeRatingReceipt>> IHostRegisteredNativeEditStore.SubmitRegisteredNativeRatingAsync(Guid library, AuthenticatedHostInstance caller,
        SubmitRegisteredNativeRating submission, CancellationToken token) =>
        ExecuteAsync<RegisteredNativeRatingReceipt>(_ => AcceptRegisteredNativeRating(library, caller, submission), token);

    /// <summary>Validates author order, before state and authority before finalizing the registered sidecar effect.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation independently verifies original author and Host accepted revisions.</remarks>
    private HostOutcome<RegisteredNativeRatingReceipt> AcceptRegisteredNativeRating(Guid library, AuthenticatedHostInstance caller,
        SubmitRegisteredNativeRating submission)
    {
        if (submission is not { Access: { Enrollment: { } enrollment } access, Rating: { } rating } ||
            !NativeRatingDeliveryProtocol.IsValid(rating) || caller.LibraryId != library || enrollment.LibraryId != library ||
            rating.Operation.LibraryId != library || rating.Operation.OriginInstanceId != caller.InstanceId ||
            rating.Operation.AgreementId != enrollment.AgreementId || rating.AuthorCatalogId != access.LocalCatalogId ||
            rating.SnapshotId != access.SnapshotId || rating.AgreementRevision != enrollment.AgreementRevision ||
            !string.Equals(rating.ScopeDigest, enrollment.ScopeDigest, StringComparison.Ordinal))
            return new HostOutcome<RegisteredNativeRatingReceipt>.Rejected("registered-native-rating-submission-invalid");

        var approved = CheckRegisteredNativeEditAccess(access, caller);
        if (approved is not HostOutcome<bool>.Success)
            return approved.PropagateFailure<RegisteredNativeRatingReceipt>();
        var pin = ReadNativeBaselinePin(enrollment, access.SnapshotId, caller);
        if (pin is not HostOutcome<HostNativeBaselinePin?>.Success { Value.Scope.OriginInstanceId: var host } || rating.RecipientInstanceId != host)
            return new HostOutcome<RegisteredNativeRatingReceipt>.Forbidden();

        var origin = new HostOperationKey(caller.InstanceId, rating.Operation.OperationId);
        var receipts = database.GetCollection<BsonDocument>("operation_receipts");
        var id = OperationId(origin);
        if (receipts.FindById(id) is { } replay)
        {
            var prior = ReadRegisteredRatingPublication(replay);
            return prior is not null && NativeRatingDeliveryProtocol.IsReceipt(rating, prior.Receipt)
                ? new HostOutcome<RegisteredNativeRatingReceipt>.Success(prior.Receipt) :
                    new HostOutcome<RegisteredNativeRatingReceipt>.Rejected("registered-native-rating-operation-reused", Conflict: true);
        }

        var scoped = RegisteredRatingAuthorSlots(receipts, rating.Operation);
        if (scoped is null)
            return new HostOutcome<RegisteredNativeRatingReceipt>.Unavailable("registered-native-rating-position-unavailable");
        var before = scoped.LongLength;
        if (before == long.MaxValue || rating.Position != before + 1)
            return new HostOutcome<RegisteredNativeRatingReceipt>.Rejected("registered-native-rating-position-changed", before, Conflict: true);

        var (valid, expected) = ReadRegisteredRatingExpected(scoped, rating);
        if (!valid)
            return new HostOutcome<RegisteredNativeRatingReceipt>.Rejected("registered-native-rating-predecessor-changed", Conflict: true);

        var observed = ReadRegisteredHostNativeMapping(library, NativeEntityKind.Item, rating.StableTrackId);
        if (observed is null)
            return new HostOutcome<RegisteredNativeRatingReceipt>.Rejected("library-track-unavailable", Conflict: true);
        var target = new NativeTrackRatingTarget(library, library, rating.StableTrackId, observed.NativeKey, observed.IdentityDigest);
        var current = ReadHostAcceptedRating(target, observed.Revision);
        if (current != expected)
            return new HostOutcome<RegisteredNativeRatingReceipt>.Rejected("stale-track-rating", observed.Revision, Conflict: true);

        var head = ReadFeedHead(database, library);
        var global = head["CurrentRevision"].AsInt64;
        if (global < 0 || global == long.MaxValue || observed.Revision == long.MaxValue)
            return new HostOutcome<RegisteredNativeRatingReceipt>.Rejected("track-rating-revision-exhausted", observed.Revision, Conflict: true);
        var next = global + 1;
        var accepted = new NativeAcceptedTrackRating(rating.Accepted.Rating, Math.Max(observed.Revision + 1, next));
        var receipt = new RegisteredNativeRatingReceipt(rating.Operation, rating.StableTrackId, rating.Position, next,
            NativeRatingDeliveryProtocol.Digest(rating), accepted);
        var publication = new RegisteredNativeRatingPublication(receipt, rating, current);
        var payload = JsonSerializer.Serialize(publication, NativeRatingDeliveryJson.Default.RegisteredNativeRatingPublication);

        SaveHostAcceptedNativeTrackRating(target, accepted);
        var keys = database.GetCollection<BsonDocument>(NativeRatingKeyCollection);
        var key = new BsonDocument { ["LibraryId"] = library, ["EntityKind"] = nameof(NativeEntityKind.Item), ["StableEntityId"] = rating.StableTrackId };
        var mapping = keys.FindById(key);
        mapping["PublishedRevision"] = accepted.AcceptedTrackRevision;
        if (!keys.Update(mapping))
            return new HostOutcome<RegisteredNativeRatingReceipt>.Unavailable("native-track-rating-mapping-unavailable");
        AppendFeed(database, head, next, origin, new BsonArray(FeedUpsert(RegisteredNativeRatingFeedKind,
            new BsonDocument { ["LibraryId"] = library, ["Publication"] = payload })),
            recipient => HasRegisteredNativeNotificationBaseline(library, recipient));
        receipts.Insert(new BsonDocument
        {
            ["_id"] = id, ["LibraryId"] = library, ["AgreementId"] = enrollment.AgreementId, ["OriginInstanceId"] = caller.InstanceId,
            ["OperationId"] = rating.Operation.OperationId, ["IntentFingerprint"] = receipt.SourceDigest,
            ["Receipt"] = new BsonDocument { ["Type"] = RegisteredNativeRatingDeliveryType, ["Version"] = 1, ["Result"] = payload }
        });
        return new HostOutcome<RegisteredNativeRatingReceipt>.Success(receipt);
    }

    /// <summary>Reopens and checks the retained original modern rating publication receipt.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation refuses unscoped or replaced effect evidence before replay.</remarks>
    private static RegisteredNativeRatingPublication? ReadRegisteredRatingPublication(BsonDocument row)
    {
        if (!row["Receipt"].IsDocument || row["Receipt"].AsDocument is not { } value || Text(value, "Type") != RegisteredNativeRatingDeliveryType ||
            !value["Version"].IsInt32 || value["Version"].AsInt32 != 1 || Text(value, "Result") is not { } result)
            return null;
        var publication = ReadRegisteredNativeEditJson(result, NativeRatingDeliveryJson.Default.RegisteredNativeRatingPublication);
        if (publication is not { Author: { } author, Receipt: { } receipt } || !NativeRatingDeliveryProtocol.IsReceipt(author, receipt) ||
            !row["LibraryId"].IsGuid || row["LibraryId"].AsGuid != author.Operation.LibraryId || !row["AgreementId"].IsGuid ||
            row["AgreementId"].AsGuid != author.Operation.AgreementId || !row["OriginInstanceId"].IsGuid ||
            row["OriginInstanceId"].AsGuid != author.Operation.OriginInstanceId || !row["OperationId"].IsGuid ||
            row["OperationId"].AsGuid != author.Operation.OperationId || !string.Equals(Text(row, "IntentFingerprint"), receipt.SourceDigest, StringComparison.Ordinal))
            return null;
        return publication;
    }

    /// <summary>Reads exactly one native rating effect at its original Host sequence.</summary>
    /// <remarks>2026-12-05: FR-RECORDS-001#ac-replicate refuses an effect mixed with a different feed revision or author.</remarks>
    private static RegisteredNativeRatingPublication? ReadRegisteredRatingFeed(BsonDocument revision, Guid library, long position)
    {
        var changes = revision["Changes"].AsArray;
        if (changes.Count != 1 || !changes[0].IsDocument)
            return null;
        var entry = changes[0].AsDocument;
        if (!entry["Version"].IsInt32 || entry["Version"].AsInt32 != 1 || Text(entry, "Kind") != RegisteredNativeRatingFeedKind ||
            Text(entry, "Operation") != "Upsert" || !entry["Payload"].IsDocument)
            return null;
        var payload = entry["Payload"].AsDocument;
        if (!payload["LibraryId"].IsGuid || payload["LibraryId"].AsGuid != library || Text(payload, "Publication") is not { } json)
            return null;
        var publication = ReadRegisteredNativeEditJson(json, NativeRatingDeliveryJson.Default.RegisteredNativeRatingPublication);
        return publication is { Author: { } author, Receipt: { } receipt } && NativeRatingDeliveryProtocol.IsReceipt(author, receipt) &&
            receipt.Operation.LibraryId == library && receipt.HostPosition == position &&
            revision["OriginInstanceId"].IsGuid && revision["OriginInstanceId"].AsGuid == receipt.Operation.OriginInstanceId &&
            revision["OperationId"].IsGuid && revision["OperationId"].AsGuid == receipt.Operation.OperationId ? publication : null;
    }
}
