using System.Security.Cryptography;
using System.Text.Json;

namespace BeetsMan.Desktop.Tests;

/// <summary>Exercises native metadata creation independently of audio arrival and playback dispatch.</summary>
/// <remarks>2026-12-05: Introduce separate item, album, app and playback ports for FR-LIBRARYREPLICA-001#ac-native-pending-track and TEST-LIBRARYREPLICA-001#ac-mock-then-bind.</remarks>
internal sealed class ReplicaPendingFixture : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("beets-mock-pending-track-");

    /// <summary>Describes stable metadata and the optional source album, with the reviewed media digest.</summary>
    internal sealed record Metadata(string Catalog, string StableId, string Title, string? Album, string Digest);
    internal sealed record Item(string StableId, string Title, int Id, int? Album);
    internal sealed record Album(int Id, string Title);
    internal sealed record CreateCall(string Catalog, string Kind, string StableId);
    private string FileFor(string catalog, string name) => Path.Combine(folder.FullName, $"{catalog}-{name}");
    private string Audio => FileFor("receiver-catalog", "pending.flac");
    private string Placeholder => FileFor("listener", "app-placeholder.json");
    private readonly List<CreateCall> effects = [];
    private readonly ICollection<string> playback;
    private readonly string fault;

    internal ReplicaPendingFixture(string fault, ICollection<string> playback)
    {
        this.fault = fault;
        this.playback = playback;
        File.WriteAllText(FileFor("foreign-catalog", "item.json"), JsonSerializer.Serialize(new Item("track-1", "Foreign item", 73, 39)));
        File.WriteAllText(FileFor("foreign-catalog", "album.json"), JsonSerializer.Serialize(new Album(39, "Foreign album")));
    }

    internal IReadOnlyList<CreateCall> Calls => effects;

    internal void Apply(Metadata input)
    {
        if (fault == "app placeholder")
        {
            File.WriteAllText(Placeholder, JsonSerializer.Serialize(input));
            return;
        }
        var owner = fault == "wrong scope" ? "foreign-catalog" : input.Catalog;
        var albumId = input.Album is { } title ? CreateAlbum(owner, title) : (int?)null;
        CreateItem(owner, input, albumId);
    }

    internal Item? ReadItem(string owner) => Load<Item>(FileFor(owner, "item.json"));
    internal Album? ReadAlbum(string owner) => Load<Album>(FileFor(owner, "album.json"));
    internal int PlaceholderCount => File.Exists(Placeholder) ? 1 : 0;

    internal string TryPlay(Metadata item)
    {
        var native = ReadItem(item.Catalog);
        var expectedAlbum = item.Album is null || native?.Album == ReadAlbum(item.Catalog)?.Id;
        var mediaExists = File.Exists(Audio);
        var readable = native is not null && expectedAlbum && mediaExists && AudioDigest() == item.Digest;
        if (readable || (!mediaExists && fault == "plays pending media") || (mediaExists && fault == "plays corrupt media"))
        {
            playback.Add(Audio);
            return "playable";
        }
        return "pending";
    }

    internal void ReceiveAudio(byte[] content) => File.WriteAllBytes(Audio, content);
    internal string AudioDigest() => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Audio)));
    public void Dispose() => folder.Delete(recursive: true);

    private int CreateAlbum(string owner, string title)
    {
        const int nativeAlbumId = 14;
        effects.Add(new(owner, "Album", title));
        File.WriteAllText(FileFor(owner, "album.json"), JsonSerializer.Serialize(new Album(nativeAlbumId, title)));
        return nativeAlbumId;
    }

    private void CreateItem(string owner, Metadata input, int? album)
    {
        effects.Add(new(owner, "Item", input.StableId));
        var row = new Item(input.StableId, input.Title, fault == "wrong native id" ? 73 : 2, album);
        File.WriteAllText(FileFor(owner, "item.json"), JsonSerializer.Serialize(row));
    }

    private static T? Load<T>(string path) where T : class => File.Exists(path)
        ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) : null;
}
