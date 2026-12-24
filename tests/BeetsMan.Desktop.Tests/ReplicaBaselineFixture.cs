using System.Security.Cryptography;
using System.Text.Json;
using static BeetsMan.Testing.NativeReplicaAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Observes staging, activation, and verified audio at independent boundaries.</summary>
/// <remarks>2026-12-05: Exercise FR-LIBRARYREPLICA-001#ac-baseline-resume through independently read staged catalog and audio effects.</remarks>
internal interface IReplicaBaselineWorkflow
{
    void Stage(string catalog, int startingCheckpoint, BaselineNativeRow[] records);
    void ApplyMetadata(BaselineNativeRow record);
    bool VerifyAndActivate();
    BaselineProjection ReadActive();
    string Transfer(string relative, byte[] bytes, string digest, bool interrupt, string agreement = "agreement-a", string entity = "track-2");
    string[] PrivateFiles();
    string ReadAudioFingerprint(string relative);
    (string Bytes, string Intent) ReadPartialFingerprint(string relative);
}

/// <summary>Creates independent staged, active, resident, partial, and competing file observations.</summary>
/// <remarks>2026-12-05: Exercise FR-LIBRARYREPLICA-001#ac-baseline-resume through independently read staged catalog and audio effects.</remarks>
internal sealed class ReplicaBaselineFixture : IDisposable
{
    private sealed record PreparedBaseline(string Catalog, int? Checkpoint, BaselineNativeRow[] Records);
    private sealed record TransferIdentity(string Agreement, string Entity, string Digest);
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("beets-mock-baseline-");
    private readonly string audio;
    private readonly string active;
    private readonly string checkpoint;
    private readonly string privateFile;
    private readonly string unrelatedCatalog;
    private readonly string nativeStage;

