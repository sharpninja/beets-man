using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Host.Adapters.Persistence;

/// <summary>Owns accepted ratings, native mapping revisions, replay receipts and publication for the registered host.</summary>
/// <remarks>2026-12-05: FR-LIBRARY-003#ac-track-rating and TR-RECORDS-ARCH-001#ac-litedb-repositories commit the entire app-owned rating effect in the host transaction.</remarks>
public sealed partial class LiteDbHostPlaylistStore
{
    private const string NativeRatingCollection = "accepted_track_ratings";
    private const string NativeRatingReceiptType = "NativeTrackRatingSet";
    private const string NativeRatingLibraryField = "$._id.LibraryId";

    /// <summary>Indexes the owning library without changing the pinned rating document shape.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities scopes snapshot replay to the rating document's owning library.</remarks>
    private static void EnsureNativeRatingIndex(ILiteDatabase db) => db.GetCollection<BsonDocument>(NativeRatingCollection)
        .EnsureIndex("NativeRatingLibraryId", BsonExpression.Create(NativeRatingLibraryField));

    /// <summary>Reads the exact current host Item and its independently owned accepted rating.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-003#ac-track-rating and TR-RECORDS-ARCH-001#ac-litedb-repositories require the active authenticated native scope and typed unrated states.</remarks>
    internal Task<HostOutcome<NativeTrackRatingSnapshot>> ReadNativeTrackRatingAsync(NativeTrackRatingTarget target, Guid agreementId,
        long agreementRevision, AuthenticatedHostInstance caller, CancellationToken cancellationToken) => OnLaneAsync<NativeTrackRatingSnapshot>(() =>
    {
        if (target is null || !target.IsValid())
            return new HostOutcome<NativeTrackRatingSnapshot>.Rejected("invalid-native-track-rating-target");
        if (!IsNativeRatingCaller(target.LibraryId, agreementId, agreementRevision, caller))
            return new HostOutcome<NativeTrackRatingSnapshot>.Forbidden();
        var mapping = FindHostNativeRatedItem(target);
        if (mapping is null)
            return new HostOutcome<NativeTrackRatingSnapshot>.Rejected("library-track-unavailable");
        var revision = mapping["PublishedRevision"].AsInt64;
        return new HostOutcome<NativeTrackRatingSnapshot>.Success(new(target with
        {
            NativeIdentityDigest = mapping["NativeIdentityDigest"].AsString.ToUpperInvariant()
        }, revision, ReadHostAcceptedRating(target, revision)));
    }, cancellationToken);

    /// <summary>Accepts one authenticated native rating and publishes its original registered operation.</summary>
    /// <remarks>2026-12-05: FR-RECORDS-001#ac-replicate and TR-RECORDS-ARCH-001#ac-litedb-repositories preserve one feed effect, one mapped revision, and the original replay receipt.</remarks>
    internal Task<HostOutcome<NativeTrackRatingReceipt>> SetNativeTrackRatingAsync(NativeTrackRatingMutation mutation, Guid agreementId,
        long agreementRevision, AuthenticatedHostInstance caller, CancellationToken cancellationToken) =>
        ExecuteAsync(_ => SetHostNativeRating(mutation, agreementId, agreementRevision, caller), cancellationToken);

