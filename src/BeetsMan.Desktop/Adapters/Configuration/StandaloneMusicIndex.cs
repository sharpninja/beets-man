using System.Security.Cryptography;
using System.Text;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Host.Contracts.V1;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Adapters.Configuration;

/// <summary>Discovers media files and tags for the native standalone desktop.</summary>
/// <remarks>2026-11-26: Populate the local catalog from the configured Music folder for FR-STARTUP-001#ac-local-index.</remarks>
internal static class StandaloneMusicIndex
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mp3", ".m4a", ".flac", ".wav", ".ogg", ".oga", ".opus", ".wma", ".aif", ".aiff", ".ape", ".wv", ".mpc" };

    /// <summary>Supplies the same audio formats to the guided-import file picker.</summary>
    /// <remarks>2026-11-26: Reuse media filters in SCR36 for FR-BEETS-001#ac-import.</remarks>
    internal static IReadOnlyList<string> AudioFilePatterns { get; } = [.. Extensions.Select(extension => "*" + extension).Order(StringComparer.Ordinal)];

    /// <summary>Checks whether a chosen file has a supported audio extension.</summary>
    internal static bool IsAudioPath(string path) => Extensions.Contains(Path.GetExtension(path));

    /// <summary>Indexes newly discovered files in one local transaction and leaves existing records and audio intact.</summary>
    internal static async Task RefreshAsync(LiteDbDesktopPlaylistStore store, LibraryBatchScope scope, string root, ILogger logger, CancellationToken token)
    {
        if (!Directory.Exists(root))
            return;
        if (await store.ReadIndexedPathsAsync(scope, token).ConfigureAwait(false) is not Outcome<HashSet<string>>.Success { Value: { } known })
            return;

        var changes = await Task.Run(() => Discover(scope.LibraryId, root, known, logger, token), token).ConfigureAwait(false);
        if (changes.Count == 0)
            return;
        var result = await store.AddIndexedMusicAsync(scope, changes.Values.ToArray(), token).ConfigureAwait(false);
        if (result is not Outcome<int>.Success saved)
        {
            token.ThrowIfCancellationRequested();
            logger.LogWarning(new EventId(1011, "LocalMusicIndexUnavailable"), "The standalone music index could not be updated.");
            return;
        }
        if (saved.Value > 0)
            logger.LogInformation(new EventId(1010, "LocalMusicIndexed"), "Indexed {TrackCount} existing local audio files.", saved.Value);
    }

    /// <summary>Reads tags on a worker thread and returns entities with portable, root-relative file paths.</summary>
    private static Dictionary<Guid, CatalogFeedChange> Discover(Guid library, string root, HashSet<string> known, ILogger logger,
        CancellationToken token)
    {
        var changes = new Dictionary<Guid, CatalogFeedChange>();
        Exception? firstUnreadable = null;
        var unreadable = 0;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };
        try
        {
            foreach (var path in Directory.EnumerateFiles(root, "*", options))
            {
                token.ThrowIfCancellationRequested();
                if (!Extensions.Contains(Path.GetExtension(path)))
                    continue;
                var relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
                if (known.Contains(relative))
                    continue;
                try { AddFile(path, relative); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                    TagLib.CorruptFileException or TagLib.UnsupportedFormatException)
                {
                    firstUnreadable ??= error;
                    unreadable++;
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            firstUnreadable ??= error;
            unreadable++;
        }
        if (firstUnreadable is not null)
        {
            DesktopFaults.Report(logger, DesktopFaults.Startup, firstUnreadable);
            logger.LogWarning(new EventId(1012, "LocalMusicIndexReadErrors"), "Skipped {UnreadableCount} unreadable files or folders.", unreadable);
        }
        return changes;

        void AddFile(string path, string relative)
        {
            using var file = TagLib.File.Create(path, TagLib.ReadStyle.Average);
            if ((file.Properties.MediaTypes & TagLib.MediaTypes.Audio) == 0)
                return;
            var tag = file.Tag;
            var title = Text(tag.Title) ?? Path.GetFileNameWithoutExtension(path);
            var artistName = Text(tag.FirstPerformer);
            var albumArtistName = Text(tag.FirstAlbumArtist) ?? artistName;
            var albumTitle = Text(tag.Album);
            var artist = Artist(artistName);
            var albumArtist = Artist(albumArtistName);
            var album = albumTitle is null ? (Guid?)null : Id("album", $"{albumArtist:N}/{albumTitle}");
            if (album is { } albumId)
                Add(CatalogEntityKind.Album, albumId, new ReplicaAlbum(albumTitle!, null, albumArtist));
            var trackId = Id("track", OperatingSystem.IsWindows() ? relative.ToUpperInvariant() : relative);
            Add(CatalogEntityKind.Track, trackId, new ReplicaTrack(title, relative, artist, album, null, Text(tag.FirstGenre),
                Number(tag.Track), Number(tag.Disc), Number(tag.Year), null,
                file.Properties.Duration > TimeSpan.Zero ? file.Properties.Duration.Ticks : null, true, albumTitle, true, Text(tag.FirstAlbumArtist)));
        }

        Guid? Artist(string? name)
        {
            if (name is null)
                return null;
            var id = Id("artist", name);
            Add(CatalogEntityKind.Artist, id, new ReplicaArtist(name, null));
            return id;
        }

        void Add(CatalogEntityKind kind, Guid id, CatalogReplicaEntity entity) =>
            changes.TryAdd(id, new(kind, CatalogEntityOperation.Upsert, id, entity));

        Guid Id(string entity, string key) => new(SHA256.HashData(Encoding.UTF8.GetBytes($"{library:N}/{entity}/{key}")).AsSpan(0, 16));
        static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        static int? Number(uint value) => value is > 0 and <= int.MaxValue ? (int)value : null;
    }
}