    internal ReplicaBaselineFixture()
    {
        audio = directory.CreateSubdirectory("replica").FullName;
        active = Path.Combine(directory.FullName, "active.json");
        checkpoint = Path.Combine(directory.FullName, "prepared.json");
        nativeStage = Path.Combine(directory.FullName, "replica-native.json");
        unrelatedCatalog = Path.Combine(directory.FullName, "private-native.json");
        privateFile = Path.Combine(directory.FullName, "private.flac");
        File.WriteAllText(active, JsonSerializer.Serialize(new BaselineProjection("private-catalog", null, [])));
        File.WriteAllBytes(unrelatedCatalog, [12, 13, 14]);
        File.WriteAllBytes(privateFile, [9, 9, 9]);
        File.WriteAllBytes(Path.Combine(audio, "verified-resident.flac"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(audio, "competing.flac"), [7, 8, 9]);
    }

    internal IReplicaBaselineWorkflow Attach(string fault) => new Provider(audio, active, checkpoint, nativeStage, privateFile, unrelatedCatalog, fault);

    public void Dispose() => directory.Delete(recursive: true);

    private sealed class Provider(string audio, string active, string prepare, string nativeStage,
        string privateFile, string unrelatedCatalog, string fault) : IReplicaBaselineWorkflow
    {
        /// <summary>Pins the manifest independently of the native owner and active projection.</summary>
        /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume must keep an unverified checkpoint private.</remarks>
        public void Stage(string catalog, int startingCheckpoint, BaselineNativeRow[] records)
        {
            var staged = new PreparedBaseline(catalog, startingCheckpoint, records);
            File.WriteAllText(prepare, JsonSerializer.Serialize(staged));
            if (fault == "publish early")
            {
                File.WriteAllText(active, JsonSerializer.Serialize(ReadActive() with { Checkpoint = startingCheckpoint }));
            }
        }

        /// <summary>Writes a record to the staged native owner and refuses IDs outside the pinned manifest.</summary>
        /// <remarks>2026-12-05: Keep invalid or misdirected FR-LIBRARYREPLICA-001#ac-baseline-resume records out of the active catalog.</remarks>
        public void ApplyMetadata(BaselineNativeRow record)
        {
            var staged = ReadPrepared(prepare);
            if (!staged.Records.Any(item => item.StableId == record.StableId)) throw new InvalidOperationException("The item is outside the prepared baseline.");
            var rows = File.Exists(nativeStage) ? ReadPrepared(nativeStage).Records.ToList() : [];
            rows.Add(fault == "metadata changes without id" && record.Kind == "Album" ? record with { Year = record.Year + 1 } : record);
            var destination = fault == "wrong metadata owner" ? unrelatedCatalog : nativeStage;
            File.WriteAllText(destination, JsonSerializer.Serialize(new PreparedBaseline(staged.Catalog, null, rows.ToArray())));
            if (fault == "publish metadata early")
            {
                File.WriteAllText(active, JsonSerializer.Serialize(ReadActive() with { Metadata = rows.ToArray() }));
            }
        }

        /// <summary>Publishes the verified baseline and checkpoint together. Refuses absent or mismatched owner state.</summary>
        /// <remarks>2026-12-05: Verify item and album metadata, including unchanged stable IDs, for FR-LIBRARYREPLICA-001#ac-baseline-resume.</remarks>
        public bool VerifyAndActivate()
        {
            var staged = ReadPrepared(prepare);
            if (!File.Exists(nativeStage)) return false;
            var actual = ReadPrepared(nativeStage);
            if (actual.Catalog != staged.Catalog || !staged.Records.SequenceEqual(actual.Records)) return false;
            if (fault == "checkpoint not activated") staged = staged with { Checkpoint = null };
            var next = active + ".next";
            var projection = new BaselineProjection(staged.Catalog, staged.Checkpoint,
                actual.Records.Where(row => row.Kind == "Item").Select(row => row.StableId).ToArray(), actual.Records);
            File.WriteAllText(next, JsonSerializer.Serialize(projection));
            File.Move(next, active, overwrite: true);
            return true;
        }

        public BaselineProjection ReadActive() => Read(active);

        /// <summary>Checks ownership and verified bytes before reusing or completing a partial file.</summary>
        /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume must reject unsafe paths, tampering, and competing partial transfers.</remarks>
        public string Transfer(string relative, byte[] bytes, string digest, bool interrupt, string agreement = "agreement-a", string entity = "track-2")
        {
            var target = Path.GetFullPath(relative, audio);
            var inside = target.StartsWith(audio + Path.DirectorySeparatorChar, StringComparison.Ordinal);
            if (Path.IsPathRooted(relative) || !inside) return "unsafe path";
            if (Fingerprint(bytes) != digest) return "tampered bytes";
            if (File.Exists(target))
            {
                if (Fingerprint(File.ReadAllBytes(target)) == digest) return "reused";
                if (fault != "replace conflict") return "competing local file";
                File.WriteAllBytes(target, bytes);
                return "competing local file";
            }
            var pending = target + ".pending";
            var intent = pending + ".intent";
            var approved = new TransferIdentity(agreement, entity, digest);
            var partial = File.Exists(pending) ? File.ReadAllBytes(pending) : [];
            if (partial.Length != 0)
            {
                var recorded = File.Exists(intent) ? JsonSerializer.Deserialize<TransferIdentity>(File.ReadAllText(intent)) : null;
                if (recorded?.Digest != digest) return "competing partial";
                if (recorded != approved)
                {
                    if (fault == "overwrite foreign partial" && interrupt)
                    {
                        File.WriteAllBytes(pending, bytes[..2]);
                        File.WriteAllText(intent, JsonSerializer.Serialize(approved));
                    }
                    return "foreign transfer";
                }
            }
            if (interrupt)
            {
                if (partial.Length == 0)
                {
                    File.WriteAllBytes(pending, bytes[..1]);
                    File.WriteAllText(intent, JsonSerializer.Serialize(approved));
                }
                return "interrupted";
            }
            if (!bytes.AsSpan().StartsWith(partial)) return "tampered bytes";
            using (var output = new FileStream(pending, FileMode.Append, FileAccess.Write))
            {
                output.Write(bytes.AsSpan(partial.Length));
                output.Flush(flushToDisk: true);
            }
            if (Fingerprint(File.ReadAllBytes(pending)) != digest) return "tampered bytes";
            File.Move(pending, target);
            File.Delete(intent);
            return partial.Length != 0 ? "resumed" : "copied";
        }

        public string[] PrivateFiles() =>
        [
            $"{Path.GetFileName(privateFile)}:{Fingerprint(File.ReadAllBytes(privateFile))}",
            $"{Path.GetFileName(unrelatedCatalog)}:{Fingerprint(File.ReadAllBytes(unrelatedCatalog))}"
        ];

        public string ReadAudioFingerprint(string relative) => Fingerprint(File.ReadAllBytes(Path.Combine(audio, relative)));

        /// <summary>Reads both durable parts of the partial transfer without changing ownership.</summary>
        /// <remarks>2026-12-05: Prove FR-LIBRARYREPLICA-001#ac-baseline-resume preserves bytes and intent on a colliding interrupted transfer.</remarks>
        public (string Bytes, string Intent) ReadPartialFingerprint(string relative)
        {
            var prefix = Path.Combine(audio, relative) + ".pending";
            return (Fingerprint(File.ReadAllBytes(prefix)), Fingerprint(File.ReadAllBytes(prefix + ".intent")));
        }

        private static BaselineProjection Read(string file) =>
            JsonSerializer.Deserialize<BaselineProjection>(File.ReadAllText(file))!;

        private static PreparedBaseline ReadPrepared(string file) =>
            JsonSerializer.Deserialize<PreparedBaseline>(File.ReadAllText(file))!;

        private static string Fingerprint(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    }
}
