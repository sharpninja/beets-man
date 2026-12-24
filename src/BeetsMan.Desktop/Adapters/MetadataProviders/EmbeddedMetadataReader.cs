using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MetadataProviders;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Adapters.MetadataProviders;

/// <summary>Reads only the consumer-selected audio file through the local TagLib boundary.</summary>
internal sealed class EmbeddedMetadataReader(ILogger logger) : IMetadataEmbeddedReader
{
    /// <inheritdoc />
    public Task<Outcome<ImmutableArray<MetadataCandidate>>> ReadAsync(MetadataLookupSubject subject, string path, CancellationToken token) =>
        Task.Run(() => Read(subject, path, token), token);

    private Outcome<ImmutableArray<MetadataCandidate>> Read(MetadataLookupSubject subject, string path, CancellationToken token)
    {
        try
        {
            using var file = TagLib.File.Create(path, TagLib.ReadStyle.None);
            token.ThrowIfCancellationRequested();
            var tag = file.Tag;
            var title = Value(tag.Title);
            var artist = Credits(tag.Performers);
            var album = Value(tag.Album);
            var albumArtist = Credits(tag.AlbumArtists);
            if (title is null && artist is null && album is null && albumArtist is null && tag.Track == 0)
                return new Outcome<ImmutableArray<MetadataCandidate>>.Success([]);

            ImmutableArray<MetadataTrackCandidate> tracks = tag.Track is > 0 and <= int.MaxValue
                ? [new((int)tag.Track, title, artist)] : [];
            var reviewTitle = subject.Consumer == MetadataConsumer.GuidedImport ? album ?? title : title;
            return new Outcome<ImmutableArray<MetadataCandidate>>.Success(
                [new(subject.NativeIdentity, reviewTitle, artist, album, albumArtist, tracks)]);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or TagLib.CorruptFileException or
            TagLib.UnsupportedFormatException or ArgumentException or NotSupportedException)
        {
            logger.LogWarning(error, "Could not read embedded metadata for the selected media.");
            return new Outcome<ImmutableArray<MetadataCandidate>>.DependencyFailure("metadata-embedded-read-failed",
                error is IOException or UnauthorizedAccessException);
        }
    }

    private static string? Credits(IEnumerable<string> names) => Value(string.Join("; ", names.Where(name => Value(name) is not null)));

    private static string? Value(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;
}