    /// <summary>Builds and commits the exact authorized rating effect using the current mapped host Item.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories compares the scoped native revision and publishes only the accepted rating and registered-library deliveries.</remarks>
    private HostOutcome<NativeTrackRatingReceipt> SetHostNativeRating(NativeTrackRatingMutation mutation, Guid agreementId,
        long agreementRevision, AuthenticatedHostInstance caller)
    {
        if (mutation is null || !mutation.IsValid())
            return new HostOutcome<NativeTrackRatingReceipt>.Rejected("invalid-native-track-rating");
        var target = mutation.Target with { NativeIdentityDigest = mutation.Target.NativeIdentityDigest.ToUpperInvariant() };
        if (caller.InstanceId != mutation.OriginInstanceId || !IsNativeRatingCaller(target.LibraryId, agreementId, agreementRevision, caller))
            return new HostOutcome<NativeTrackRatingReceipt>.Forbidden();

        var operation = new HostOperationKey(caller.InstanceId, mutation.OperationId);
        var key = OperationId(operation);
        var fingerprint = HashKey(FormattableString.Invariant($"native-track-rating/v1/{agreementId:N}/{agreementRevision}/") +
            JsonSerializer.Serialize(mutation with { Target = target }));
        var receipts = database.GetCollection<BsonDocument>("operation_receipts");
        if (receipts.FindById(key) is { } prior)
            return ReadNativeHostRatingReceipt(prior, fingerprint);

        var mapping = FindHostNativeRatedItem(target);
        if (mapping is null)
            return new HostOutcome<NativeTrackRatingReceipt>.Rejected("library-track-unavailable");
        var current = mapping["PublishedRevision"].AsInt64;
        if (mutation.ExpectedTrackRevision != current)
            return new HostOutcome<NativeTrackRatingReceipt>.Rejected("stale-track-rating", current, Conflict: true);
        _ = ReadHostAcceptedRating(target, current);

        var head = ReadFeedHead(database, target.LibraryId);
        var position = head["CurrentRevision"].AsInt64;
        if (position < current)
            return new HostOutcome<NativeTrackRatingReceipt>.Unavailable("native-track-rating-feed-ahead");
        if (position == long.MaxValue)
            return new HostOutcome<NativeTrackRatingReceipt>.Rejected("track-rating-revision-exhausted", current, Conflict: true);
        var revision = position + 1;
        var accepted = new NativeAcceptedTrackRating(mutation.Rating, revision);
        var receipt = new NativeTrackRatingReceipt(target, caller.InstanceId, mutation.OperationId, accepted, revision);

        SaveHostAcceptedNativeTrackRating(target, accepted);
        mapping["PublishedRevision"] = revision;
        if (!database.GetCollection<BsonDocument>(NativeRatingKeyCollection).Update(mapping))
            return new HostOutcome<NativeTrackRatingReceipt>.Unavailable("native-track-rating-mapping-unavailable");
        AppendFeed(database, head, revision, operation, new BsonArray(FeedUpsert(nameof(CatalogEntityKind.TrackRating), new BsonDocument
        {
            ["LibraryId"] = target.LibraryId, ["StableTrackId"] = target.StableTrackId,
            ["AcceptedTrackRevision"] = revision, ["Rating"] = NativeRatingValue(accepted.Rating)
        })));
        receipts.Insert(new BsonDocument
        {
            ["_id"] = key, ["LibraryId"] = target.LibraryId, ["AgreementId"] = agreementId, ["OriginInstanceId"] = caller.InstanceId,
            ["OperationId"] = mutation.OperationId, ["IntentFingerprint"] = fingerprint,
            ["Receipt"] = new BsonDocument { ["Type"] = NativeRatingReceiptType, ["Version"] = 1, ["Result"] = JsonSerializer.Serialize(receipt) }
        });
        return new HostOutcome<NativeTrackRatingReceipt>.Success(receipt);
    }

    /// <summary>Confirms the current registered desktop native agreement and its expected scope revision.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation checks the exact approved scope before allowing new work or replay.</remarks>
    private bool IsNativeRatingCaller(Guid libraryId, Guid agreementId, long expectedRevision, AuthenticatedHostInstance caller)
    {
        if (agreementId == Guid.Empty || expectedRevision <= 0 || !IsImportCaller(libraryId, caller))
            return false;
        var key = new BsonDocument { ["LibraryId"] = libraryId, ["AgreementId"] = agreementId };
        var row = database.GetCollection<BsonDocument>("native_replica_agreements").FindById(key);
        return row is not null && row["InstanceId"].IsGuid && row["InstanceId"].AsGuid == caller.InstanceId &&
            row["AgreementRevision"].IsInt64 && row["AgreementRevision"].AsInt64 == expectedRevision &&
            Text(row, "State") == "Active" && Text(row, "ScopeDigest") is { Length: 64 } digest && digest.All(char.IsAsciiHexDigit);
    }

