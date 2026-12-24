using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Host.Adapters.Persistence;

public sealed partial class LiteDbHostPlaylistStore : IHostRegisteredNativeRatingConflicts
{
    private const string RegisteredRatingReviewType = "RegisteredNativeRatingCompetition";
    private const string RegisteredRatingDecisionType = "RegisteredNativeRatingDecision";
    private const string RegisteredRatingSupersededType = "RegisteredNativeRatingSuperseded";
    private const string RegisteredRatingResolutionFeedKind = "NativeRatingResolution";

    Task<HostOutcome<RegisteredNativeRatingCompetition>> IHostRegisteredNativeRatingConflicts.ReadRatingConflictAsync(Guid library,
        AuthenticatedHostInstance caller, ReadRegisteredNativeRatingConflict query, CancellationToken token) =>
        ExecuteAsync<RegisteredNativeRatingCompetition>(_ => ObserveRegisteredRatingCompetition(library, caller, query), token);

    Task<HostOutcome<RegisteredNativeRatingSettlement>> IHostRegisteredNativeRatingConflicts.ResolveRatingConflictAsync(Guid library,
        AuthenticatedHostInstance caller, ResolveRegisteredNativeRatingCompetition request, CancellationToken token) =>
        ExecuteAsync<RegisteredNativeRatingSettlement>(_ => SettleRegisteredRatingCompetition(library, caller, request), token);

    private HostOutcome<RegisteredNativeRatingCompetition> ObserveRegisteredRatingCompetition(Guid library, AuthenticatedHostInstance caller,
        ReadRegisteredNativeRatingConflict query)
    {
        var authority = CheckRegisteredRatingConflictAccess(library, caller, query.Access, query.Original);
        if (authority is not HostOutcome<Guid>.Success { Value: var host })
            return authority.PropagateFailure<RegisteredNativeRatingCompetition>();
        var owner = ReadRegisteredRatingOwner(library, query.Original.StableTrackId);
        var rows = RegisteredRatingReceipts();
        var original = query.Original;
        if (owner is null || original.Author is { } author && !CanSettleRegisteredRatingAuthor(author, rows) ||
            original.IncomingPosition is null && original.Author is { } offered &&
                ReadRegisteredRatingExpected(RegisteredRatingAuthorSlots(rows, offered.Operation), offered) == (true, owner.Accepted))
            return StaleRegisteredRating<RegisteredNativeRatingCompetition>();
        var head = ReadFeedHead(database, library)["CurrentRevision"].AsInt64;
        var review = new RegisteredNativeRatingCompetition(original, host, head, owner);
        if (!RegisteredNativeRatingConflictJson.IsReview(review))
            return StaleRegisteredRating<RegisteredNativeRatingCompetition>();
        var key = RegisteredRatingReviewId(query.Access, caller.InstanceId, review);
        var encoded = JsonSerializer.Serialize(review, RegisteredNativeRatingConflictJson.Default.RegisteredNativeRatingCompetition);
        if (rows.FindById(key) is { } previous)
            return Text(previous, "Type") == RegisteredRatingReviewType && Text(previous, "Result") == encoded
                ? new HostOutcome<RegisteredNativeRatingCompetition>.Success(review) : StaleRegisteredRating<RegisteredNativeRatingCompetition>();
        rows.Insert(new BsonDocument
        {
            ["_id"] = key, ["LibraryId"] = library, ["AgreementId"] = query.Access.Enrollment.AgreementId, ["OriginInstanceId"] = caller.InstanceId,
            ["Type"] = RegisteredRatingReviewType, ["Result"] = encoded
        });
        return new HostOutcome<RegisteredNativeRatingCompetition>.Success(review);
    }

