using System.Security.Cryptography;
using System.Text;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;
using static BeetsMan.Testing.NativeReplicaAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Supplies persistent approval, native, file and delivery dependencies to a restartable replica receiver.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation, TR-LIBRARYREPLICA-ARCH-001#ac-contract and TEST-LIBRARYREPLICA-001#ac-mock-then-bind exercise the owning apply sequence after restart.</remarks>
internal sealed class ScopedReplicaRecoveryFixture : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("beets-replica-scoped-restart-");
    private readonly Lock nativeWrites = new();
    private readonly Lock mediaWrites = new();
    private string JournalDirectory(string role) => root.CreateSubdirectory(role).FullName;
    internal Journal JournalFor(string role) => new(Path.Combine(JournalDirectory(role), "replica.db"));
    /// <summary>Reopens the native state and keeps the owner's mutation lock across attached test ports.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation prevents an intervening edit from racing compare-and-apply.</remarks>
    internal NativeFile NativeFor(string role) => new(Path.Combine(JournalDirectory(role), "native.json"), nativeWrites);
    /// <summary>Selects a separately seeded media owner by its exact file identity and relative path.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract detects a competing file even when its bytes match.</remarks>
    internal MediaFile MediaFor(string role, ScopedMediaIdentity identity) =>
        new(Path.Combine(JournalDirectory(role), identity.RelativePath), identity, mediaWrites);
    public void Dispose() => root.Delete(recursive: true);

    internal interface IJournal
    {
        ApprovedRecovery? ReadPrepared(ScopedRecoveryKey key);
        VerifiedRecovery? ReadOutcome(ScopedRecoveryKey key);
        long? ReadCheckpoint(ScopedRecoveryKey key);
        void Commit(ScopedRecoveryKey key, VerifiedRecovery outcome);
        ReplicaRecoveryConflict? ReadConflict(ScopedRecoveryKey key);
        void HoldConflict(ScopedRecoveryKey key, ReplicaRecoveryConflict conflict);
    }

    /// <summary>Reads native state and requires the approved native precondition for a mutation.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract validates the reviewed owner inside its write boundary.</remarks>
    internal interface INativeOwner
    {
        NativeRecoveryOwner Read();

        /// <summary>Compares the approved native state and performs the write under the same owning boundary.</summary>
        /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract, FR-LIBRARYREPLICA-001#ac-durable-reconciliation and TEST-LIBRARYREPLICA-001#ac-mock-then-bind require a persisted competing record to survive a stale attempt.</remarks>
        /// <param name="key">The scoped operation to record if the write succeeds.</param>
        /// <param name="expected">The approved catalog, stable entity, kind, native ID, revision and before-value.</param>
        /// <param name="value">The approved replacement value.</param>
        /// <returns>True if the owner writes the approved effect. False if the precondition fails, leaving the owner unchanged.</returns>
        bool TryApply(ScopedRecoveryKey key, NativeMutationPrecondition expected, string value);
    }

    /// <summary>Reads and conditionally mutates the approved media by exact file identity and digest.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract protects the approved path against intervening local changes.</remarks>
    internal interface IMediaOwner
    {
        ScopedMediaReadback Read(ScopedMediaIdentity file);

        /// <summary>Compares the approved file identity and pre-write digest inside the owning media mutation.</summary>
        /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract, FR-LIBRARYREPLICA-001#ac-durable-reconciliation and TEST-LIBRARYREPLICA-001#ac-mock-then-bind preserve intervening file contents and ownership.</remarks>
        /// <param name="file">The approved file identity, relative path and verification predicate.</param>
        /// <param name="key">The scoped operation to record if the file write succeeds.</param>
        /// <param name="expectedDigest">The approved SHA-256 of the bytes before the write.</param>
        /// <param name="content">The approved replacement contents.</param>
        /// <returns>True if the owner writes the approved effect. False if the precondition fails, leaving the file and its attribution unchanged.</returns>
        bool TryApply(ScopedMediaIdentity file, ScopedRecoveryKey key, string expectedDigest, string content);
    }

    internal interface ITransport
    {
        void RequestResend(ScopedRecoveryKey key);
        void Acknowledge(ScopedRecoveryKey key, VerifiedRecovery outcome);
    }

    /// <summary>Runs recovery using only a scoped operation key and owning ports.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract validates the persisted digest, owning identity and readbacks before checkpoint and acknowledgment.</remarks>
    internal sealed class Receiver(IJournal journal, INativeOwner native, IMediaOwner media, ITransport transport)
    {
        /// <summary>Reopens one operation and verifies both required effects before acknowledging it.</summary>
        /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation rejects stale or mismatched owners before changing their data.</remarks>
        /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract checks the envelope version before decoding and requires final native and media attribution before delivery.</remarks>
        /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation keeps an intervening native or file write intact and records its actual owner state.</remarks>
        /// <param name="key">The exact recorded library, agreement, origin and operation identity.</param>
        /// <param name="fault">The deliberately incorrect receiver behavior for an expected-negative case.</param>
        /// <returns>The recovery outcome.</returns>
        internal string Resume(ScopedRecoveryKey key, string fault)
        {
            var prepared = journal.ReadPrepared(key);
            if (prepared is null) return "missing";
            if (journal.ReadConflict(key) is not null) return "conflict";
            if (prepared.Version != 1 && fault != "ignore intent version") return "unsupported-intent";
            if (fault == "resend in recovery") transport.RequestResend(key);
            var approved = prepared.Intent;
            if (approved.Key != key || (prepared.Digest != Digest(approved) && fault != "skip journal digest")) return "tampered";
            var current = native.Read();
            var file = media.Read(approved.Media);
            if (!MatchesOwner(approved, current) && fault != "write before owner check") return "wrong-owner";
            if ((file.Identity != approved.Media || approved.Media.Predicate != "verified-sha256") && fault != "trust wrong media identity")
                return "wrong-file";
            var before = current.Revision == approved.ExpectedRevision && current.Value == approved.Before;
            var applied = current.Revision == approved.ExpectedRevision + 1 && current.Value == approved.Accepted;
            var fileApplied = file.Digest == approved.AfterMediaDigest;
            var attributed = (!applied || current.AppliedBy == key) && (!fileApplied || file.AppliedBy == key);
            if ((!before && !applied) || (file.Digest != approved.BeforeMediaDigest && !fileApplied) ||
                (!attributed && fault != "assume matching effect ownership"))
            {
                journal.HoldConflict(key, new(approved, current, file));
                return "conflict";
            }
            var nativeBefore = fault == "write before owner check"
                ? new NativeMutationPrecondition(current.Catalog, current.Entity, current.Kind, current.NativeId, current.Revision, current.Value)
                : new NativeMutationPrecondition(approved.Catalog, approved.Entity, approved.Kind, approved.NativeId, approved.ExpectedRevision, approved.Before);
            var mediaTarget = fault == "trust wrong media identity" ? file.Identity : approved.Media;
            if ((before && !native.TryApply(key, nativeBefore, approved.Accepted)) ||
                (file.Digest == approved.BeforeMediaDigest && !media.TryApply(mediaTarget, key, approved.BeforeMediaDigest, approved.MediaContent)))
            {
                journal.HoldConflict(key, new(approved, native.Read(), media.Read(approved.Media)));
                return "conflict";
            }
            var verifiedOwner = native.Read();
            var verifiedFile = media.Read(approved.Media);
            if ((verifiedOwner.AppliedBy != key || verifiedFile.AppliedBy != key) &&
                fault is not ("assume matching effect ownership" or "skip final attribution"))
            {
                journal.HoldConflict(key, new(approved, verifiedOwner, verifiedFile));
                return "conflict";
            }
            if (!MatchesOwner(approved, verifiedOwner) || verifiedOwner.Revision != approved.ExpectedRevision + 1 ||
                verifiedOwner.Value != approved.Accepted ||
                (verifiedFile.Identity != approved.Media && fault != "trust wrong media identity") ||
                (verifiedFile.Digest != approved.AfterMediaDigest && fault != "ack wrong media"))
            {
                return "unverified";
            }
            var expected = new VerifiedRecovery(1, verifiedOwner, verifiedFile);
            if (journal.ReadOutcome(key) != expected || journal.ReadCheckpoint(key) != verifiedOwner.Revision)
            {
                journal.Commit(key, expected);
            }
            if (journal.ReadOutcome(key) != expected || journal.ReadCheckpoint(key) != verifiedOwner.Revision) return "unverified";
            transport.Acknowledge(key, expected);
            return "applied";
        }

        /// <summary>Checks the full owning identity rather than value and revision alone.</summary>
        /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract rejects the wrong Item or Album even when before-values match.</remarks>
        private static bool MatchesOwner(ScopedRecoveryIntent approved, NativeRecoveryOwner owner) =>
            owner.Catalog == approved.Catalog && owner.Entity == approved.Entity && owner.Kind == approved.Kind && owner.NativeId == approved.NativeId;
    }

    /// <summary>Stores immutable verified approvals and a transactional outcome and checkpoint in LiteDB.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract and TR-RECORDS-ARCH-001#ac-litedb-repositories join native readback to durable operation progress.</remarks>
    internal sealed class Journal(string database) : IJournal
    {
        /// <summary>Prepares a scoped approved intent from the sender before either owning effect.</summary>
        /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation keeps receiver restart independent of the sender.</remarks>
        internal void Prepare(ScopedRecoveryIntent intent)
        {
            using var store = new LiteDatabase(database);
            store.GetCollection<BsonDocument>("native_apply_journal").Insert(new BsonDocument
            {
                ["_id"] = Key(intent.Key), ["State"] = "Prepared", ["ApprovedIntentVersion"] = 1,
                ["ApprovedIntent"] = BsonMapper.Global.ToDocument(intent), ["ApprovedIntentDigest"] = Digest(intent)
            });
        }

        /// <summary>Changes the persisted approval while leaving the digest that authorized it unchanged.</summary>
        /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract must reject actual journal tampering.</remarks>
        internal void AlterAcceptedValue(ScopedRecoveryKey key, string value)
        {
            using var store = new LiteDatabase(database);
            var journal = store.GetCollection<BsonDocument>("native_apply_journal");
            var row = journal.FindById(Key(key));
            row["ApprovedIntent"].AsDocument["Accepted"] = value;
            journal.Update(row);
        }

        /// <summary>Overrides or removes the persisted approved-intent schema version independently of its content.</summary>
        /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract must reject unsupported or missing schema versions before either owning write.</remarks>
        /// <param name="key">The exact scoped operation to change.</param>
        /// <param name="version">The replacement BSON version field, or null to remove it.</param>
        /// <param name="incompatiblePayload">Stores a future shape that cannot be decoded by the current mapper.</param>
        internal void OverrideVersion(ScopedRecoveryKey key, BsonValue? version, bool incompatiblePayload = false)
        {
            using var store = new LiteDatabase(database);
            var journal = store.GetCollection<BsonDocument>("native_apply_journal");
            var row = journal.FindById(Key(key));
            if (version is null) row.Remove("ApprovedIntentVersion");
            else row["ApprovedIntentVersion"] = version;
            if (incompatiblePayload) row["ApprovedIntent"] = new BsonArray { "future-layout", 2 };
            journal.Update(row);
        }

        /// <summary>Reads the original intent and digest by exact operation scope after reopening LiteDB.</summary>
        /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation reads the durable journal after a native or file interruption.</remarks>
        /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract defers decoding until the receiver accepts the persisted version.</remarks>
        public ApprovedRecovery? ReadPrepared(ScopedRecoveryKey key)
        {
            using var store = new LiteDatabase(database);
            var row = store.GetCollection<BsonDocument>("native_apply_journal").FindById(Key(key));
            return row is null ? null : new(() => BsonMapper.Global.ToObject<ScopedRecoveryIntent>(row["ApprovedIntent"].AsDocument),
                row["ApprovedIntentDigest"].AsString, row["ApprovedIntentVersion"].IsInt32 ? row["ApprovedIntentVersion"].AsInt32 : null);
        }

        /// <summary>Reads the persisted owning result of a previously verified apply.</summary>
        /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract requires exact outcome readback before acknowledgment.</remarks>
        public VerifiedRecovery? ReadOutcome(ScopedRecoveryKey key)
        {
            using var store = new LiteDatabase(database);
            var row = store.GetCollection<BsonDocument>("native_apply_journal").FindById(Key(key));
            return row is not null && row["VerifiedOutcome"].IsDocument
                ? BsonMapper.Global.ToObject<VerifiedRecovery>(row["VerifiedOutcome"].AsDocument) : null;
        }

        /// <summary>Reads the scoped durable checkpoint independently from the owning outcome.</summary>
        /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract requires scoped progress before acknowledgment.</remarks>
        public long? ReadCheckpoint(ScopedRecoveryKey key)
        {
            using var store = new LiteDatabase(database);
            return store.GetCollection<BsonDocument>("sync_checkpoints").FindById(Key(key))?["Revision"].AsInt64;
        }

        /// <summary>Commits the verified outcome and its scoped checkpoint atomically before transport.</summary>
        /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories requires a durable owner envelope before delivery acknowledgment.</remarks>
        public void Commit(ScopedRecoveryKey key, VerifiedRecovery outcome)
        {
            using var store = new LiteDatabase(database);
            var journal = store.GetCollection<BsonDocument>("native_apply_journal");
            var envelope = journal.FindById(Key(key));
            _ = store.BeginTrans();
            envelope["State"] = "Applied";
            var readback = BsonMapper.Global.ToDocument(outcome);
            readback["ReadbackDigest"] = Hash(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(outcome)));
            envelope["VerifiedOutcome"] = readback;
            journal.Update(envelope);
            store.GetCollection<BsonDocument>("sync_checkpoints").Upsert(new BsonDocument
                { ["_id"] = Key(key), ["Revision"] = outcome.Owner.Revision });
            _ = store.Commit();
        }

        /// <summary>Holds the exact approved intent and competing observed effects for later explicit review.</summary>
        /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation preserves ambiguous ownership without an acknowledgment.</remarks>
        /// <param name="key">The unresolved approved operation.</param>
        /// <param name="conflict">The observed native and media state and original approval.</param>
        public void HoldConflict(ScopedRecoveryKey key, ReplicaRecoveryConflict conflict)
        {
            using var store = new LiteDatabase(database);
            _ = store.BeginTrans();
            var collection = store.GetCollection<BsonDocument>("native_edit_conflicts");
            collection.Upsert(new BsonDocument { ["_id"] = Key(key), ["Conflict"] = BsonMapper.Global.ToDocument(conflict) });
            var journal = store.GetCollection<BsonDocument>("native_apply_journal");
            var envelope = journal.FindById(Key(key));
            envelope["State"] = "Conflict";
            journal.Update(envelope);
            _ = store.Commit();
        }

        /// <summary>Reopens persisted competing effects without relying on the original receiver.</summary>
        /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation surfaces the competing values while the plan awaits review.</remarks>
        /// <param name="key">The scoped reviewed operation whose effect remains unresolved.</param>
        /// <returns>The conflicting owning results, or null when there is no durable conflict.</returns>
        public ReplicaRecoveryConflict? ReadConflict(ScopedRecoveryKey key)
        {
            using var store = new LiteDatabase(database);
            var row = store.GetCollection<BsonDocument>("native_edit_conflicts").FindById(Key(key));
            return row is null ? null : BsonMapper.Global.ToObject<ReplicaRecoveryConflict>(row["Conflict"].AsDocument);
        }

        /// <summary>Builds the ordered approved journal key used to reopen an exact operation.</summary>
        /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract separates scoped operation identity from owning native identity.</remarks>
        private static BsonDocument Key(ScopedRecoveryKey key) => new()
        {
            ["LibraryId"] = key.Library, ["AgreementId"] = key.Agreement, ["OriginInstanceId"] = key.Origin, ["OperationId"] = key.Operation
        };
    }

    /// <summary>Represents the native owner's state and its independently witnessed effects.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation reads the exact durable native row on each resumed apply.</remarks>
    internal sealed class NativeFile(string path, Lock writes) : INativeOwner
    {
        internal void Seed(NativeRecoveryOwner row) => File.WriteAllText(path, JsonSerializer.Serialize(row));
        /// <summary>Reads a complete owning native row without observing an incomplete write.</summary>
        /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation observes the independently written competing revision.</remarks>
        public NativeRecoveryOwner Read()
        {
            lock (writes) return JsonSerializer.Deserialize<NativeRecoveryOwner>(File.ReadAllText(path))!;
        }
        /// <summary>Applies the next native revision and durably associates it with the approved operation.</summary>
        /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation distinguishes matching values from a verified owning effect.</remarks>
        /// <param name="key">The exact operation that performed the write.</param>
        /// <param name="value">The approved native value.</param>
        internal void Apply(ScopedRecoveryKey key, string value)
        {
            lock (writes)
            {
                var previous = Read();
                Seed(previous with { Revision = previous.Revision + 1, Value = value, Effects = previous.Effects + 1, AppliedBy = key });
            }
        }

        /// <summary>Compares the approved native identity and before state under the same lock as the write.</summary>
        /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract rejects a changed native revision or owner at apply.</remarks>
        /// <param name="key">The approved scoped operation.</param>
        /// <param name="expected">The reviewed owning native identity and before state.</param>
        /// <param name="value">The reviewed replacement value.</param>
        /// <returns>True only when the approved native mutation is written.</returns>
        public bool TryApply(ScopedRecoveryKey key, NativeMutationPrecondition expected, string value)
        {
            lock (writes)
            {
                var current = Read();
                if (expected != new NativeMutationPrecondition(current.Catalog, current.Entity, current.Kind, current.NativeId,
                    current.Revision, current.Value)) return false;
                Apply(key, value);
                return true;
            }
        }
    }

    /// <summary>Represents the file owner with on-disk bytes and independently hashed readbacks.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation verifies readback from the file endpoint.</remarks>
    internal sealed class MediaFile(string path, ScopedMediaIdentity identity, Lock writes) : IMediaOwner
    {
        internal void Seed(string value)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, value);
        }

        /// <summary>Returns the persisted endpoint identity, digest, size and effect attribution.</summary>
        /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract verifies the exact owned file and its approved predicate.</remarks>
        public ScopedMediaReadback Read(ScopedMediaIdentity file)
        {
            lock (writes)
            {
                var bytes = File.ReadAllBytes(path);
                var applied = File.Exists(path + ".operation") ? JsonSerializer.Deserialize<ScopedRecoveryKey>(File.ReadAllText(path + ".operation")) : null;
                return new(identity, Hash(bytes), bytes.Length, applied);
            }
        }

        /// <summary>Writes the requested approved bytes and records the responsible operation at the file owner.</summary>
        /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation distinguishes an attributable file effect from identical competing bytes.</remarks>
        /// <param name="file">The exact requested file and readback predicate.</param>
        /// <param name="key">The operation responsible for the file write.</param>
        /// <param name="content">The approved file content.</param>
        internal void Apply(ScopedMediaIdentity file, ScopedRecoveryKey key, string content)
        {
            lock (writes)
            {
                Seed(content);
                File.WriteAllText(path + ".operation", JsonSerializer.Serialize(key));
                File.AppendAllLines(path + ".writes", ["committed"]);
            }
        }

        /// <summary>Compares the file identity and before digest under the same owning lock as publication.</summary>
        /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract rejects intervening audio changes before the reviewed write.</remarks>
        /// <param name="file">The approved file identity, relative path and verification predicate.</param>
        /// <param name="key">The approved scoped operation.</param>
        /// <param name="expectedDigest">The approved pre-write SHA-256.</param>
        /// <param name="content">The approved replacement content.</param>
        /// <returns>True only when the approved file mutation is written.</returns>
        public bool TryApply(ScopedMediaIdentity file, ScopedRecoveryKey key, string expectedDigest, string content)
        {
            lock (writes)
            {
                if (file != identity || file.Predicate != "verified-sha256" || Read(file).Digest != expectedDigest) return false;
                Apply(file, key, content);
                return true;
            }
        }
        internal int Effects() => File.Exists(path + ".writes") ? File.ReadAllLines(path + ".writes").Length : 0;
    }

    internal static string Digest(ScopedRecoveryIntent intent) => Hash(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(intent)));
    internal static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
