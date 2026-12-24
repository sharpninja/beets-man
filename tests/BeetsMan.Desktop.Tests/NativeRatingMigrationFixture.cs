using System.Security.Cryptography;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;
using static BeetsMan.Testing.NativeReplicaMappingAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Identifies the committed owner feed revision and its ordered change payload.</summary>
/// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories observes the entire feed independently of notification delivery.</remarks>
internal sealed record HostRatingFeedEnvelope(Guid Library, long Revision, Guid Operation, Guid Origin, HostRatingFeedChange[] Changes);

/// <summary>Describes a persisted rating change as carried by the host feed.</summary>
/// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories verifies the version, operation and exact approved track rating.</remarks>
internal sealed record HostRatingFeedChange(int Version, string Kind, string Operation, Guid Track, int? Rating);

/// <summary>Observes reviewed rating migration and accepted app-owned state after reopen.</summary>
/// <remarks>2026-12-05: Observe FR-NATIVELIBRARY-001#ac-legacy-selection and TR-RECORDS-ARCH-001#ac-litedb-repositories rating ownership across reviewed cutover and replay.</remarks>
internal interface INativeRatingMigration
{
    RatingReview Review(RatingScope key, RatingIntent intent, Guid[] candidates, int expectedRevision, bool canceled, bool edit = false);
    string Apply(Guid approval, bool interrupt = false);
    RatingIntent[] ReadAcceptedOperations();
    AcceptedRating? ReadCurrent(RatingScope key);
    RatingOwnerObservation ObserveOwner(RatingScope key, Guid operation);
    void SeedDestination(AcceptedRating rating);
    void ObserveNativeRevision(RatingScope scope, int revision);
    void SeedHostFeed(Guid library, long revision, Guid recipient, bool active = true);
    /// <summary>Reads one exact feed revision and the independently persisted recipient set.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories exposes missing feed rows and all persisted changes after reopening the owner.</remarks>
    /// <param name="library">The owning library.</param>
    /// <param name="revision">The exact feed revision to inspect.</param>
    /// <returns>The library head, any persisted feed envelope, and the delivery recipients.</returns>
    (long Head, HostRatingFeedEnvelope? Feed, Guid[] Recipients) ReadHostFeed(Guid library, long revision);
    int[] ReadLegacyValues();
    string[] ReadOriginalAssets();
    int CountPublished();
}