    private HostOutcome<RegisteredNativeRatingSettlement> SettleRegisteredRatingCompetition(Guid library, AuthenticatedHostInstance caller,
        ResolveRegisteredNativeRatingCompetition request)
    {
        if (!RegisteredNativeRatingConflictJson.IsDecision(request))
            return new HostOutcome<RegisteredNativeRatingSettlement>.Rejected("registered-native-rating-resolution-invalid");
        var original = request.Review.Original;
        var authority = CheckRegisteredRatingConflictAccess(library, caller, request.Access, original);
        if (authority is not HostOutcome<Guid>.Success { Value: var host })
            return authority.PropagateFailure<RegisteredNativeRatingSettlement>();
        if (host != request.Review.HostInstanceId)
            return StaleRegisteredRating<RegisteredNativeRatingSettlement>();
        var rows = RegisteredRatingReceipts();
        var operation = new HostOperationKey(caller.InstanceId, request.DecisionId);
        var key = OperationId(operation);
        if (rows.FindById(key) is { } replay)
            return ReadRegisteredRatingDecision(replay, RegisteredRatingDecisionType) is { } saved &&
                RegisteredNativeRatingConflictJson.IsSettlement(request, caller.InstanceId, saved.Outcome)
                ? new HostOutcome<RegisteredNativeRatingSettlement>.Success(saved.Outcome) : StaleRegisteredRating<RegisteredNativeRatingSettlement>();
        var reviewId = RegisteredRatingReviewId(request.Access, caller.InstanceId, request.Review);
        if (rows.FindById(reviewId) is not { } seen || Text(seen, "Type") != RegisteredRatingReviewType ||
            Text(seen, "Result") != JsonSerializer.Serialize(request.Review, RegisteredNativeRatingConflictJson.Default.RegisteredNativeRatingCompetition) ||
            ReadRegisteredRatingOwner(library, original.StableTrackId) != request.Review.Host ||
            original.Author is { } author && !CanSettleRegisteredRatingAuthor(author, rows))
            return StaleRegisteredRating<RegisteredNativeRatingSettlement>();

        var head = ReadFeedHead(database, library);
        var position = head["CurrentRevision"].AsInt64;
        var chosen = request.Review.Host;
        if (request.Choice == RegisteredNativeAppConflictChoice.KeepLocal)
        {
            if (position == long.MaxValue || chosen.ItemRevision == long.MaxValue)
                return new HostOutcome<RegisteredNativeRatingSettlement>.Unavailable("registered-native-rating-resolution-exhausted");
            position++;
            var revision = Math.Max(position, chosen.ItemRevision + 1);
            chosen = new(request.Local.Accepted is { } rating ? new(rating.Rating, revision) : null, revision);
            if (!WriteRegisteredRatingResolutionOwner(library, original.StableTrackId, chosen))
                return new HostOutcome<RegisteredNativeRatingSettlement>.Unavailable("registered-native-rating-resolution-readback-unavailable");
        }
        var agreement = request.Access.Enrollment.AgreementId;
        var result = new RegisteredNativeRatingSettlement(new(library, agreement, caller.InstanceId, request.DecisionId),
            RegisteredNativeRatingConflictJson.Fingerprint(request), position, chosen);
        if (!RegisteredNativeRatingConflictJson.IsSettlement(request, caller.InstanceId, result))
            return StaleRegisteredRating<RegisteredNativeRatingSettlement>();

        if (request.Choice == RegisteredNativeAppConflictChoice.KeepLocal)
        {
            var publication = new RegisteredNativeRatingResolutionPublication(original.StableTrackId, host, request.Review.Host, result);
            var payload = JsonSerializer.Serialize(publication, RegisteredNativeRatingConflictJson.Default.RegisteredNativeRatingResolutionPublication);
            AppendFeed(database, head, position, operation, new BsonArray(FeedUpsert(RegisteredRatingResolutionFeedKind,
                new BsonDocument { ["LibraryId"] = library, ["Publication"] = payload })), recipient => HasRegisteredNativeNotificationBaseline(library, recipient));
        }
        WriteRegisteredRatingDecision(rows, key, operation, RegisteredRatingDecisionType, request, result);
        if (original.Author is { } superseded)
        {
            var authored = new HostOperationKey(caller.InstanceId, superseded.Operation.OperationId);
            WriteRegisteredRatingDecision(rows, OperationId(authored), authored, RegisteredRatingSupersededType, request, result);
        }
        return rows.FindById(key) is { } recorded && ReadRegisteredRatingDecision(recorded, RegisteredRatingDecisionType)?.Outcome == result
            ? new HostOutcome<RegisteredNativeRatingSettlement>.Success(result) :
            new HostOutcome<RegisteredNativeRatingSettlement>.Unavailable("registered-native-rating-resolution-readback-unavailable");
    }

