using System.Security.Cryptography;
using System.Text.Json;
using static BeetsMan.Testing.NativeLibraryEntryAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Observes a scoped native catalog, its media, and requests to the playback owner.</summary>
/// <remarks>2026-12-05: Drive TEST-NATIVELIBRARY-001#ac-mock-then-bind and FR-LIBRARY-001#ac-browse and ac-offline through an independently seeded catalog and playback provider.</remarks>
internal interface INativeCatalogWorkflow
{
    CatalogFiles Fingerprint(CatalogIdentity catalog);
    NativeCatalogWorkflowFixture.CatalogView Open(CatalogIdentity catalog);
    IReadOnlyList<string> NativeWrites { get; }
    IReadOnlyList<string> AppCatalogRows { get; }
    IReadOnlyList<PlaybackRequest> PlaybackRequests { get; }
    int HostRequests { get; }
    int PeerReads { get; }
    string[] ReadArtists(CatalogIdentity catalog);
    int[] ReadAlbums(CatalogIdentity catalog);
    NativeCatalogWorkflowFixture.Playlist[] ReadPlaylists(CatalogIdentity catalog);
    void ApplyReviewedWrite(NativeWrite write);
    CatalogMediaState[] ReadAvailability(CatalogIdentity catalog);
    NativeCatalogWorkflowFixture.CatalogView Search(CatalogIdentity catalog, string title);
    PlaybackRequest Play(CatalogIdentity catalog, int item);
    void Disconnect();
}

