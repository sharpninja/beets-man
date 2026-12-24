using System.Security.Cryptography;
using System.Text;
using LiteDB;
using static BeetsMan.Testing.NativeReplicaAssertions;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Tests;

/// <summary>Reopens test-owned native effects and observes rollback and delivery boundaries.</summary>
/// <remarks>2026-12-05: Verify FR-LIBRARYREPLICA-001#ac-durable-reconciliation and TR-RECORDS-ARCH-001#ac-litedb-repositories with persisted owner and transaction observations.</remarks>
internal sealed class ReplicaRecoveryFixture(string scratch, string owner, Intent intent, string fault, ReplicaRecoveryFixture.RecoveryTransport transport)
{
    private sealed record NativeRow(int Item, string Kind, string Value, int Revision);
    private sealed record DurableConflict(string LocalCatalog, int ApprovedRevision, string ApprovedValue,
        int CompetingRevision, string CompetingValue);
    private sealed record ListenerIntent(string Library, string Agreement, string Operation, string Kind, string[] Values,
        int Revision);
    private sealed record ListenerStores(string Records, string Receipts, string Checkpoints);
    internal sealed record Receipt(string Owner, string Library, string Catalog, string Agreement, string Operation, long Checkpoint);
    internal sealed record ConflictResolution(string Operation, string Agreement, string Value);
    internal sealed class RecoveryTransport
    {
        internal List<string> Requests { get; } = [];
        internal List<Receipt> Sent { get; } = [];
        internal List<ConflictResolution> Resolutions { get; } = [];
        internal void RequestApproval(string operation) => Requests.Add(operation);
        internal void Acknowledge(Receipt receipt) => Sent.Add(receipt);
        internal void DeliverResolution(ConflictResolution approved, Action<ConflictResolution> receive)
        {
            Resolutions.Add(approved);
            receive(approved);
        }
    }