    private HostOutcome<Guid> CheckRegisteredRatingConflictAccess(Guid library, AuthenticatedHostInstance caller,
        RegisteredNativeEditAccess access, RegisteredNativeRatingConflictReference original)
    {
        if (!RegisteredNativeRatingConflictJson.IsReference(original) || caller.LibraryId != library)
            return new HostOutcome<Guid>.Rejected("registered-native-rating-conflict-invalid");
        var authority = CheckRegisteredNativeEditAccess(access, caller);
        if (authority is not HostOutcome<bool>.Success)
            return authority.PropagateFailure<Guid>();
        var enrollment = access.Enrollment;
        if (ReadNativeBaselinePin(enrollment, access.SnapshotId, caller) is not
            HostOutcome<HostNativeBaselinePin?>.Success { Value.Scope.OriginInstanceId: var host })
            return new HostOutcome<Guid>.Forbidden();
        if (original.Author is { } author && (author.Operation.LibraryId != library || author.Operation.OriginInstanceId != caller.InstanceId ||
            author.Operation.AgreementId != enrollment.AgreementId || author.AuthorCatalogId != access.LocalCatalogId || author.SnapshotId != access.SnapshotId ||
            author.RecipientInstanceId != host || author.AgreementRevision != enrollment.AgreementRevision ||
            !string.Equals(author.ScopeDigest, enrollment.ScopeDigest, StringComparison.Ordinal)))
            return new HostOutcome<Guid>.Forbidden();
        if (original.Incoming is { } incoming && (incoming.Receipt.Operation.OriginInstanceId == caller.InstanceId ||
            incoming.Receipt.Operation.LibraryId != library || incoming.Author.RecipientInstanceId != host || incoming.Receipt.HostPosition <= access.StartingCheckpoint ||
            database.GetCollection<BsonDocument>("revision_changes").FindById(FeedId(library, incoming.Receipt.HostPosition)) is not { } row ||
            ReadRegisteredRatingFeed(row, library, incoming.Receipt.HostPosition) != incoming))
            return new HostOutcome<Guid>.Forbidden();
        if (original.Replacement is { Settlement: { } replacement } result && (replacement.Decision.OriginInstanceId == caller.InstanceId ||
            replacement.Decision.LibraryId != library || result.HostInstanceId != host || replacement.HostPosition <= access.StartingCheckpoint ||
            database.GetCollection<BsonDocument>("revision_changes").FindById(FeedId(library, replacement.HostPosition)) is not { } later ||
            ReadRegisteredRatingResolutionFeed(later, library, replacement.HostPosition) != result))
            return new HostOutcome<Guid>.Forbidden();
        return new HostOutcome<Guid>.Success(host);
    }

    private RegisteredNativeRatingOwner? ReadRegisteredRatingOwner(Guid library, Guid track)
    {
        var item = ReadRegisteredHostNativeMapping(library, NativeEntityKind.Item, track);
        return item is null ? null : new(ReadHostAcceptedRating(new(library, library, track, item.NativeKey, item.IdentityDigest), item.Revision), item.Revision);
    }