    /// <summary>Reads the active host mapping for one exact Item and rejects replaced native keys.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories scopes the rating precondition to the current native key and host publication revision.</remarks>
    private BsonDocument? FindHostNativeRatedItem(NativeTrackRatingTarget target)
    {
        var key = new BsonDocument
        {
            ["LibraryId"] = target.LibraryId, ["EntityKind"] = nameof(NativeEntityKind.Item), ["StableEntityId"] = target.StableTrackId
        };
        var row = database.GetCollection<BsonDocument>(NativeRatingKeyCollection).FindById(key);
        if (row is null)
            return null;
        if (!row["LibraryId"].IsGuid || row["LibraryId"].AsGuid != target.LibraryId ||
            !row["StableEntityId"].IsGuid || row["StableEntityId"].AsGuid != target.StableTrackId ||
            Text(row, "EntityKind") != nameof(NativeEntityKind.Item) || !row["NativeKey"].IsInt64 || row["NativeKey"].AsInt64 <= 0 ||
            !row["PublishedRevision"].IsInt64 || row["PublishedRevision"].AsInt64 <= 0 ||
            Text(row, "NativeIdentityDigest") is not { Length: 64 } digest || !digest.All(char.IsAsciiHexDigit))
            throw new IOException("Invalid host native Item mapping in the app database.");
        return row["NativeKey"].AsInt64 == target.NativeKey &&
            string.Equals(digest, target.NativeIdentityDigest, StringComparison.OrdinalIgnoreCase) ? row : null;
    }

    /// <summary>Reopens the accepted rating row and checks it against the current native mapping revision.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities differentiates absent ratings and committed clears.</remarks>
    private NativeAcceptedTrackRating? ReadHostAcceptedRating(NativeTrackRatingTarget target, long currentRevision)
    {
        var row = database.GetCollection<BsonDocument>(NativeRatingCollection).FindById(HostNativeRatingId(target));
        if (row is null)
            return null;
        var rating = DecodeNativeHostAcceptedRating(row);
        return rating is not null && rating.AcceptedTrackRevision <= currentRevision
            ? rating : throw new IOException("Invalid accepted native rating in the host app database.");
    }

    /// <summary>Writes the exact host-owned accepted rating within its enclosing transaction.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities persists the compound key, explicit stars or clear, and accepted revision.</remarks>
    private void SaveHostAcceptedNativeTrackRating(NativeTrackRatingTarget target, NativeAcceptedTrackRating accepted) =>
        database.GetCollection<BsonDocument>(NativeRatingCollection).Upsert(new BsonDocument
        {
            ["_id"] = HostNativeRatingId(target), ["Rating"] = NativeRatingValue(accepted.Rating),
            ["AcceptedTrackRevision"] = accepted.AcceptedTrackRevision
        });

    /// <summary>Reads a typed rating from the accepted collection or its versioned host feed payload.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories preserves an explicit BSON null and rejects an absent or malformed value.</remarks>
    private static NativeAcceptedTrackRating? DecodeNativeHostAcceptedRating(BsonDocument row)
    {
        if (!row.ContainsKey("Rating") || !(row["Rating"].IsNull || row["Rating"].IsInt32) || !row["AcceptedTrackRevision"].IsInt64)
            return null;
        var accepted = new NativeAcceptedTrackRating(row["Rating"].IsInt32 ? row["Rating"].AsInt32 : null, row["AcceptedTrackRevision"].AsInt64);
        return accepted.IsValid() ? accepted : null;
    }

