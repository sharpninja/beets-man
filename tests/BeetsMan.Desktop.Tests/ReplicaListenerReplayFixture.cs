using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Tests;

/// <summary>Persists independent app-owned listener intents and records transport acknowledgment outside their owning transaction.</summary>
/// <remarks>2026-12-05: Exercise FR-LIBRARYREPLICA-001#ac-durable-reconciliation and TR-RECORDS-ARCH-001#ac-litedb-repositories across listener rollback and duplicate delivery.</remarks>
internal sealed class ReplicaListenerReplayFixture : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("beets-mock-listener-replay-");

    /// <summary>Defines the exact approved inbound owner, operation, native match, and ordered listener value.</summary>
    internal sealed record Intent(string Library, string Catalog, string Agreement, string Origin, string Operation,
        string Kind, string StableEntity, int ExpectedRevision, string Before, string Accepted)
    {
        /// <summary>Derives the persisted listener journal identity from the exact library, catalog, agreement, origin and operation.</summary>
        /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation and TEST-LIBRARYREPLICA-001#ac-mock-then-bind can resume without resubmitting the payload.</remarks>
        internal ListenerOperationKey OperationKey => new(Library, Catalog, Agreement, Origin, Operation);
    }

    /// <summary>Identifies the durable listener request without repeating its approved payload.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation resumes from the scoped operation key alone.</remarks>
    internal sealed record ListenerOperationKey(string Library, string Catalog, string Agreement, string Origin, string Operation);

    internal sealed record Accepted(string Value, int Revision, int AppliedCount);
    internal sealed record Conflict(Intent Intent, Accepted Other);
    internal sealed record Receipt(Intent Intent, Accepted Result);

    /// <summary>Captures only explicit sender and acknowledgment calls from a workflow attempt.</summary>
    internal sealed class Transport
    {
        internal List<ListenerOperationKey> Requests { get; } = [];
        internal List<Receipt> Sent { get; } = [];
        internal void Acknowledge(Receipt outcome) => Sent.Add(outcome);

        /// <summary>Records an outbound request for the originating peer to send the operation again.</summary>
        /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation rejects sender resend when a durable listener intent exists.</remarks>
        internal void RequestResend(ListenerOperationKey operation) => Requests.Add(operation);
    }

    internal Owner Attach(string role, Transport transport) => new(directory.CreateSubdirectory(role).FullName, role, transport);

    public void Dispose() => directory.Delete(recursive: true);

    /// <summary>Owns a separate desktop or registered-host LiteDB store and a retained, pre-mutation journal.</summary>
    internal sealed class Owner(string root, string role, Transport transport)
    {
        private string Database => Path.Combine(root, "listener.db");
        private const string Records = "listening_records";
        private string Playlists => role == "desktop" ? "catalog_playlists" : "saved_playlists";
        private string Receipts => role == "desktop" ? "pending_operations" : "operation_receipts";
        private string Delivery => role == "desktop" ? "sync_checkpoints" : "listener_delivery";
        private static string Key(ListenerOperationKey key) => $"{key.Library}/{key.Catalog}/{key.Agreement}/{key.Origin}/{key.Operation}";
        private static string Entity(Intent intent) => $"{intent.Library}/{intent.Catalog}/{intent.Kind}/{intent.StableEntity}";
        private string Journal(ListenerOperationKey key) =>
            Path.Combine(root, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Key(key)))) + ".json");

        /// <summary>Seeds the application-owned value in the collection that owns its entity kind.</summary>
        /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories gives playlists and listening records distinct owners.</remarks>
        /// <param name="lookup">The recorded owner scope and entity.</param>
        /// <param name="current">An independently supplied value and revision.</param>
        internal void Seed(Intent lookup, Accepted current)
        {
            using var db = new LiteDatabase(Database);
            Write(db.GetCollection<BsonDocument>(lookup.Kind == "Playlist" ? Playlists : Records), Entity(lookup), current);
        }

        /// <summary>Stores one immutable reviewed listener intent before any app-owned effect.</summary>
        /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation reuses the originally prepared intent without a sender request.</remarks>
        internal void Prepare(Intent intent)
        {
            using var file = new FileStream(Journal(intent.OperationKey), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            JsonSerializer.Serialize(file, intent);
            file.Flush(flushToDisk: true);
        }

        /// <summary>Reads the owning listener value and validates operation receipt and delivery checkpoint together.</summary>
        /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories identifies the exact durable listener outcome before acknowledgment.</remarks>
        internal (Accepted? Value, Receipt? Receipt, int? Checkpoint) Observe(Intent intent)
        {
            using var db = new LiteDatabase(Database);
            return (Read<Accepted>(db.GetCollection<BsonDocument>(intent.Kind == "Playlist" ? Playlists : Records), Entity(intent)),
                Read<Receipt>(db.GetCollection<BsonDocument>(Receipts), Key(intent.OperationKey)),
                Read<DeliveryPosition>(db.GetCollection<BsonDocument>(Delivery), Key(intent.OperationKey))?.Revision);
        }

        /// <summary>Reads the conflict for an attempted operation from the durable owning state.</summary>
        /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation preserves both conflicting values and revisions after reopen.</remarks>
        /// <param name="intent">The rejected operation used to identify its stored conflict.</param>
        /// <returns>The conflict, or null if the operation did not conflict.</returns>
        internal Conflict? ObserveConflict(Intent intent)
        {
            using var store = new LiteDatabase(Database);
            return Read<Conflict>(store.GetCollection<BsonDocument>("conflicts"), Key(intent.OperationKey));
        }

        /// <summary>Reads the exact scoped key from both independent owners even when a writer chooses the wrong collection.</summary>
        /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories checks playlist effects belong in the playlist store.</remarks>
        internal (Accepted? Playlist, Accepted? Listening) ObserveOwners(Intent intent)
        {
            using var store = new LiteDatabase(Database);
            var entity = Entity(intent);
            var playlistCollection = role == "desktop" ? "catalog_playlists" : "saved_playlists";
            return (Read<Accepted>(store.GetCollection<BsonDocument>(playlistCollection), entity),
                Read<Accepted>(store.GetCollection<BsonDocument>("listening_records"), entity));
        }

        /// <summary>Reopens an approved intent, rolls back all app-owned effects on failure, or acknowledges matching durable readback.</summary>
        /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation and TR-RECORDS-ARCH-001#ac-litedb-repositories cover retry after lost acknowledgment.</remarks>
        /// <param name="operation">The scoped operation key used to rediscover the reviewed immutable intent.</param>
        /// <param name="fault">A deliberate delivery fault for the expected-negative controls.</param>
        /// <returns>Whether the persisted intent could be delivered or replayed.</returns>
        internal bool Deliver(ListenerOperationKey operation, string fault)
        {
            if (fault == "resend listener approval") transport.RequestResend(operation);
            var file = Journal(operation);
            if (!File.Exists(file)) return false;
            var key = JsonSerializer.Deserialize<Intent>(File.ReadAllText(file));
            if (key is null || key.OperationKey != operation) return false;
            using (var store = new LiteDatabase(Database))
            {
                var vals = store.GetCollection<BsonDocument>(key.Kind == "Playlist" ? Playlists : Records);
                var receipts = store.GetCollection<BsonDocument>(Receipts);
                var delivery = store.GetCollection<BsonDocument>(Delivery);
                var current = Read<Accepted>(vals, Entity(key));
                if (current is null) return false;
                var previous = Read<Receipt>(receipts, Key(operation));
                if (previous is null || fault == "duplicate listener effect")
                {
                    if (previous is null && (current.Revision != key.ExpectedRevision || current.Value != key.Before))
                    {
                        Write(store.GetCollection<BsonDocument>("conflicts"), Key(operation), new Conflict(key, current));
                        return false;
                    }
                    var accepted = new Accepted(key.Accepted, current.Revision + 1, current.AppliedCount + 1);
                    _ = store.BeginTrans();
                    var destination = fault == "playlist writes listening record" && key.Kind == "Playlist"
                        ? store.GetCollection<BsonDocument>(Records)
                        : vals;
                    Write(destination, Entity(key), accepted);
                    var pending = new Receipt(key, accepted);
                    Write(receipts, Key(operation), pending);
                    Write(delivery, Key(operation), new DeliveryPosition(accepted.Revision));
                    if (fault is "abort listener" or "ack rolled back listener")
                    {
                        if (fault == "ack rolled back listener") transport.Acknowledge(pending);
                        _ = store.Rollback();
                        return false;
                    }
                    _ = store.Commit();
                }
            }
            if (fault == "lose acknowledgment") return true;
            var verified = Observe(key);
            if (verified.Receipt is not { } outcome || outcome.Intent != key ||
                outcome.Result != verified.Value || outcome.Result.Revision != verified.Checkpoint) return false;
            transport.Acknowledge(outcome);
            return true;
        }

        private sealed record DeliveryPosition(int Revision);

        private static T? Read<T>(ILiteCollection<BsonDocument> docs, string id) where T : class =>
            docs.FindById(id) is { } row ? JsonSerializer.Deserialize<T>(row["value"].AsString) : null;

        private static void Write<T>(ILiteCollection<BsonDocument> docs, string id, T value) =>
            docs.Upsert(new BsonDocument { ["_id"] = id, ["value"] = JsonSerializer.Serialize(value) });
    }
}