    private bool WriteRegisteredRatingResolutionOwner(Guid library, Guid track, RegisteredNativeRatingOwner chosen)
    {
        var item = ReadRegisteredHostNativeMapping(library, NativeEntityKind.Item, track);
        if (item is null)
            return false;
        var target = new NativeTrackRatingTarget(library, library, track, item.NativeKey, item.IdentityDigest);
        if (chosen.Accepted is { } accepted)
            SaveHostAcceptedNativeTrackRating(target, accepted);
        else
            database.GetCollection<BsonDocument>(NativeRatingCollection).Delete(HostNativeRatingId(target));
        var keys = database.GetCollection<BsonDocument>(NativeRatingKeyCollection);
        var row = keys.FindById(new BsonDocument { ["LibraryId"] = library, ["EntityKind"] = nameof(NativeEntityKind.Item), ["StableEntityId"] = track });
        if (row is null)
            return false;
        row["PublishedRevision"] = chosen.ItemRevision;
        return keys.Update(row) && ReadRegisteredRatingOwner(library, track) == chosen;
    }

    private static bool CanSettleRegisteredRatingAuthor(NativeRatingDelivery author, ILiteCollection<BsonDocument> rows)
    {
        var slots = RegisteredRatingAuthorSlots(rows, author.Operation);
        return slots is not null && author.Position == slots.LongLength + 1 &&
            rows.FindById(OperationId(new HostOperationKey(author.Operation.OriginInstanceId, author.Operation.OperationId))) is null &&
            ReadRegisteredRatingExpected(slots, author).Valid;
    }

    private static (bool Valid, NativeAcceptedTrackRating? Value) ReadRegisteredRatingExpected(RegisteredRatingAuthorSlot[]? slots, NativeRatingDelivery author)
    {
        if (slots is null)
            return (false, null);
        var expected = author.Before;
        if (author.PredecessorOperationId is not { } predecessor)
            return (true, expected);
        var earlier = slots.SingleOrDefault(row => row.Delivery.Operation.OperationId == predecessor && row.Delivery.StableTrackId == author.StableTrackId);
        if (earlier is null || earlier.Delivery.Accepted != expected && earlier.Accepted != expected)
            return (false, null);
        if (earlier.Superseded && expected is not null &&
            (earlier.Accepted is null || earlier.Accepted.Rating != expected.Rating))
            return (true, expected);
        return (true, earlier.Accepted);
    }

    private static RegisteredRatingAuthorSlot[]? RegisteredRatingAuthorSlots(ILiteCollection<BsonDocument> receipts, NativeReplicaOperationKey scope)
    {
        var rows = receipts.Find(Query.And(Query.EQ("LibraryId", scope.LibraryId), Query.EQ("OriginInstanceId", scope.OriginInstanceId)))
            .Where(row => GuidMatches(row["AgreementId"], scope.AgreementId) && row["Receipt"].IsDocument &&
                Text(row["Receipt"].AsDocument, "Type") is RegisteredNativeRatingDeliveryType or RegisteredRatingSupersededType)
            .Select(row => ReadRegisteredRatingAuthorSlot(row)).OrderBy(row => row?.Delivery.Position).ToArray();
        return rows.Where((row, index) => row is null || row.Delivery.Position != index + 1L).Any() ? null : [.. rows.Select(row => row!)];
    }

    private static RegisteredRatingAuthorSlot? ReadRegisteredRatingAuthorSlot(BsonDocument row)
    {
        if (ReadRegisteredRatingPublication(row) is { } normal)
            return new(normal.Author, normal.Receipt.Accepted, false);
        var resolved = ReadRegisteredRatingDecision(row, RegisteredRatingSupersededType);
        return resolved is { Request.Review.Original.Author: { } original } && GuidMatches(row["OperationId"], original.Operation.OperationId)
            ? new(original, resolved.Outcome.Accepted.Accepted, true) : null;
    }