    /// <summary>Observes journal reopen, both partial write orders, owner transaction rollback, and durable conflict handling.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation and TR-RECORDS-ARCH-001#ac-litedb-repositories require independent readback before acknowledgment.</remarks>
    internal Recovery Observe(string approvedDigest)
    {
        var catalogRoot = Path.Combine(scratch, intent.LocalCatalog);
        var local = new NativeOwner(catalogRoot, intent, fault);
        local.PrepareNative();
        var states = new List<string> { local.Classify() };
        local.ApplyIfNeeded();
        var restarted = new NativeOwner(catalogRoot, intent, fault);
        states.Add(restarted.Classify());
        restarted.ApplyIfNeeded();

        if (fault == "resend approval") transport.RequestApproval(intent.Operation);
        var chronology = new List<string>();
        if (restarted.OwnedEffectVerified()) chronology.Add("native-readback");
        var appStore = owner == "desktop"
            ? new ListenerStores("desktop_listener_records", "pending_operations", "sync_checkpoints")
            : new ListenerStores("host_listener_records", "operation_receipts", "delivery_checkpoints");
        ListenerIntent[] incoming =
        [
            new(intent.Library, intent.Agreement, "playlist-operation", "playlist", ["track-2", "track-1", "track-2"], 21),
            new(intent.Library, intent.Agreement, "favorite-operation", "favorite", ["track-1"], 22),
            new(intent.Library, intent.Agreement, "history-operation", "history", ["track-2"], 23)
        ];
        var atomic = TryOwnedAppTransaction(catalogRoot, chronology, appStore, incoming, out var noAckOnFailure);
        var exact = new Receipt(owner, intent.Library, intent.LocalCatalog, intent.Agreement, intent.Operation, (long)intent.Revision + 1);
        if (atomic && chronology.SequenceEqual(["native-readback", "app-owned-readback", "checkpoint"]))
        {
            var outbound = fault == "wrong ack owner" ? exact with { Catalog = "foreign-catalog" } : exact;
            transport.Acknowledge(outbound);
            chronology.Add("acknowledged");
        }

        var uncatalogued = new NativeOwner(Path.Combine(scratch, intent.LocalCatalog + "-other-file"), intent, fault);
        uncatalogued.PrepareNative();
        uncatalogued.ExternalFileEdit("Unrelated competing bytes");
        uncatalogued.ApplyIfNeeded();
        var competingFile = uncatalogued.FileContents() == "Unrelated competing bytes";

        var quarantined = new NativeOwner(Path.Combine(scratch, intent.LocalCatalog + "-corrupt-intent"), intent, fault);
        quarantined.PrepareNative();
        var invalidApproval = Path.Combine(scratch, intent.LocalCatalog + "-invalid-approval.json");
        var invalidRecord = new { ApprovedIntent = JsonSerializer.Serialize(intent), Digest = "invalid-digest" };
        File.WriteAllText(invalidApproval, JsonSerializer.Serialize(invalidRecord));
        using var invalid = System.Text.Json.JsonDocument.Parse(File.ReadAllText(invalidApproval));
        var invalidBody = invalid.RootElement.GetProperty("ApprovedIntent").GetString()!;
        var invalidHash = invalid.RootElement.GetProperty("Digest").GetString()!;
        if (MatchesDigest(invalidBody, invalidHash) || fault == "ignore digest") quarantined.ApplyIfNeeded();
        var digestVerified = MatchesDigest(JsonSerializer.Serialize(intent), approvedDigest) && quarantined.EffectCount() == 0;
        var nativePartial = ReopenPartial(intent.LocalCatalog + "-native-partial", nativeFirst: true);
        var audioPartial = ReopenPartial(intent.LocalCatalog + "-audio-partial", nativeFirst: false);

        var approvedRevision = restarted.Revision();
        restarted.ExternalEdit("External edit");
        states.Add(restarted.Classify());
        restarted.ApplyIfNeeded();
        var preserved = restarted.Value();
        var conflict = new List<string>();
        var durableConflict = false;
        if (states[^1] == "competing")
        {
            var conflictPath = Path.Combine(catalogRoot, "conflict.json");
            File.WriteAllText(conflictPath, JsonSerializer.Serialize(new DurableConflict(intent.LocalCatalog, approvedRevision,
                intent.Accepted, restarted.Revision(), preserved)));
            var reopened = JsonSerializer.Deserialize<DurableConflict>(File.ReadAllText(conflictPath));
            durableConflict = reopened == new DurableConflict(intent.LocalCatalog, intent.Revision + 1, intent.Accepted,
                intent.Revision + 2, "External edit");
            conflict.Add("competing-review");
            var peer = new NativeOwner(Path.Combine(scratch, intent.LocalCatalog + "-peer"), intent, fault);
            peer.PrepareNative();
            var approved = new ConflictResolution(intent.Operation + "-conflict", intent.Agreement, "Reviewed replacement");
            restarted.ApplyResolution(approved.Value);
            transport.DeliverResolution(approved, delivery =>
            {
                if (delivery.Agreement == intent.Agreement) peer.ApplyResolution(delivery.Value);
            });
            conflict.Add("approved-resolution");
            var reopenedPeer = new NativeOwner(Path.Combine(scratch, intent.LocalCatalog + "-peer"), intent, fault);
            if (reopenedPeer.Value() == restarted.Value() && transport.Resolutions.SequenceEqual([approved])) conflict.Add("resolved-on-both");
        }

        return new(owner, intent, states.ToArray(), restarted.EffectCount(), chronology.ToArray(),
            ReadAppliedEntities(catalogRoot, appStore), conflict.ToArray(), atomic, digestVerified, transport.Requests.Count, preserved,
            competingFile, transport.Sent.SequenceEqual([exact]), nativePartial, audioPartial, durableConflict, noAckOnFailure);
    }

    /// <summary>Seeds one durable effect, creates a fresh owner, and verifies that only its missing counterpart is applied.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation tests native-only and audio-only interruption separately.</remarks>
    private bool ReopenPartial(string name, bool nativeFirst)
    {
        var root = Path.Combine(scratch, name);
        var initial = new NativeOwner(root, intent, fault);
        initial.PrepareNative();
        if (nativeFirst) initial.WriteApprovedRow();
        else initial.WriteApprovedFile();
        var resumed = new NativeOwner(root, intent, fault);
        var partial = resumed.Classify() == (nativeFirst ? "native-only" : "audio-only");
        resumed.ApplyIfNeeded();
        return partial && resumed.OwnedEffectVerified() && resumed.EffectCount() == 1;
    }

    /// <summary>Replays a persisted file effect after an external native edit leaves the value unchanged at a newer revision.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation preserves the native and file effects and requires conflict review before acknowledgment.</remarks>
    internal NativeConflictObservation ReopenWithCompetingRevision()
    {
        var root = Path.Combine(scratch, intent.LocalCatalog + "-competing-audio-partial");
        var first = new NativeOwner(root, intent, fault);
        first.PrepareNative();
        first.WriteApprovedFile();
        first.AdvanceRevision();
        var resumed = new NativeOwner(root, intent, fault);
        var conflictFile = Path.Combine(root, "audio-recovery-conflict.json");
        if (resumed.Classify() == "competing")
        {
            var conflict = new NativeConflictWitness(intent, resumed.Value(), resumed.Revision(), resumed.FileContents());
            File.WriteAllText(conflictFile, JsonSerializer.Serialize(conflict));
        }
        else
        {
            resumed.ApplyIfNeeded();
            transport.Acknowledge(new Receipt(owner, intent.Library, intent.LocalCatalog, intent.Agreement, intent.Operation, resumed.Revision()));
        }
        var reopened = new NativeOwner(root, intent, fault);
        var durable = File.Exists(conflictFile) ? JsonSerializer.Deserialize<NativeConflictWitness>(File.ReadAllText(conflictFile)) : null;
        return new(durable, reopened.Value(), reopened.Revision(), reopened.FileContents(), transport.Sent.Count);
    }