    /// <summary>Projects a host rating change only when its exact scope and accepted revision match the feed envelope.</summary>
    /// <remarks>2026-12-05: FR-RECORDS-001#ac-replicate and TR-RECORDS-ARCH-001#ac-litedb-repositories require full typed payload validation before delivery.</remarks>
    private static CatalogFeedChange? ProjectNativeHostRatingChange(BsonDocument row, Guid library, long revision) =>
        row["LibraryId"].IsGuid && row["LibraryId"].AsGuid == library && row["StableTrackId"].IsGuid &&
        row["StableTrackId"].AsGuid != Guid.Empty && DecodeNativeHostAcceptedRating(row) is { } accepted &&
        accepted.AcceptedTrackRevision == revision
            ? new(CatalogEntityKind.TrackRating, CatalogEntityOperation.Upsert, row["StableTrackId"].AsGuid, new ReplicaNativeTrackRating(accepted))
            : null;

    /// <summary>Projects the latest accepted rating rows into one fixed host snapshot.</summary>
    /// <remarks>2026-12-05: FR-RECORDS-001#ac-replicate preserves accepted native ratings when the incremental cursor must recover through a snapshot.</remarks>
    private IEnumerable<CatalogSnapshotRecord> ReadNativeRatingSnapshotRecords(Guid library, long upper, CancellationToken cancellationToken,
        bool nativeBaseline = false)
    {
        var rows = database.GetCollection<BsonDocument>(NativeRatingCollection).Find(Query.EQ(NativeRatingLibraryField, library));
        foreach (var row in rows.OrderBy(row => row["_id"].AsDocument["StableTrackId"]))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var track = row["_id"].AsDocument["StableTrackId"];
            var accepted = DecodeNativeHostAcceptedRating(row);
            if (!track.IsGuid || track.AsGuid == Guid.Empty || accepted is null || !nativeBaseline && accepted.AcceptedTrackRevision > upper)
                throw new IOException("Invalid accepted native rating in the host catalog snapshot.");
            yield return new(accepted.AcceptedTrackRevision,
                new(CatalogEntityKind.TrackRating, CatalogEntityOperation.Upsert, track.AsGuid, new ReplicaNativeTrackRating(accepted)));
        }
    }

    /// <summary>Replays only the original stored receipt for the same canonical rating intent.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories rejects changes to operation scope, value or expected revision.</remarks>
    private static HostOutcome<NativeTrackRatingReceipt> ReadNativeHostRatingReceipt(BsonDocument row, string fingerprint)
    {
        if (Text(row, "IntentFingerprint") != fingerprint || !row["Receipt"].IsDocument)
            return new HostOutcome<NativeTrackRatingReceipt>.Rejected("operation-intent-mismatch", Conflict: true);
        var receipt = row["Receipt"].AsDocument;
        if (Text(receipt, "Type") != NativeRatingReceiptType || !receipt["Version"].IsInt32 || receipt["Version"].AsInt32 != 1 ||
            !receipt["Result"].IsString)
            return new HostOutcome<NativeTrackRatingReceipt>.Rejected("operation-intent-mismatch", Conflict: true);
        return new HostOutcome<NativeTrackRatingReceipt>.Success(ReadStored<NativeTrackRatingReceipt>(receipt["Result"]));
    }

    /// <summary>Constructs the pinned compound host rating key.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities stores ratings independently of host or desktop native integer IDs.</remarks>
    private static BsonDocument HostNativeRatingId(NativeTrackRatingTarget target) => new()
    {
        ["LibraryId"] = target.LibraryId, ["StableTrackId"] = target.StableTrackId
    };

    /// <summary>Encodes an accepted rating using the exact BSON integer or explicit null type.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities preserves an accepted clear in storage and publication.</remarks>
    private static BsonValue NativeRatingValue(int? rating) => rating is { } stars ? new BsonValue(stars) : BsonValue.Null;
}
