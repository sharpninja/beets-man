using System.Security.Cryptography;
using System.Text.Json;
using static BeetsMan.Testing.NativeReplicaAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Observes local batch review, native and app effects, and the read-only snapshot.</summary>
/// <remarks>2026-12-05: Exercise FR-LIBRARYREPLICA-001#ac-local-review and ac-recovery-snapshot through separately owned files and recorded effects.</remarks>
internal interface IReplicaLocalWorkspace
{
    IReadOnlyList<string> Outbox { get; }
    void Stage(string field, string value);
    ReviewedBatchEdit[] Review();
    void Revert();
    bool Commit();
    string[] ReadNativeValues();
    string[] ReadAppPlaylist();
    bool RemoveAudio(string path, string? approval);
    bool HasAudio(string path);
    string[] ReadSnapshot();
    bool EditSnapshot(string value);
    void Enroll();
    void EditActiveCatalog(string value);
    void DisposeSnapshot();
    bool SnapshotExists();
    string AppStoreFingerprint();
}

/// <summary>Provides separate file roots for snapshots, native catalogs, audio, and app preferences.</summary>
/// <remarks>2026-12-05: Exercise FR-LIBRARYREPLICA-001#ac-local-review and ac-recovery-snapshot through separately owned files and recorded effects.</remarks>
internal sealed class ReplicaLocalWorkspaceFixture : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("beets-replica-local-");

    internal IReplicaLocalWorkspace Attach(string fault)
    {
        var snapshot = directory.CreateSubdirectory("external-recovery");
        var native = directory.CreateSubdirectory("receiver-catalog");
        var app = directory.CreateSubdirectory("app-state");
        return new FileWorkspace(snapshot.FullName, native.FullName, app.FullName, fault);
    }

    public void Dispose() => directory.Delete(recursive: true);

    private sealed class FileWorkspace : IReplicaLocalWorkspace
    {
        private readonly string snapshot;
        private readonly string catalog;
        private readonly string appState;
        private readonly string playlist;
        private readonly string approvedAudio;
        private readonly string otherAudio;
        private readonly string fault;
        private readonly Dictionary<string, string> staged = new(StringComparer.Ordinal);
        private readonly List<string> outbox = [];
        private bool enrolled;

        public FileWorkspace(string snapshotRoot, string nativeRoot, string appRoot, string fault)
        {
            this.fault = fault;
            snapshot = Path.Combine(snapshotRoot, "snapshot.json");
            catalog = Path.Combine(nativeRoot, "native.json");
            appState = Path.Combine(appRoot, "preferences.json");
            playlist = Path.Combine(appRoot, "accepted-playlist.json");
            approvedAudio = Path.Combine(nativeRoot, "approved.flac");
            otherAudio = Path.Combine(nativeRoot, "private.flac");
            WriteValues(snapshot, ["remote-readonly"]);
            WriteValues(catalog, ["original-title"]);
            WriteValues(playlist, ["original-playlist"]);
            WriteValues(appState, ["retained-rating", "retained-preference"]);
            File.WriteAllBytes(approvedAudio, [1, 2, 3]);
            File.WriteAllBytes(otherAudio, [4, 5, 6]);
        }

        public IReadOnlyList<string> Outbox => outbox;

        public void Stage(string field, string value)
        {
            staged[field] = value;
            if (fault == "publish draft") outbox.Add(value);
            if (fault == "write accepted while staging" && field == "title") WriteValues(catalog, [value]);
        }

        public ReviewedBatchEdit[] Review() => staged.Select(entry =>
            new ReviewedBatchEdit(entry.Key, entry.Key == "title" ? ReadNativeValues()[0] : ReadAppPlaylist()[0], entry.Value)).ToArray();

        public void Revert()
        {
            if (fault == "write accepted while staging") WriteValues(catalog, ["original-title"]);
            if (fault != "revert leaves draft") staged.Clear();
        }

        public bool Commit()
        {
            if (staged.Count == 0) return false;
            var native = ReadNativeValues();
            native[0] = staged.GetValueOrDefault("title", native[0]);
            WriteValues(catalog, native);
            if (staged.TryGetValue("playlist", out var accepted)) WriteValues(playlist, [accepted]);
            outbox.AddRange(staged.Values);
            staged.Clear();
            return true;
        }

        public string[] ReadNativeValues() => ReadValues(catalog);

        public string[] ReadAppPlaylist() => ReadValues(playlist);

        public bool RemoveAudio(string path, string? approval)
        {
            var approved = path == "approved.flac" && approval == "remove-exact-approved-file";
            if (!approved && !(fault == "delete with edit review" && path == "approved.flac" && approval == "batch-edit"))
            {
                return false;
            }
            File.Delete(approvedAudio);
            return true;
        }

        public bool HasAudio(string path) => File.Exists(path switch
        {
            "approved.flac" => approvedAudio,
            "private.flac" => otherAudio,
            _ => throw new ArgumentOutOfRangeException(nameof(path))
        });

        public string[] ReadSnapshot() => ReadValues(snapshot);

        public bool EditSnapshot(string value)
        {
            if (fault != "writable snapshot") return false;
            WriteValues(snapshot, [value]);
            return true;
        }

        public void Enroll() => enrolled = true;

        public void EditActiveCatalog(string value)
        {
            if (!enrolled) throw new InvalidOperationException("The local native catalog requires enrollment.");
            WriteValues(fault == "writes snapshot" ? snapshot : catalog, [value]);
        }

        public void DisposeSnapshot() => File.Delete(snapshot);

        public bool SnapshotExists() => File.Exists(snapshot);

        public string AppStoreFingerprint() => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(appState)));

        private static string[] ReadValues(string path) => JsonSerializer.Deserialize<string[]>(File.ReadAllText(path))!;

        private static void WriteValues(string path, string[] values) => File.WriteAllText(path, JsonSerializer.Serialize(values));
    }
}