    private static void WriteRegisteredRatingDecision(ILiteCollection<BsonDocument> rows, string key, HostOperationKey operation, string type,
        ResolveRegisteredNativeRatingCompetition request, RegisteredNativeRatingSettlement result) => rows.Insert(new BsonDocument
    {
        ["_id"] = key, ["LibraryId"] = result.Decision.LibraryId, ["AgreementId"] = result.Decision.AgreementId, ["OriginInstanceId"] = operation.OriginInstanceId,
        ["OperationId"] = operation.OperationId, ["IntentFingerprint"] = result.DecisionDigest,
        ["Receipt"] = new BsonDocument { ["Type"] = type, ["Version"] = 1,
            ["Request"] = JsonSerializer.Serialize(request, RegisteredNativeRatingConflictJson.Default.ResolveRegisteredNativeRatingCompetition),
            ["Result"] = JsonSerializer.Serialize(result, RegisteredNativeRatingConflictJson.Default.RegisteredNativeRatingSettlement) }
    });

    private static RegisteredRatingDecision? ReadRegisteredRatingDecision(BsonDocument row, string type)
    {
        if (!row["Receipt"].IsDocument || row["Receipt"].AsDocument is not { } receipt || Text(receipt, "Type") != type ||
            !receipt["Version"].IsInt32 || receipt["Version"].AsInt32 != 1 || !row["OriginInstanceId"].IsGuid ||
            Text(receipt, "Request") is not { } requestJson || Text(receipt, "Result") is not { } resultJson)
            return null;
        var request = ReadRegisteredNativeEditJson(requestJson, RegisteredNativeRatingConflictJson.Default.ResolveRegisteredNativeRatingCompetition);
        var result = ReadRegisteredNativeEditJson(resultJson, RegisteredNativeRatingConflictJson.Default.RegisteredNativeRatingSettlement);
        return request is not null && result is not null && GuidMatches(row["LibraryId"], result.Decision.LibraryId) && GuidMatches(row["AgreementId"], result.Decision.AgreementId) &&
            Text(row, "IntentFingerprint") == result.DecisionDigest && RegisteredNativeRatingConflictJson.IsSettlement(request, row["OriginInstanceId"].AsGuid, result)
            ? new(request, result) : null;
    }

    private static RegisteredNativeRatingResolutionPublication? ReadRegisteredRatingResolutionFeed(BsonDocument revision, Guid library, long position)
    {
        var changes = revision["Changes"].AsArray;
        if (changes.Count != 1 || !changes[0].IsDocument || changes[0].AsDocument is not { } entry || Text(entry, "Kind") != RegisteredRatingResolutionFeedKind ||
            !entry["Version"].IsInt32 || entry["Version"].AsInt32 != 1 || Text(entry, "Operation") != "Upsert" || !entry["Payload"].IsDocument ||
            entry["Payload"].AsDocument is not { } payload || !GuidMatches(payload["LibraryId"], library) || Text(payload, "Publication") is not { } json)
            return null;
        var result = ReadRegisteredNativeEditJson(json, RegisteredNativeRatingConflictJson.Default.RegisteredNativeRatingResolutionPublication);
        return result is not null && RegisteredNativeRatingConflictJson.IsPublication(result, library, position) &&
            GuidMatches(revision["OriginInstanceId"], result.Settlement.Decision.OriginInstanceId) && GuidMatches(revision["OperationId"], result.Settlement.Decision.OperationId)
            ? result : null;
    }

    private static string RegisteredRatingReviewId(RegisteredNativeEditAccess access, Guid caller, RegisteredNativeRatingCompetition review) =>
        $"registered-native-rating-review/{access.Enrollment.LibraryId:N}/{access.Enrollment.AgreementId:N}/{caller:N}/{access.SnapshotId:N}/{RegisteredNativeRatingConflictJson.Fingerprint(review)}";

    private ILiteCollection<BsonDocument> RegisteredRatingReceipts() => database.GetCollection<BsonDocument>("operation_receipts");

    private static HostOutcome<T> StaleRegisteredRating<T>() => new HostOutcome<T>.Rejected("registered-native-rating-review-stale", Conflict: true);
    private sealed record RegisteredRatingDecision(ResolveRegisteredNativeRatingCompetition Request, RegisteredNativeRatingSettlement Outcome);
    private sealed record RegisteredRatingAuthorSlot(NativeRatingDelivery Delivery, NativeAcceptedTrackRating? Accepted, bool Superseded);
}