/// <summary>Seeds independent native and foreign catalog fixtures on disk and exposes their observations.</summary>
/// <remarks>2026-12-05: Drive TEST-NATIVELIBRARY-001#ac-mock-then-bind and FR-LIBRARY-001#ac-browse and ac-offline through an independently seeded catalog and playback provider.</remarks>
internal sealed class NativeCatalogWorkflowFixture : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("beets-mock-catalog-");
    private readonly Dictionary<CatalogIdentity, FixturePaths> stores = [];
    private readonly Dictionary<string, string> digests = new(StringComparer.Ordinal);

    internal NativeCatalogWorkflowFixture(CatalogIdentity local, CatalogIdentity foreign)
    {
        Seed(local, "active", new(
            [new(31, 21, "album/first.flac", "Cedar", "First Arrival", "Rock"),
             new(32, null, "single.flac", "Juniper", "Evening Arrival", "Jazz")],
            [new(21, "At the station")],
            [new("Driving", [new(201, 32), new(204, 31), new(209, 32)])]));
        Seed(foreign, "other", new(
            [new(91, 81, "other/single.flac", "Juniper", "Evening Arrival live", "Jazz")],
            [new(81, "At the other station")],
            [new("Private", [new(900, 91)])]));
        AddMedia(local, "single.flac", [1, 4, 7]);
        AddMedia(foreign, "other/single.flac", [2, 4, 8]);
    }

    internal void MakeAlbumTrackPlayable(CatalogIdentity catalog) => AddMedia(catalog, "album/first.flac", [3, 6, 9]);

    internal string ResolvedFile(CatalogIdentity catalog, string relative) => Path.Combine(stores[catalog].Music, relative);

    internal INativeCatalogWorkflow Attach(string route, string fault, ICollection<PlayerDispatch>? player = null) =>
        new Provider(stores, digests, route, fault, player ?? new List<PlayerDispatch>());

    public void Dispose() => directory.Delete(recursive: true);

    internal sealed record Album(int Id, string Title);
    internal sealed record Playlist(string Name, PlaylistOccurrence[] Entries);
    internal sealed record CatalogView(NativeItem[] Items, Album[] Albums, Playlist[] Playlists);
    private sealed record FixturePaths(string Config, string Catalog, string Music, string AppPlaylists, string AppNativeRows);

    private void Seed(CatalogIdentity identity, string name, CatalogView view)
    {
        var root = directory.CreateSubdirectory(name);
        FixturePaths files = new(Path.Combine(root.FullName, "config.yaml"), Path.Combine(root.FullName, "native.json"),
            root.CreateSubdirectory("music").FullName, Path.Combine(root.FullName, "app-playlists.json"),
            Path.Combine(root.FullName, "app-catalog-cache.json"));
        File.WriteAllText(files.Config, "directory: music");
        File.WriteAllText(files.Catalog, JsonSerializer.Serialize(view with { Playlists = [] }));
        File.WriteAllText(files.AppPlaylists, JsonSerializer.Serialize(view.Playlists));
        stores.Add(identity, files);
    }

    private void AddMedia(CatalogIdentity identity, string relativePath, byte[] bytes)
    {
        var path = Path.Combine(stores[identity].Music, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        digests.Add(path, Convert.ToHexString(SHA256.HashData(bytes)));
    }

    private sealed class Provider(Dictionary<CatalogIdentity, FixturePaths> stores, Dictionary<string, string> digests,
        string route, string fault, ICollection<PlayerDispatch> player) : INativeCatalogWorkflow
    {
        private readonly List<string> writes = [];
        private readonly List<PlaybackRequest> playback = [];
        private bool connected = true;
        public IReadOnlyList<string> NativeWrites => writes;
        public IReadOnlyList<string> AppCatalogRows => stores.Values.Where(files => File.Exists(files.AppNativeRows))
            .SelectMany(files => JsonSerializer.Deserialize<string[]>(File.ReadAllText(files.AppNativeRows))!).ToArray();
        public IReadOnlyList<PlaybackRequest> PlaybackRequests => playback;
        public int HostRequests { get; private set; }
        public int PeerReads { get; private set; }

        public CatalogFiles Fingerprint(CatalogIdentity catalog)
        {
            var files = stores[catalog];
            var media = Directory.GetFiles(files.Music, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal);
            return new(Digest(files.Config), Digest(files.Catalog), media.Select(Digest).ToArray());
        }

        public CatalogView Open(CatalogIdentity catalog)
        {
            if (connected || fault == "request offline")
            {
                if (route == "registered-replica") HostRequests++;
                if (route == "direct-replica") PeerReads++;
            }
            var files = stores[catalog];
            var view = Read(files);
            if (fault == "omit singleton")
            {
                view = view with { Items = view.Items.Where(item => item.Album.HasValue).ToArray() };
            }
            if (fault == "include foreign")
            {
                var foreign = Read(stores.Single(x => x.Key != catalog).Value);
                view = view with { Items = [.. view.Items, .. foreign.Items] };
            }
            if (!connected && fault == "hide pending")
            {
                view = view with { Items = view.Items.Where(item => File.Exists(Path.Combine(files.Music, item.RelativePath))).ToArray() };
            }
            if (fault == "write catalog")
            {
                File.AppendAllText(files.Catalog, Environment.NewLine);
                writes.Add(files.Catalog);
            }
            if (fault == "duplicate rows")
            {
                File.WriteAllText(files.AppNativeRows, JsonSerializer.Serialize(view.Items.Select(row => row.RelativePath).ToArray()));
            }
            return view;
        }

        public CatalogView Search(CatalogIdentity catalog, string title)
        {
            var view = Open(catalog);
            return view with { Items = view.Items.Where(item => item.Title.Contains(title, StringComparison.OrdinalIgnoreCase)).ToArray() };
        }

        public string[] ReadArtists(CatalogIdentity catalog) => Read(stores[catalog]).Items.Select(track => track.Artist)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

        public int[] ReadAlbums(CatalogIdentity catalog) => Read(stores[catalog]).Albums.OrderBy(album => album.Title, StringComparer.Ordinal)
            .Select(album => album.Id).ToArray();

        public Playlist[] ReadPlaylists(CatalogIdentity catalog)
        {
            var playlists = JsonSerializer.Deserialize<Playlist[]>(File.ReadAllText(stores[catalog].AppPlaylists))!;
            return fault == "drop repeat" ? playlists.Select(playlist => playlist with
                { Entries = playlist.Entries.DistinctBy(entry => entry.NativeTrack).ToArray() }).ToArray() : playlists;
        }

        /// <summary>Records a configured mutation at the selected native owner and keeps playlist storage independent.</summary>
        /// <remarks>2026-12-05: Exercise native item and app playlist ownership for TR-NATIVELIBRARY-ARCH-001#ac-contract.</remarks>
        /// <param name="write">The scoped native command with its resolved configuration.</param>
        /// <exception cref="InvalidOperationException">The native owner has no item with the requested identity.</exception>
        public void ApplyReviewedWrite(NativeWrite write)
        {
            var files = stores[write.Catalog];
            var native = Read(files);
            if (!native.Items.Any(item => item.Id == write.Item)) throw new InvalidOperationException("The reviewed native item is unavailable.");
            var applied = new NativeConfigurationEffect(write.Options.PathRule, write.Options.ImportMode, write.Options.Provider);
            var pathRule = fault == "ignore configured owner path" ? "fallback/{track}" : write.Options.PathRule;
            var updated = native.Items.Select(item => item.Id == write.Item
                ? item with { Title = "Reviewed native title", RelativePath = NativeDestination(pathRule, item), ConfiguredWrite = applied }
                : item).ToArray();
            File.WriteAllText(files.Catalog, JsonSerializer.Serialize(native with { Items = updated }));
            writes.Add(files.Catalog);
        }

        /// <summary>Materializes the selected owner's configured native destination for this exact item.</summary>
        /// <remarks>2026-12-05: TR-NATIVELIBRARY-ARCH-001#ac-contract compares an actual native path with independently specified route and override effects.</remarks>
        private static string NativeDestination(string rule, NativeItem item) =>
            rule.Replace("{track}", item.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
                .Replace("{title}", item.Title, StringComparison.Ordinal) + Path.GetExtension(item.RelativePath);

        public CatalogMediaState[] ReadAvailability(CatalogIdentity catalog)
        {
            var root = stores[catalog];
            return Read(root).Items.Select(track => (track.Id, State: VerifyAudio(root, track.RelativePath)
                    ? "verified" : "pending"))
                .Where(state => state.State != "pending" || fault != "hide pending")
                .Select(state => new CatalogMediaState(state.Id, state.State)).ToArray();
        }

        public PlaybackRequest Play(CatalogIdentity catalog, int item)
        {
            var origin = stores[catalog];
            var row = Read(origin).Items.SingleOrDefault(track => track.Id == item);
            if (row is null && fault == "play foreign")
            {
                origin = stores.Single(x => x.Key != catalog).Value;
                row = Read(origin).Items.SingleOrDefault(track => track.Id == item);
            }
            var relative = row?.RelativePath;
            var verified = relative is not null && VerifyAudio(origin, relative);
            var result = verified || (relative is not null && fault == "play pending")
                ? new PlaybackRequest(item, relative, true)
                : new(item, null, false);
            playback.Add(result);
            if (result.Started && result.RelativePath is { } media && fault != "no playback dispatch")
            {
                var playbackRoot = fault == "wrong playback root" ? stores.Single(store => store.Key != catalog).Value : origin;
                player.Add(new(catalog, item, Path.Combine(playbackRoot.Music, media)));
            }
            return result;
        }

        public void Disconnect() => connected = false;

        private static CatalogView Read(FixturePaths files) => JsonSerializer.Deserialize<CatalogView>(File.ReadAllText(files.Catalog))!;

        private static string Digest(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));

        private bool VerifyAudio(FixturePaths root, string relative)
        {
            var file = Path.Combine(root.Music, relative);
            return File.Exists(file) && digests.TryGetValue(file, out var expected) && Digest(file) == expected;
        }
    }
}
