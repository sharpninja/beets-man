using System.Security.Cryptography;
using System.Text.Json;
using static BeetsMan.Testing.NativeReplicaAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Exercises complete writable copies and disconnected local edits on both participants.</summary>
/// <remarks>2026-12-05: Drive FR-LIBRARYREPLICA-001#ac-full-replica against independent writable catalog, media, transport, and outbox test ports.</remarks>
internal interface IReplicaCopyWorkflow
{
    bool ReceiveFullCopy();
    DesktopReplica ReadLocalReplica(string device);
    bool PlayLocally(string device, string stableId);
    Guid ReviewEdit(string device, string stableId, string expected, string title, string operation);
    void ApproveEdit(Guid token);
    bool EditLocalTrack(Guid token);
    bool EditHostOnly();
    void EditAppRecord(string device, string record, string value, string operation);
    void Disconnect();
    void Connect();
    string[] Deliver();
    string[] NativeTitles(string device);
    string[] ReadPrivate();
    string? ReadAppRecord(string device, string record);
    int OfflineRemoteRequests { get; }
    int AppNativeCatalogRows { get; }
}

/// <summary>Seeds isolated native files, audio, app records, and per-device outboxes.</summary>
/// <remarks>2026-12-05: Drive FR-LIBRARYREPLICA-001#ac-full-replica against independent writable catalog, media, transport, and outbox test ports.</remarks>
internal sealed class ReplicaCopyFixture : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("beets-mock-copy-");
    private readonly string source;
    private readonly string receiver;
    private readonly string unrelated;

    internal ReplicaCopyFixture(NativeTrack[] rows, NativeReplicaAlbum album)
    {
        source = directory.CreateSubdirectory("source").FullName;
        receiver = directory.CreateSubdirectory("target").FullName;
        unrelated = Path.Combine(directory.FullName, "private.flac");
        File.WriteAllBytes(unrelated, [90, 91, 92]);
        File.WriteAllText(Path.Combine(source, "native.json"), JsonSerializer.Serialize(rows));
        File.WriteAllText(Path.Combine(source, "albums.json"), JsonSerializer.Serialize(new[] { album }));
        var includedAudio = new[] { new byte[] { 11, 12, 13 }, new byte[] { 21, 22, 23 } };
        for (var index = 0; index < rows.Length; index++)
        {
            var path = Path.Combine(source, "music", rows[index].Path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, includedAudio[index]);
        }
    }

    internal IReplicaCopyWorkflow Attach(string route, string fault, IReplicaAgreementWorkflow rights, string offer,
        ICollection<ReplicaPlaybackCall>? player = null) =>
        new Provider(source, receiver, unrelated, route, fault, rights, offer, player ?? new List<ReplicaPlaybackCall>());

    internal string MediaPath(string device, string relative) => Path.Combine(device == "source-a" ? source : receiver, "music", relative);

    public void Dispose() => directory.Delete(recursive: true);

    private sealed record Change(string Operation, string Kind, string Key, string Value);
    private sealed record Review(string Device, string Track, string Before, string After, string Operation);

    private sealed class Provider(string source, string receiver, string unrelated, string route,
        string fault, IReplicaAgreementWorkflow agreement, string offer, ICollection<ReplicaPlaybackCall> player) : IReplicaCopyWorkflow
    {
        private readonly Dictionary<Guid, Review> reviewed = [];
        private readonly HashSet<Guid> approved = [];
        private bool connected = true;
        public int OfflineRemoteRequests { get; private set; }
        public int AppNativeCatalogRows => ReadDictionary(Path.Combine(receiver, "app.json")).Keys.Count(key => key.StartsWith("native:", StringComparison.Ordinal));

        public bool ReceiveFullCopy()
        {
            if (!MayUseTransport()) return false;
            var incoming = ReadCatalog(source);
            NativeTrack[] received = incoming.Select((track, index) => track with
                { LocalItemId = index == 0 ? 2 : 6, LocalAlbum = track.LocalAlbum.HasValue ? 202 : null }).ToArray();
            if (fault == "metadata only") received[1] = received[1] with { Digest = "" };
            WriteCatalog(receiver, received);
            var albums = ReadAlbums(source).Select(album => album with { LocalAlbumId = 202 }).ToArray();
            File.WriteAllText(Path.Combine(receiver, "albums.json"), JsonSerializer.Serialize(albums));
            foreach (var track in received.Where(track => track.Digest.Length > 0))
            {
                var destination = Path.Combine(receiver, "music", track.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(Path.Combine(source, "music", track.Path), destination);
            }
            return true;
        }

        public DesktopReplica ReadLocalReplica(string device)
        {
            var root = For(device);
            var catalog = ReadCatalog(root);
            var available = catalog.Where(track =>
            {
                var file = Path.Combine(root, "music", track.Path);
                return File.Exists(file) && Digest(File.ReadAllBytes(file)) == track.Digest;
            }).Select(track => track.StableId).ToArray();
            var isSource = root == source;
            return new(device, isSource ? "source/music" : "target/music", isSource ? "source-catalog" : "receiver-catalog",
                isSource || fault != "read only", catalog, ReadAlbums(root), available);
        }

        public bool PlayLocally(string device, string stableId)
        {
            var root = For(device);
            var row = ReadCatalog(root).SingleOrDefault(track => track.StableId == stableId);
            if (row is null) return false;
            var path = Path.Combine(root, "music", row.Path);
            if (!File.Exists(path) || Digest(File.ReadAllBytes(path)) != row.Digest) return false;
            player.Add(new(device, stableId, path));
            return true;
        }

        public Guid ReviewEdit(string device, string stableId, string expected, string title, string operation)
        {
            var token = Guid.NewGuid();
            reviewed.Add(token, new(device, stableId, expected, title, operation));
            return token;
        }

        public void ApproveEdit(Guid token)
        {
            if (reviewed.ContainsKey(token)) approved.Add(token);
        }

        public bool EditLocalTrack(Guid token)
        {
            if (!approved.Remove(token) || !reviewed.Remove(token, out var request)) return false;
            var root = For(request.Device);
            if (root == receiver && fault == "read only") return false;
            var rows = ReadCatalog(root);
            if (!rows.Any(track => track.StableId == request.Track && track.Title == request.Before)) return false;
            WriteCatalog(root, rows.Select(row => row.StableId == request.Track ? row with { Title = request.After } : row).ToArray());
            Retain(root, new(request.Operation, "native", request.Track, request.After));
            return true;
        }

        public bool EditHostOnly() => route == "registered-host" && MayUseTransport();

        public void EditAppRecord(string device, string record, string value, string operation)
        {
            var root = For(device);
            WriteAppRecord(root, record, value);
            Retain(root, new(operation, "app", record, value));
        }

        public string? ReadAppRecord(string device, string record) =>
            ReadDictionary(Path.Combine(For(device), "app.json")).GetValueOrDefault(record);

        public void Disconnect() => connected = false;
        public void Connect() => connected = true;

        public string[] Deliver()
        {
            if (!MayUseTransport()) return [];
            var fromSource = ApplyRemote(source, receiver);
            var fromReceiver = ApplyRemote(receiver, source);
            return [.. fromSource, .. fromReceiver];
        }

        public string[] NativeTitles(string device) => ReadCatalog(For(device)).Select(track => track.Title).ToArray();

        public string[] ReadPrivate() => [$"private.flac:{Digest(File.ReadAllBytes(unrelated))}"];

        private bool MayUseTransport()
        {
            if (!connected)
            {
                if (fault == "offline uses host") OfflineRemoteRequests++;
                else return false;
            }
            return agreement.ReadOrTransfer(offer);
        }

        private static void Retain(string root, Change change)
        {
            var outbox = Path.Combine(root, "outbox.json");
            var changes = ReadChanges(outbox).ToList();
            changes.Add(change);
            File.WriteAllText(outbox, JsonSerializer.Serialize(changes));
        }

        private static string[] ApplyRemote(string origin, string destination)
        {
            var outbox = Path.Combine(origin, "outbox.json");
            var rows = ReadChanges(outbox);
            foreach (var change in rows)
            {
                if (change.Kind == "native")
                {
                    WriteCatalog(destination, ReadCatalog(destination).Select(track =>
                        track.StableId == change.Key ? track with { Title = change.Value } : track).ToArray());
                }
                else
                {
                    WriteAppRecord(destination, change.Key, change.Value);
                }
            }
            if (File.Exists(outbox)) File.Delete(outbox);
            return rows.Select(change => change.Operation).ToArray();
        }

        private static void WriteAppRecord(string root, string key, string value)
        {
            var path = Path.Combine(root, "app.json");
            var state = ReadDictionary(path);
            state[key] = value;
            File.WriteAllText(path, JsonSerializer.Serialize(state));
        }

        private static Dictionary<string, string> ReadDictionary(string path) => File.Exists(path)
            ? new(JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path))!, StringComparer.Ordinal)
            : new(StringComparer.Ordinal);

        private static Change[] ReadChanges(string path) => File.Exists(path)
            ? JsonSerializer.Deserialize<Change[]>(File.ReadAllText(path))! : [];

        private static NativeTrack[] ReadCatalog(string root) =>
            JsonSerializer.Deserialize<NativeTrack[]>(File.ReadAllText(Path.Combine(root, "native.json")))!;

        private static NativeReplicaAlbum[] ReadAlbums(string root) =>
            JsonSerializer.Deserialize<NativeReplicaAlbum[]>(File.ReadAllText(Path.Combine(root, "albums.json")))!;

        private static void WriteCatalog(string root, NativeTrack[] records) =>
            File.WriteAllText(Path.Combine(root, "native.json"), JsonSerializer.Serialize(records));

        private string For(string device) => device switch
        {
            "source-a" => source,
            "receiver" => receiver,
            _ => throw new ArgumentOutOfRangeException(nameof(device))
        };

        private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    }
}