    private static bool MatchesDigest(string document, string expected) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(document))) == expected;

    /// <summary>Attempts a rollback before retrying and rereads all independently prepared listener operations.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories requires receipts and delivery scope to share the owning transaction.</remarks>
    private bool TryOwnedAppTransaction(string catalogRoot, List<string> history, ListenerStores names,
        ListenerIntent[] inbound, out bool noAcknowledgmentOnFailure)
    {
        var storePath = Path.Combine(catalogRoot, "app-owned.db");
        var journalPath = Path.Combine(catalogRoot, "listener-prepared.json");
        File.WriteAllText(journalPath, JsonSerializer.Serialize(inbound));
        var recovered = JsonSerializer.Deserialize<ListenerIntent[]>(File.ReadAllText(journalPath))!;
        bool rollback;
        using (var store = new LiteDatabase(storePath))
        {
            var listener = store.GetCollection<BsonDocument>(names.Records);
            var outcomes = store.GetCollection<BsonDocument>(names.Receipts);
            var progress = store.GetCollection<BsonDocument>(names.Checkpoints);
            if (fault == "early receipt")
            {
                outcomes.Insert(new BsonDocument { ["_id"] = intent.Operation, ["LibraryId"] = intent.Library });
            }
            _ = store.BeginTrans();
            WritePreparedListenerRows(listener, outcomes, recovered);
            outcomes.Upsert(new BsonDocument { ["_id"] = intent.Operation, ["LibraryId"] = intent.Library, ["Agreement"] = intent.Agreement });
            progress.Insert(new BsonDocument { ["_id"] = intent.Library, ["Revision"] = (long)intent.Revision + 1 });
            _ = store.Rollback();

            rollback = listener.Count() == 0 && progress.FindById(intent.Library) is null && outcomes.Count() == 0;
        }
        using (var store = new LiteDatabase(storePath))
        {
            var listener = store.GetCollection<BsonDocument>(names.Records);
            var outcomes = store.GetCollection<BsonDocument>(names.Receipts);
            var progress = store.GetCollection<BsonDocument>(names.Checkpoints);
            rollback &= listener.Count() == 0 && progress.FindById(intent.Library) is null && outcomes.Count() == 0;
            noAcknowledgmentOnFailure = transport.Sent.Count == 0;
            _ = store.BeginTrans();
            WritePreparedListenerRows(listener, outcomes, recovered);
            outcomes.Upsert(new BsonDocument { ["_id"] = intent.Operation, ["LibraryId"] = intent.Library, ["Agreement"] = intent.Agreement });
            progress.Upsert(new BsonDocument { ["_id"] = intent.Library, ["Revision"] = (long)intent.Revision + 1 });
            _ = store.Commit();
        }
        using var reopened = new LiteDatabase(storePath);
        var values = reopened.GetCollection<BsonDocument>(names.Records);
        var receipts = reopened.GetCollection<BsonDocument>(names.Receipts);
        var outcome = receipts.FindById(intent.Operation);
        var checkpoint = reopened.GetCollection<BsonDocument>(names.Checkpoints).FindById(intent.Library);
        var verified = inbound.All(expected =>
            values.FindById(expected.Kind) is { } row && row["LibraryId"].AsString == expected.Library &&
            row["Values"].AsArray.Select(value => value.AsString).SequenceEqual(expected.Values) &&
            receipts.FindById(expected.Operation) is { } accepted && accepted["Revision"].AsInt32 == expected.Revision &&
            accepted["Agreement"].AsString == expected.Agreement) && outcome?["Agreement"].AsString == intent.Agreement;
        if (verified) history.Add("app-owned-readback");
        if (verified && checkpoint?["Revision"].AsInt64 == (long)intent.Revision + 1)
        {
            history.Add("checkpoint");
        }
        return rollback && verified && history.Count == 3;
    }

    private static void WritePreparedListenerRows(ILiteCollection<BsonDocument> listener,
        ILiteCollection<BsonDocument> receipts, ListenerIntent[] inbound)
    {
        foreach (var row in inbound)
        {
            listener.Upsert(new BsonDocument
            {
                ["_id"] = row.Kind, ["LibraryId"] = row.Library, ["Values"] = new BsonArray(row.Values.Select(value => new BsonValue(value)))
            });
            receipts.Upsert(new BsonDocument
            {
                ["_id"] = row.Operation, ["Revision"] = row.Revision, ["Agreement"] = row.Agreement
            });
        }
    }

    private static string[] ReadAppliedEntities(string root, ListenerStores names)
    {
        using var db = new LiteDatabase(Path.Combine(root, "app-owned.db"));
        var records = db.GetCollection<BsonDocument>(names.Records);
        return ["catalog", .. new[] { "playlist", "favorite", "history" }.Where(id => records.FindById(id) is not null)];
    }

    private sealed class NativeOwner(string root, Intent intent, string fault)
    {
        private string Row => Path.Combine(root, "native-row.json");
        private string FileEffect => Path.Combine(root, intent.Path);
        private string Writes => Path.Combine(root, "effects.log");

        internal void PrepareNative()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FileEffect)!);
            var independent = intent.LocalCatalog == "desktop-native"
                ? new NativeRow(2, "Item", "Initial", 11)
                : new NativeRow(6, "Album", "Initial", 17);
            File.WriteAllText(Row, JsonSerializer.Serialize(independent));
            File.WriteAllText(FileEffect, independent.Value);
        }

        internal string Value() => RowValue().Value;

        internal int Revision() => RowValue().Revision;

        internal string FileContents() => File.ReadAllText(FileEffect);

        /// <summary>Classifies row and audio independently and recognizes only prepared effects recorded for this operation.</summary>
        /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation distinguishes a partial owning write from a competing effect.</remarks>
        internal string Classify()
        {
            if (Value() == intent.Expected && Revision() == intent.Revision &&
                (FileContents() == intent.Expected || fault == "replace competing file"))
            {
                return "unapplied";
            }
            if (Value() == intent.Accepted && Revision() == intent.Revision + 1 && FileContents() == intent.Expected &&
                EffectLines().Contains($"row:{intent.Operation}")) return "native-only";
            if (Value() == intent.Expected && (Revision() == intent.Revision || fault == "ignore partial revision") &&
                FileContents() == intent.Accepted && EffectLines().Contains($"file:{intent.Operation}")) return "audio-only";
            return OwnedEffectVerified() ? "already applied" : "competing";
        }

        internal void ApplyIfNeeded()
        {
            var state = Classify();
            if (state is "unapplied" or "audio-only") WriteApprovedRow();
            if (state is "unapplied" or "native-only" || (fault == "repeat file effect" && state == "already applied"))
            {
                WriteApprovedFile();
            }
        }

        internal void WriteApprovedRow()
        {
            var previous = RowValue();
            File.WriteAllText(Row, JsonSerializer.Serialize(previous with { Value = intent.Accepted, Revision = previous.Revision + 1 }));
            File.AppendAllLines(Writes, [$"row:{intent.Operation}"]);
        }

        internal void WriteApprovedFile()
        {
            File.WriteAllText(FileEffect, intent.Accepted);
            File.AppendAllLines(Writes, [$"file:{intent.Operation}"]);
        }

        internal void ExternalEdit(string value) => WriteNative(value);

        /// <summary>Records a later owning revision while preserving the native value and file bytes.</summary>
        /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation must detect same-value changes during restart.</remarks>
        internal void AdvanceRevision()
        {
            var row = RowValue();
            File.WriteAllText(Row, JsonSerializer.Serialize(row with { Revision = row.Revision + 1 }));
        }

        internal void ExternalFileEdit(string value) => File.WriteAllText(FileEffect, value);

        internal void ApplyResolution(string value) => WriteNative(value);

        internal bool OwnedEffectVerified()
        {
            var row = RowValue();
            return row.Item == intent.NativeItem && row.Kind == intent.TargetKind && row.Value == intent.Accepted &&
                row.Revision == intent.Revision + 1 && Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(FileEffect))) == intent.FileDigest;
        }

        internal int EffectCount() => EffectLines().GroupBy(effect => effect, StringComparer.Ordinal).Select(group => group.Count()).DefaultIfEmpty().Max();

        private string[] EffectLines() => File.Exists(Writes) ? File.ReadAllLines(Writes) : [];

        private void WriteNative(string value)
        {
            var previous = RowValue();
            File.WriteAllText(Row, JsonSerializer.Serialize(previous with { Value = value, Revision = previous.Revision + 1 }));
            File.WriteAllText(FileEffect, value);
        }

        private NativeRow RowValue() => JsonSerializer.Deserialize<NativeRow>(File.ReadAllText(Row))!;
    }
}