/// <summary>Seeds rating and media inputs and fresh desktop or host providers.</summary>
/// <remarks>2026-12-05: Observe FR-NATIVELIBRARY-001#ac-legacy-selection and TR-RECORDS-ARCH-001#ac-litedb-repositories rating ownership across reviewed cutover and replay.</remarks>
internal sealed class NativeRatingMigrationFixture : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("beets-mock-rating-");
    private readonly string legacy;
    private readonly string catalog;
    private readonly string audio;

    internal NativeRatingMigrationFixture()
    {
        legacy = Path.Combine(directory.FullName, "legacy-ratings.json");
        catalog = Path.Combine(directory.FullName, "native-catalog.bin");
        audio = Path.Combine(directory.FullName, "audio.flac");
        File.WriteAllText(legacy, "[4,2,5]");
        File.WriteAllBytes(catalog, [12, 13, 14]);
        File.WriteAllBytes(audio, [21, 22, 23]);
    }

    internal INativeRatingMigration Attach(string role, string fault, Guid other) =>
        new Provider(Path.Combine(directory.FullName, role + "-ratings.db"), legacy, catalog, audio, fault, other,
            role.StartsWith("registered-host", StringComparison.Ordinal));

    public void Dispose() => directory.Delete(recursive: true);

    private sealed class Provider(string path, string legacy, string catalog, string audio, string fault, Guid other, bool host) : INativeRatingMigration
    {
        private sealed record ApprovedRating(RatingScope Key, RatingIntent Intent, AcceptedRating? PreviousDestination);
        private string Operations => host ? "operation_receipts" : "pending_operations";
        private const string AcceptedRatings = "accepted_track_ratings";
        private const string NativeKeys = "native_entity_keys";
        private const string HostFeed = "revision_changes";
        private const string HostHeads = "revision_heads";
        private const string Deliveries = "notification_deliveries";
        private static readonly Guid Origin = Guid.Parse("26904a75-d645-4cfb-9cf3-d52448e07ea4");
        private string Reviews => path + ".reviews";
        /// <summary>Locates the independent native revision at the exact approved catalog and track.</summary>
        /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-legacy-selection must distinguish native revisions at different mapped tracks.</remarks>
        private string Revision(RatingScope scope) => $"{path}.{scope.Library:N}.{scope.LocalCatalog:N}.{scope.Track:N}.native-revision";

        /// <summary>Persists the owning native item's newly observed revision for subsequent stale-intent comparisons.</summary>
        /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-legacy-selection rejects reviews invalidated by an owning native revision change.</remarks>
        /// <param name="scope">The exact native library, catalog and mapped track.</param>
        /// <param name="revision">The observed revision at that native owner.</param>
        public void ObserveNativeRevision(RatingScope scope, int revision) =>
            File.WriteAllText(Revision(scope), revision.ToString(System.Globalization.CultureInfo.InvariantCulture));

        /// <summary>Looks up a native revision by the reviewed track's complete scope.</summary>
        /// <remarks>2026-12-05: TEST-NATIVELIBRARY-001#ac-mock-then-bind preserves a replaceable exact native lookup.</remarks>
        private int ReadRevision(RatingScope scope)
        {
            var file = Revision(scope);
            return File.Exists(file) ? int.Parse(File.ReadAllText(file), System.Globalization.CultureInfo.InvariantCulture) : -1;
        }

        /// <summary>Reviews a unique, current mapped item and persists the approved before-value and scope.</summary>
        /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-legacy-selection compares the exact selected native revision before approval.</remarks>
        public RatingReview Review(RatingScope key, RatingIntent intent, Guid[] candidates, int expectedRevision, bool canceled, bool edit = false)
        {
            if (canceled) return new(null, "canceled");
            if (candidates.Length != 1 || candidates[0] != intent.Track || key.Track != intent.Track) return new(null, "ambiguous-native-item");
            if (intent.NativeRevision != expectedRevision || expectedRevision != ReadRevision(key)) return new(null, "stale-review");
            var destination = ReadCurrent(key);
            if (destination is not null && !edit)
            {
                return new(null, destination.Value == intent.Rating ? "same-destination" : "conflicting-destination");
            }
            var approved = ReadApproved();
            var existing = approved.SingleOrDefault(review => review.Intent.Operation == intent.Operation);
            if (existing is not null && (existing.Key != key || existing.Intent != intent)) return new(null, "stale-review");
            if (existing is null)
            {
                approved.Add(new(key, intent, destination));
                File.WriteAllText(Reviews, JsonSerializer.Serialize(approved));
            }
            return new(intent.Operation, "reviewable");
        }

        /// <summary>Applies one approved rating in the owner transaction and rolls back interrupted effects.</summary>
        /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories and FR-NATIVELIBRARY-001#ac-legacy-selection keep scoped rating, revision, receipt and host feed together.</remarks>
        /// <param name="approval">The token for the prepared scoped value and revision.</param>
        /// <param name="interrupt">Forces a rollback after staging the owning effects.</param>
        /// <returns>The review, commit or interruption outcome.</returns>
        public string Apply(Guid approval, bool interrupt = false)
        {
            var reviewed = ReadApproved().SingleOrDefault(value => value.Intent.Operation == approval);
            if (reviewed is null) return "unapproved";
            var operation = reviewed.Intent;
            using var store = new LiteDatabase(path);
            var ratings = store.GetCollection<BsonDocument>(AcceptedRatings);
            var records = store.GetCollection<BsonDocument>(Operations);
            var originKey = $"{Origin:N}/{operation.Operation:N}";
            var wasApplied = records.FindById(originKey) is not null;
            if (wasApplied && fault != "duplicate retry") return "already-applied";
            var nativeScope = fault == "read different native track" ? reviewed.Key with { Track = other } : reviewed.Key;
            if (operation.NativeRevision != ReadRevision(nativeScope) && fault != "stale review writes") return "stale-review";
            if (fault != "stale destination writes" && !wasApplied &&
                ReadRating(ratings, reviewed.Key) != reviewed.PreviousDestination) return "stale-destination";
            var persisted = fault == "wrong track" ? operation with { Track = other } : operation;
            if (persisted.Rating is null && fault == "clear lost") persisted = persisted with { Rating = 4 };
            var current = new AcceptedRating(reviewed.Key with { Track = persisted.Track }, persisted.Operation, persisted.Rating,
                persisted.NativeRevision);
            var position = records.Count() + 1;
            var keys = store.GetCollection<BsonDocument>(NativeKeys);
            _ = store.BeginTrans();
            if (fault == "discard other rating") ratings.DeleteAll();
            WriteRating(ratings, current);
            keys.Upsert(MappedEntity(current));
            records.Insert(new BsonDocument
            {
                ["_id"] = wasApplied ? $"{originKey}/duplicate-{position}" : originKey,
                ["OriginInstanceId"] = Origin, ["OperationId"] = persisted.Operation, ["Scope"] = NativeKey(current.Key),
                ["Position"] = position, ["Receipt"] = new BsonDocument
                    { ["Type"] = "RatingAccepted", ["Version"] = 1, ["Result"] = JsonSerializer.Serialize(persisted) }
            });
            if (host && fault != "missing rating feed") AppendHostFeed(store, current);
            if (interrupt)
            {
                _ = store.Rollback();
                return "interrupted";
            }
            _ = store.Commit();
            return "written";
        }

        /// <summary>Reads durable rating receipts in transaction order.</summary>
        /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories observes replays independently of the accepted value.</remarks>
        public RatingIntent[] ReadAcceptedOperations()
        {
            using var store = new LiteDatabase(path);
            return store.GetCollection<BsonDocument>(Operations).FindAll().OrderBy(row => row["Position"].AsInt32)
                .Select(row => JsonSerializer.Deserialize<RatingIntent>(row["Receipt"].AsDocument["Result"].AsString)!).ToArray();
        }

        /// <summary>Reopens the accepted app-owned rating by its library and stable track identity.</summary>
        /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-legacy-selection and TR-RECORDS-ARCH-001#ac-litedb-repositories verify owning state through the pinned key.</remarks>
        /// <param name="key">The library and stable track lookup within the selected native catalog context.</param>
        /// <returns>The accepted scoped rating, or null when none has been stored.</returns>
        public AcceptedRating? ReadCurrent(RatingScope key)
        {
            using var store = new LiteDatabase(path);
            return ReadRating(store.GetCollection<BsonDocument>(AcceptedRatings), key);
        }

        /// <summary>Seeds a different owned rating and its mapped revision independently of the operation under review.</summary>
        /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-legacy-selection preserves accepted values at unrelated keys.</remarks>
        public void SeedDestination(AcceptedRating rating)
        {
            using var store = new LiteDatabase(path);
            WriteRating(store.GetCollection<BsonDocument>(AcceptedRatings), rating);
            store.GetCollection<BsonDocument>(NativeKeys).Upsert(MappedEntity(rating));
        }

        /// <summary>Reopens the owner and reads the exact scoped value, mapped revision, receipt and host publication position.</summary>
        /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories observes both rollback and committed readback.</remarks>
        public RatingOwnerObservation ObserveOwner(RatingScope key, Guid operation)
        {
            using var store = new LiteDatabase(path);
            var entity = NativeKey(key);
            var record = store.GetCollection<BsonDocument>(Operations).FindById($"{Origin:N}/{operation:N}");
            var feed = store.GetCollection<BsonDocument>(HostFeed).Find(Query.EQ("OperationId", operation))
                .LastOrDefault(row => row["LibraryId"].AsGuid == key.Library);
            var native = store.GetCollection<BsonDocument>(NativeKeys).FindById(entity);
            return new(ReadRating(store.GetCollection<BsonDocument>(AcceptedRatings), key),
                native?["LastObservedRevision"].AsInt64 is { } observed ? (int)observed : null,
                record is null || !record["Scope"].Equals(entity) ? null : JsonSerializer.Deserialize<RatingIntent>(record["Receipt"].AsDocument["Result"].AsString),
                feed?["Revision"].AsInt64);
        }

        /// <summary>Seeds an independent library feed head and the peer authorized to receive its next revision.</summary>
        /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories checks host publication cannot use an unrelated library's head.</remarks>
        /// <param name="library">The library that owns the feed and registration.</param>
        /// <param name="revision">The existing feed head.</param>
        /// <param name="recipient">The registered instance used as an independent candidate.</param>
        /// <param name="active">Whether the candidate is eligible for host delivery.</param>
        public void SeedHostFeed(Guid library, long revision, Guid recipient, bool active = true)
        {
            using var store = new LiteDatabase(path);
            store.GetCollection<BsonDocument>(HostHeads).Upsert(new BsonDocument { ["_id"] = library, ["CurrentRevision"] = revision });
            store.GetCollection<BsonDocument>("registered_instances").Upsert(new BsonDocument
                { ["_id"] = recipient, ["LibraryId"] = library, ["Status"] = active ? "Active" : "Inactive" });
        }

        /// <summary>Reads the committed feed envelope and all ordered changes independently of notification deliveries.</summary>
        /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories exposes any appended unapproved change and detects a feed row left by rollback.</remarks>
        /// <param name="library">The owning library.</param>
        /// <param name="revision">The exact feed revision to inspect.</param>
        /// <returns>The retained feed head, any feed envelope, and every delivery belonging to the selected revision.</returns>
        public (long Head, HostRatingFeedEnvelope? Feed, Guid[] Recipients) ReadHostFeed(Guid library, long revision)
        {
            using var store = new LiteDatabase(path);
            var head = store.GetCollection<BsonDocument>(HostHeads).FindById(library)?["CurrentRevision"].AsInt64 ?? 0;
            var key = FeedKey(library, revision);
            var feed = store.GetCollection<BsonDocument>(HostFeed).FindById(key);
            var deliveries = store.GetCollection<BsonDocument>(Deliveries)
                .Find(Query.And(Query.EQ("LibraryId", library), Query.EQ("Revision", revision)))
                .Select(row => row["RecipientInstanceId"].AsGuid).Order().ToArray();
            if (feed is null) return (head, null, deliveries);
            var changes = feed["Changes"].AsArray.Select(change =>
            {
                var row = change.AsDocument;
                var payload = row["Payload"].AsDocument;
                return new HostRatingFeedChange(row["Version"].AsInt32, row["Kind"].AsString, row["Operation"].AsString,
                    payload["StableTrackId"].AsGuid, payload["Rating"].IsNull ? null : payload["Rating"].AsInt32);
            }).ToArray();
            return (head, new HostRatingFeedEnvelope(feed["LibraryId"].AsGuid, feed["Revision"].AsInt64,
                feed["OperationId"].AsGuid, feed["OriginInstanceId"].AsGuid, changes), deliveries);
        }

        /// <summary>Publishes a scoped versioned rating change and its authorized pending deliveries.</summary>
        /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories keeps publication with the rating, mapping and receipt and tests unauthorized additions to either persisted set.</remarks>
        /// <param name="store">The LiteDB instance with an open owning transaction.</param>
        /// <param name="rating">The exact accepted track rating to publish.</param>
        private void AppendHostFeed(LiteDatabase store, AcceptedRating rating)
        {
            var library = rating.Key.Library;
            var heads = store.GetCollection<BsonDocument>(HostHeads);
            var position = (heads.FindById(library)?["CurrentRevision"].AsInt64 ?? 0) + 1;
            heads.Upsert(new BsonDocument { ["_id"] = library, ["CurrentRevision"] = position });
            var key = FeedKey(library, position);
            var changes = new BsonArray { BuildRatingChange(rating.Key.Track, rating.Value) };
            if (fault == "append unapproved rating change") changes.Add(BuildRatingChange(other, 1));
            store.GetCollection<BsonDocument>(HostFeed).Insert(new BsonDocument
            {
                ["_id"] = key, ["LibraryId"] = library, ["Revision"] = position, ["OperationId"] = rating.Receipt,
                ["OriginInstanceId"] = Origin,
                ["Changes"] = changes
            });
            var instances = store.GetCollection<BsonDocument>("registered_instances").Find(Query.EQ("LibraryId", library))
                .Where(row => (row["Status"].AsString == "Active" || fault == "deliver rating to inactive peer") &&
                    row["_id"].AsGuid != Origin);
            foreach (var instance in instances)
            {
                var recipient = instance["_id"].AsGuid;
                store.GetCollection<BsonDocument>(Deliveries).Insert(new BsonDocument { ["_id"] = $"{key}/{recipient:N}",
                    ["FeedKey"] = key, ["LibraryId"] = library, ["RecipientInstanceId"] = recipient, ["Revision"] = position, ["Status"] = "Pending" });
            }
        }

        /// <summary>Builds the versioned feed document for one track rating.</summary>
        /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories keeps the approved first item intact when testing an unauthorized appended item.</remarks>
        /// <param name="track">The stable track identity in the feed payload.</param>
        /// <param name="value">The rating or explicit null clear.</param>
        /// <returns>The complete persisted change entry.</returns>
        private static BsonDocument BuildRatingChange(Guid track, int? value) => new()
        {
            ["Version"] = 1, ["Kind"] = "TrackRating", ["Operation"] = "Upsert",
            ["Payload"] = new BsonDocument { ["StableTrackId"] = track, ["Rating"] = NullableRating(value) }
        };

        private static string FeedKey(Guid library, long revision) => FormattableString.Invariant($"{library:N}/{revision}");
        private static BsonValue NullableRating(int? rating) => rating is { } value ? new BsonValue(value) : BsonValue.Null;
        private static BsonDocument RatingKey(RatingScope key) => new() { ["LibraryId"] = key.Library, ["StableTrackId"] = key.Track };
        private static BsonDocument NativeKey(RatingScope key) => new() { ["LibraryId"] = key.Library, ["EntityKind"] = "Item", ["StableEntityId"] = key.Track };
        private static BsonDocument MappedEntity(AcceptedRating rating) => new()
        {
            ["_id"] = NativeKey(rating.Key), ["LocalCatalogId"] = rating.Key.LocalCatalog, ["LastObservedRevision"] = (long)rating.NativeRevision
        };

        private static AcceptedRating? ReadRating(ILiteCollection<BsonDocument> ratings, RatingScope key) =>
            ratings.FindById(RatingKey(key)) is { } row ? new(key, row["Receipt"].AsGuid,
                row["Rating"].IsNull ? null : row["Rating"].AsInt32, (int)row["AcceptedTrackRevision"].AsInt64) : null;

        private static void WriteRating(ILiteCollection<BsonDocument> ratings, AcceptedRating rating) =>
            ratings.Upsert(new BsonDocument { ["_id"] = RatingKey(rating.Key), ["Receipt"] = rating.Receipt,
                ["Rating"] = NullableRating(rating.Value), ["AcceptedTrackRevision"] = (long)rating.NativeRevision });

        private List<ApprovedRating> ReadApproved() => File.Exists(Reviews)
            ? JsonSerializer.Deserialize<List<ApprovedRating>>(File.ReadAllText(Reviews))! : [];

        public int[] ReadLegacyValues() => JsonSerializer.Deserialize<int[]>(File.ReadAllText(legacy))!;

        public string[] ReadOriginalAssets() => [Digest(catalog), Digest(audio)];

        public int CountPublished() => Directory.GetFiles(Path.GetDirectoryName(path)!, "*.publication").Length;

        private static string Digest(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
    }
}
