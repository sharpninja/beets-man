using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string RegisteredRatingHoldType = "RegisteredNativeRatingConflict";
    private const string RegisteredRatingResolutionRequestField = "RatingResolutionRequest";
    private const string RegisteredRatingResolutionReceiptField = "RatingResolutionReceipt";
    private const string RegisteredRatingSupersededField = "RegisteredRatingSupersession";

    internal Task<Outcome<RegisteredNativeRatingConflictReview?>> ReadRegisteredRatingReviewAsync(RegisteredNativeEditAuthority requested,
        CancellationToken token) => OnLaneAsync<RegisteredNativeRatingConflictReview?>(() =>
    {
        var scope = CheckRegisteredNativeEditAuthority(requested);
        return scope is Outcome<RegisteredNativeEditAuthority>.Success { Value: var pinned }
            ? new Outcome<RegisteredNativeRatingConflictReview?>.Success(ReadRegisteredRatingHold(pinned)?.Review)
            : NativeBaselineFailure<RegisteredNativeEditAuthority, RegisteredNativeRatingConflictReview?>(scope);
    }, token);

    internal Task<Outcome<RegisteredNativeRatingConflictReview>> RetainRegisteredRatingReviewAsync(RegisteredNativeEditAuthority requested,
        RegisteredNativeRatingCompetition host, CancellationToken token) => OnLaneAsync(() => Transact<RegisteredNativeRatingConflictReview>(() =>
    {
        var scope = CheckRegisteredNativeEditAuthority(requested);
        if (scope is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var owner })
            return NativeBaselineFailure<RegisteredNativeEditAuthority, RegisteredNativeRatingConflictReview>(scope);
        if (!RegisteredNativeRatingConflictJson.IsReview(host) || host.HostInstanceId != owner.Host)
            return StaleDesktopRatingReview<RegisteredNativeRatingConflictReview>();
        var kept = HoldRegisteredRating(owner, host.Original, host);
        return kept is Outcome<RegisteredNativeRatingConflictReview>.Success ? kept :
            StaleDesktopRatingReview<RegisteredNativeRatingConflictReview>();
    }, token), token);

    private Outcome<RegisteredNativeRatingConflictReview> HoldRegisteredRating(RegisteredNativeEditAuthority owner,
        RegisteredNativeRatingConflictReference original, RegisteredNativeRatingCompetition? host = null)
    {
        if (!RegisteredNativeRatingConflictJson.IsReference(original) || original.IncomingPosition is { } position &&
            (owner.Position == long.MaxValue || position != owner.Position + 1) ||
            ReadDirectNativeEditMapping(owner.Binding, NativeEntityKind.Item, original.StableTrackId) is not { } item)
            return StaleDesktopRatingReview<RegisteredNativeRatingConflictReview>();
        var local = ReadRegisteredRatingOwner(owner.Binding, item);
        var key = RegisteredRatingHoldKey(owner, original);
        var rows = PendingRecords();
        var row = rows.FindById(key);
        if (row is not null)
        {
            var prior = ReadRegisteredRatingHoldRow(owner, row);
            if (prior is null || prior.Review.Original.Author != original.Author || prior.Review.Original.IncomingPosition is not null &&
                prior.Review.Original != original || !row[RegisteredRatingResolutionRequestField].IsNull && prior.Review.Original != original)
                return StaleDesktopRatingReview<RegisteredNativeRatingConflictReview>();
            if (prior.Review.IsAwaitingHost)
                return new Outcome<RegisteredNativeRatingConflictReview>.Success(prior.Review);
            var next = prior.Review with { Original = original, Local = local, Host = host ?? (prior.Review.Original == original ? prior.Review.Host : null) };
            row["Payload"] = WriteRegisteredRatingHold(owner, next);
            return rows.Update(row) ? new Outcome<RegisteredNativeRatingConflictReview>.Success(next) :
                StaleDesktopRatingReview<RegisteredNativeRatingConflictReview>();
        }

        var review = new RegisteredNativeRatingConflictReview(original, local, local, host, owner.Access);
        rows.Insert(new BsonDocument
        {
            ["_id"] = key, ["CommandType"] = RegisteredRatingHoldType, ["State"] = "Held", ["LibraryId"] = owner.Binding.LibraryId,
            ["AgreementId"] = owner.Access.Enrollment.AgreementId, ["OriginInstanceId"] = owner.Recipient, ["StableEntityId"] = original.StableTrackId,
            ["OperationId"] = original.Author?.Operation.OperationId ?? original.IncomingOperationId!.Value,
            ["Payload"] = WriteRegisteredRatingHold(owner, review)
        });
        return new Outcome<RegisteredNativeRatingConflictReview>.Success(review);
    }

    private HeldRegisteredRating? ReadRegisteredRatingHold(RegisteredNativeEditAuthority owner)
    {
        var holds = ReadRegisteredRatingHoldRows(owner).Where(row => RegisteredRevocationText(row, "State", "Held"))
            .Select(row => ReadRegisteredRatingHoldRow(owner, row)).OfType<HeldRegisteredRating>().ToArray();
        return holds.FirstOrDefault(hold => hold.Review.Original.IncomingPosition == owner.Position + 1) ??
            holds.Where(hold => hold.Review.Original.IncomingPosition is null).OrderBy(hold => hold.Review.Original.Author?.Position).FirstOrDefault();
    }

    private IEnumerable<BsonDocument> ReadRegisteredRatingHoldRows(RegisteredNativeEditAuthority owner) => PendingRecords()
        .Find(Query.And(Query.EQ("LibraryId", owner.Binding.LibraryId), Query.EQ("OriginInstanceId", owner.Recipient)))
        .Where(row => RegisteredRevocationText(row, "CommandType", RegisteredRatingHoldType) && NativeBaselineGuid(row["AgreementId"], owner.Access.Enrollment.AgreementId) &&
            row["Payload"].IsDocument && NativeBaselineGuid(row["Payload"]["SnapshotId"], owner.Access.SnapshotId) &&
            NativeBaselineGuid(row["Payload"]["LocalCatalogId"], owner.Binding.LocalCatalogId));

    private HeldRegisteredRating? ReadRegisteredRatingHoldRow(RegisteredNativeEditAuthority owner, BsonDocument row)
    {
        if (!row["Payload"].IsDocument || row["Payload"].AsDocument is not { } payload || !payload["Version"].IsInt32 || payload["Version"].AsInt32 != 1 ||
            !NativeBaselineGuid(payload["SnapshotId"], owner.Access.SnapshotId) || !NativeBaselineGuid(payload["LocalCatalogId"], owner.Binding.LocalCatalogId) ||
            ReadPersistedNativeRating(payload["Original"], RegisteredNativeRatingConflictJson.Default.RegisteredNativeRatingConflictReference) is not { } original ||
            !RegisteredNativeRatingConflictJson.IsReference(original) || !NativeBaselineGuid(row["StableEntityId"], original.StableTrackId) ||
            !RegisteredRevocationText(row, "_id", RegisteredRatingHoldKey(owner, original)) ||
            !NativeBaselineGuid(row["OperationId"], original.Author?.Operation.OperationId ?? original.IncomingOperationId!.Value) ||
            !TryReadRegisteredRatingOwner(payload["Observed"], out var observed) ||
            ReadDirectNativeEditMapping(owner.Binding, NativeEntityKind.Item, original.StableTrackId) is not { } mapping)
            return null;
        var host = ReadPersistedNativeRating(payload["Host"], RegisteredNativeRatingConflictJson.Default.RegisteredNativeRatingCompetition);
        if (host is not null && (!RegisteredNativeRatingConflictJson.IsReview(host) || host.Original != original || host.HostInstanceId != owner.Host))
            return null;
        var current = ReadRegisteredRatingOwner(owner.Binding, mapping);
        var awaiting = !row[RegisteredRatingResolutionRequestField].IsNull && row[RegisteredRatingResolutionReceiptField].IsNull;
        var prepared = awaiting && ReadRegisteredRatingResolution(owner, row) is { Receipt: null, Request: var request } &&
            request.Review == host && request.Local == current ? new PreparedRegisteredRatingChoice(request.DecisionId, request.Choice) : null;
        return new(row, mapping, new(original, observed, current, host, owner.Access, awaiting, prepared));
    }

    private static BsonDocument WriteRegisteredRatingHold(RegisteredNativeEditAuthority owner, RegisteredNativeRatingConflictReview review) => new()
    {
        ["Version"] = 1, ["SnapshotId"] = owner.Access.SnapshotId, ["LocalCatalogId"] = owner.Binding.LocalCatalogId,
        ["Original"] = JsonSerializer.Serialize(review.Original, RegisteredNativeRatingConflictJson.Default.RegisteredNativeRatingConflictReference),
        ["Observed"] = new BsonDocument
        {
            ["ItemRevision"] = review.ObservedWhenHeld.ItemRevision,
            ["Accepted"] = review.ObservedWhenHeld.Accepted is { } accepted ? new BsonDocument
            {
                ["Rating"] = accepted.Rating is { } stars ? new BsonValue(stars) : BsonValue.Null, ["AcceptedTrackRevision"] = accepted.AcceptedTrackRevision
            } : BsonValue.Null
        },
        ["Host"] = review.Host is { } host
            ? new BsonValue(JsonSerializer.Serialize(host, RegisteredNativeRatingConflictJson.Default.RegisteredNativeRatingCompetition)) : BsonValue.Null
    };

    private static bool TryReadRegisteredRatingOwner(BsonValue value, out RegisteredNativeRatingOwner owner)
    {
        owner = null!;
        if (!value.IsDocument || !value["ItemRevision"].IsInt64 || !value.AsDocument.ContainsKey("Accepted") ||
            !TryReadHeldDirectNativeRatingValue(value["Accepted"], out var accepted))
            return false;
        owner = new(accepted, value["ItemRevision"].AsInt64);
        return RegisteredNativeRatingConflictJson.IsOwner(owner);
    }

    private RegisteredNativeRatingOwner ReadRegisteredRatingOwner(NativeLibraryBinding binding, NativeEntityKey mapping)
    {
        var observed = ReadDirectNativeRatingConflictOwner(binding, mapping);
        return new(observed.Accepted, observed.ItemRevision);
    }

    private static string RegisteredRatingHoldKey(RegisteredNativeEditAuthority owner, RegisteredNativeRatingConflictReference original) =>
        $"registered-native-rating-hold/{owner.Binding.LibraryId:N}/{owner.Access.Enrollment.AgreementId:N}/{owner.Recipient:N}/{owner.Access.SnapshotId:N}/{original.StableTrackId:N}/{(original.Author?.Operation.OperationId ?? original.IncomingOperationId):N}";

    private static Outcome<T> StaleDesktopRatingReview<T>() => new Outcome<T>.Conflict("registered-native-rating-review-stale", null);
    private sealed record HeldRegisteredRating(BsonDocument Row, NativeEntityKey Mapping, RegisteredNativeRatingConflictReview Review);
}
