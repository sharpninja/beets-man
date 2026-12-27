using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.NativeIntake;
using BeetsMan.Host.Contracts.V1;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Adapters.MetadataProviders;

/// <summary>Reads the selected native import member's embedded metadata without modifying its media.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag keeps file bytes independent of the reviewed catalog fields.</remarks>
internal sealed class NativeImportTagReader(ILogger logger) : INativeImportTagReader
{
    /// <inheritdoc />
    public Task<Outcome<NativeImportTags>> ReadAsync(string path, CancellationToken token) =>
        Task.Run(() => Read(path, token), token);

    private Outcome<NativeImportTags> Read(string path, CancellationToken token)
    {
        try
        {
            using var file = TagLib.File.Create(path, TagLib.ReadStyle.Average);
            token.ThrowIfCancellationRequested();
            var tag = file.Tag;
            var media = new NativeImportTags(Value(tag.Title), string.Join("; ", tag.Performers), Value(tag.Album),
                string.Join("; ", tag.AlbumArtists), string.Join("; ", tag.Genres), Number(tag.Year), Number(tag.Track),
                Number(tag.Disc), file.Properties.Duration.TotalSeconds, ReadExtendedTags(tag));
            return new Outcome<NativeImportTags>.Success(media);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or TagLib.CorruptFileException or
            TagLib.UnsupportedFormatException or ArgumentException or NotSupportedException)
        {
            logger.LogWarning(error, "Could not inspect native import embedded metadata.");
            return new Outcome<NativeImportTags>.DependencyFailure("native-import-tags-unavailable",
                error is IOException or UnauthorizedAccessException);
        }
    }

    /// <summary>Reads the extended metadata shared by guided import and Track Details.</summary>
    /// <remarks>2026-12-27: Reuse embedded field extraction under FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
    internal static ImmutableArray<NativeField> ReadExtendedTags(TagLib.Tag tag)
    {
        var fields = ImmutableArray.CreateBuilder<NativeField>();
        Add("title_sort", tag.TitleSort);
        Add("artist_sort", string.Join("; ", tag.PerformersSort));
        Add("albumartist_sort", string.Join("; ", tag.AlbumArtistsSort));
        Add("composer", string.Join("; ", tag.Composers));
        Add("comments", tag.Comment);
        Add("lyrics", tag.Lyrics);
        Add("mb_albumid", tag.MusicBrainzReleaseId);
        Add("mb_trackid", tag.MusicBrainzTrackId);
        AddNumber("tracktotal", tag.TrackCount);
        AddNumber("disctotal", tag.DiscCount);
        return fields.ToImmutable();

        void Add(string name, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) fields.Add(new(name, NativeFieldKind.Text, value.Trim()));
        }

        void AddNumber(string name, uint value)
        {
            if (value > 0)
                fields.Add(new(name, NativeFieldKind.Integer, value.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
    }

    private static int Number(uint value) => value <= int.MaxValue ? (int)value : 0;
    private static string Value(string? value) => value?.Trim() ?? string.Empty;
}
