using System.Security.Cryptography;
using System.Text;
using System.Net.Http.Json;
using System.Text.Json;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Adapters.Persistence;
using BeetsMan.Host.Adapters.Syncthing;
using BeetsMan.Host.Application;
using LiteDB;
using Microsoft.Extensions.DependencyInjection;
using Wire = BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Provisions the smallest catalog and exact receiver scope for a connected desktop publication.</summary>
/// <remarks>2026-11-27: Bind STB10 and TEST-FILESYNC-002 to a live sender and receiver for FR-FILESYNC-001#ac-playlist-drop and ac-safety.</remarks>
/// <remarks>2026-11-27: Reuse the receiver certificate policy with the STB10 consent fixture for TEST-FILESYNC-001.</remarks>
internal sealed class NativeAndroidPublication(string configPath) : IQueryHandler<BrowseCatalog, CatalogPage>,
    IQueryHandler<GetLibraryBatchMode, LibraryBatchMode>
{
    internal const string ConfigVariable = "BEETSMAN_TEST_NATIVE_ANDROID_PUBLICATION";
    internal const string LayoutVariable = "BEETSMAN_TEST_NATIVE_ANDROID_LAYOUT";
    internal const string RecoveryVariable = "BEETSMAN_TEST_NATIVE_ANDROID_RECOVERY";
    internal const string ReceiverRoot = "/storage/emulated/0/Music/Beets";
    internal const string AlternateProfile = "native-alternate";
    private const string Artist = "Béets Man Synthetic Artist";
    private const string AlternateArtist = "Native Layout Collision";
    private const string Album = "Beets Man Sync Test Album";
    private const string ExistingFile = "01 First Track.flac";
    private readonly string root = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(configPath)))!;
    private readonly NativeAndroidReceiverConnection receiverConnection = new();
    private Guid library;
    private string[] nativePeers = [];

    internal Uri Endpoint => receiverConnection.Endpoint;
    internal string Credential => receiverConnection.Credential;
    internal PlaylistVersion Playlist { get; private set; } = null!;
    internal string PlaylistName => $"Live Publish {Path.GetFileName(root)}";
    internal string PlaylistPath => $"playlists/{PlaylistName}.m3u8";
    internal string ExistingPath => $"{Artist}/{Album}/{ExistingFile}";
    internal string MissingPath => $"{Artist}/{Album}/04 Live Publish {Path.GetFileName(root)}.flac";
    internal string CollisionPath => $"{AlternateArtist}/{Album}/{Path.GetFileName(MissingPath)}";
    internal string AlternatePlaylistPath => $"alternate/sets/{PlaylistName}.m3u8";
    internal string Share => Path.Combine(root, "export");
    internal Guid LibraryId => library;
    internal bool ReplaceLayout => Environment.GetEnvironmentVariable(LayoutVariable) == "1";
    internal bool RecoverLayout => Environment.GetEnvironmentVariable(RecoveryVariable) == "1";
    internal string ExpectedPlaylist => $"#EXTM3U\n../{ExistingPath}\n../{MissingPath}\n../{ExistingPath}\n";
    internal string AlternatePlaylist => $"#EXTM3U\n../../{ExistingPath}\n../../{MissingPath}\n../../{ExistingPath}\n";
    internal string Receipt => Path.Combine(root, "ui-publication.json");
    internal string LayoutReceipt => Path.Combine(root, "ui-layout.json");
    internal string MissingSource => Path.Combine(Path.GetDirectoryName(root)!, "acceptance-fixture", "02 Second Track.flac");

    /// <summary>Seeds two catalog tracks and saves their real ordered playlist through the host writer.</summary>
    internal async Task SeedAsync(Guid library, Guid instance, string storePath, string music, CancellationToken token)
    {
        var artist = Guid.NewGuid();
        var alternateArtist = ReplaceLayout ? Guid.NewGuid() : artist;
        var album = Guid.NewGuid();
        var present = Guid.NewGuid();
        var missing = Guid.NewGuid();
        var missingName = Path.GetFileName(MissingPath);
        File.Copy(MissingSource, Path.Combine(music, missingName));
        File.Copy(Path.Combine(Share, ExistingPath), Path.Combine(music, ExistingFile));
        using (var seed = new LiteDatabase(storePath))
        {
            var artists = seed.GetCollection<BsonDocument>("catalog_artists");
            artists.Insert(new BsonDocument { ["_id"] = artist, ["LibraryId"] = library, ["Name"] = Artist });
            if (ReplaceLayout)
                artists.Insert(new BsonDocument { ["_id"] = alternateArtist, ["LibraryId"] = library, ["Name"] = AlternateArtist });
            seed.GetCollection<BsonDocument>("catalog_albums").Insert(new BsonDocument
                { ["_id"] = album, ["LibraryId"] = library, ["AlbumArtistId"] = artist, ["Title"] = Album });
            var tracks = seed.GetCollection<BsonDocument>("catalog_tracks");
            tracks.Insert(Track(present, ExistingFile, artist));
            tracks.Insert(Track(missing, missingName, alternateArtist));
        }
        using var store = LiteDbHostPlaylistStore.Open(storePath, false);
        var result = await new HostPlaylistWriter(store).SaveAsync(library, new AuthenticatedHostInstance(library, instance),
            new Wire.PlaylistSaveRequest(instance, Guid.NewGuid(), new(Wire.PlaylistSaveSourceKind.Draft, Guid.NewGuid()), null, null,
                PlaylistName, [new(Guid.NewGuid(), present), new(Guid.NewGuid(), missing), new(Guid.NewGuid(), present)]), token);
        if (result is not HostOutcome<Wire.PlaylistSaveResponse>.Success { Value: var saved })
            throw new InvalidDataException("The fixture playlist could not be saved through the host writer.");
        this.library = library;
        Playlist = new(saved.PlaylistId, saved.PlaylistRevision);

        BsonDocument Track(Guid id, string path, Guid artistId) => new()
            { ["_id"] = id, ["LibraryId"] = library, ["AlbumId"] = album, ["ArtistId"] = artistId, ["RelativePath"] = path };
    }

    /// <summary>Writes a case-owned versioned profile with an exact native collision and a new playlist location.</summary>
    /// <remarks>2026-11-27: Exercise STB20 review and owned removal for FR-FILESYNC-001#ac-layouts and ac-safety.</remarks>
    internal static async Task<string> WriteAlternateLayoutAsync(string caseRoot, CancellationToken token)
    {
        var file = Path.Combine(caseRoot, "alternate-layout.yaml");
        await File.WriteAllTextAsync(file, """
            id: native-alternate
            player: Alternate layout
            templateVersion: 1
            suggestedRoot: /storage/emulated/0/Music/Beets
            audioPathTemplate: '{artist}/{album}/{fileName}'
            playlistFormat: m3u8
            playlistPathTemplate: 'alternate/sets/{playlistName}.{playlistFormat}'
            """, token);
        return file;
    }

    /// <summary>Trusts the disposable TLS certificate for only the loopback receiver in the two production reader transports.</summary>
    internal void ConfigureReceiver(IServiceCollection services) => receiverConnection.Configure(services,
        nameof(SyncthingReceiverInventory), nameof(SyncthingDeviceExportReceiverVerifier));

    /// <summary>Records the endpoints' verified native IDs before recovery can change the fixture folder.</summary>
    internal void SetNativePeers(string sender, string receiver) => nativePeers = [sender, receiver];

    /// <summary>Changes only the pause flag on the owned receiver folder and verifies its applied state.</summary>
    /// <remarks>2026-11-27: Exercise real SCR55 interruptions for TEST-FILESYNC-002 and FR-FILESYNC-001#ac-safety.</remarks>
    internal async Task SetReceivingFolderPausedAsync(bool paused, CancellationToken token)
    {
        if (!RecoverLayout || nativePeers.Length != 2 || !Path.GetFileName(root).StartsWith("native-recovery-", StringComparison.Ordinal))
            throw new InvalidOperationException("An owned layout recovery fixture is required.");
        const string path = "rest/config/folders/beets-man-native-android";
        using var client = receiverConnection.CreateClient();
        if (await ReadPauseAsync() != paused)
        {
            using var response = await client.PatchAsJsonAsync(path, new { paused }, token);
            response.EnsureSuccessStatusCode();
            if (await ReadPauseAsync() != paused)
                throw new InvalidOperationException("The receiver did not apply its test pause state.");
        }

        async Task<bool> ReadPauseAsync()
        {
            using var document = await client.GetFromJsonAsync<JsonDocument>(path, token);
            var folder = document!.RootElement;
            var members = folder.GetProperty("devices");
            if (folder.GetProperty("type").GetString() != "receiveonly" ||
                folder.GetProperty("path").GetString()?.TrimEnd('/') != ReceiverRoot ||
                members.GetArrayLength() != 2 || !members.EnumerateArray().Select(device => device.GetProperty("deviceID").GetString())
                    .ToHashSet(StringComparer.Ordinal).SetEquals(nativePeers))
                throw new InvalidOperationException("The receiver folder differs from the verified fixture.");
            return folder.GetProperty("paused").GetBoolean();
        }
    }

    public Task<Outcome<CatalogPage>> HandleAsync(BrowseCatalog request, RequestContext context, CancellationToken token) =>
        Task.FromResult<Outcome<CatalogPage>>(new Outcome<CatalogPage>.Success(new(request.Category, request.Filter, request.Sort, 1,
            request.Category is CatalogCategory.Playlists ? [new(Playlist.PlaylistId, PlaylistName, []) { SavedPlaylist = Playlist }] : [])));

    public Task<Outcome<LibraryBatchMode>> HandleAsync(GetLibraryBatchMode request, RequestContext context, CancellationToken token) =>
        Task.FromResult<Outcome<LibraryBatchMode>>(new Outcome<LibraryBatchMode>.Success(new(library, null, 0, 0, false)));

    internal static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    internal static byte[] PlaylistBytes(string text) => Encoding.UTF8.GetBytes(text);

}
