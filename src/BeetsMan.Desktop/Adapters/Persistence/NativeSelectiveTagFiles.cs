using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using BeetsMan.Host.Contracts.V1;
using SoundFlow.Backends.MiniAudio;
using SoundFlow.Enums;
using SoundFlow.Structs;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Writes only explicitly reviewed embedded fields on a protected copy and verifies unchanged audio.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review and ac-native-update-write preserve unrelated tags and recorded audio.</remarks>
internal static class NativeSelectiveTagFiles
{
    internal static bool Supports(NativeField field) => field.Name switch
    {
        "title" or "artist" or "album" or "albumartist" or "genre" or "comments" =>
            field.Kind == NativeFieldKind.Text && field.Value is not null,
        "year" or "track" or "disc" => field.Kind == NativeFieldKind.Integer &&
            uint.TryParse(field.Value, NumberStyles.None, CultureInfo.InvariantCulture, out _),
        _ => false
    };

    /// <summary>Reads only the reviewed file-sourced fields from its actual held encoded object.</summary>
    internal static ImmutableArray<NativeField> ReadFields(Stream source, string relativePath, ImmutableArray<string> fields)
    {
        using var media = TagLib.File.Create(new HeldFile(relativePath, source), TagLib.ReadStyle.None);
        var tag = media.Tag;
        return [.. fields.Select(name => name switch
        {
            "title" => Text(name, tag.Title),
            "artist" => Text(name, tag.FirstPerformer),
            "album" => Text(name, tag.Album),
            "albumartist" => Text(name, tag.FirstAlbumArtist),
            "genre" => Text(name, tag.FirstGenre),
            "comments" => Text(name, tag.Comment),
            "year" => NumberField(name, tag.Year),
            "track" => NumberField(name, tag.Track),
            "disc" => NumberField(name, tag.Disc),
            _ => throw new InvalidDataException("The requested exact embedded field is unsupported.")
        })];

        static NativeField Text(string name, string? value) => new(name, NativeFieldKind.Text, value ?? string.Empty);
        static NativeField NumberField(string name, uint value) => new(name, NativeFieldKind.Integer, value.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>Applies complete typed field choices to an unpublished copy using the working file's own verified codec.</summary>
    internal static void EditAndVerify(Stream candidate, string relativePath, ImmutableArray<NativeField> approved,
        CancellationToken token)
    {
        if (approved.IsDefaultOrEmpty || approved.Any(field => !Supports(field)) ||
            approved.Select(field => field.Name).Distinct(StringComparer.Ordinal).Count() != approved.Length)
            throw new InvalidDataException("The approved metadata contains unsupported or duplicated embedded fields.");

        var file = new HeldFile(relativePath, candidate);
        var before = Inspect(file, token);
        using (var media = TagLib.File.Create(file, TagLib.ReadStyle.None))
        {
            foreach (var field in approved)
            {
                token.ThrowIfCancellationRequested();
                Apply(media.Tag, field);
            }
            media.Save();
        }
        var after = Inspect(file, token);
        var desired = before.Tags.SetItems(approved.Select(field => KeyValuePair.Create(field.Name, field.Value!)));
        if (before.Codec != after.Codec || before.AudioSha256 != after.AudioSha256 ||
            !desired.SequenceEqual(after.Tags) || !before.PictureDigests.SequenceEqual(after.PictureDigests))
            throw new InvalidDataException("The protected copy's fresh tag or decoded-audio readback differs from the reviewed edit.");
    }

    private static Snapshot Inspect(HeldFile file, CancellationToken token)
    {
        using var media = TagLib.File.Create(file, TagLib.ReadStyle.Average);
        var tag = media.Tag;
        var channels = media.Properties.AudioChannels;
        var rate = media.Properties.AudioSampleRate;
        if (channels <= 0 || rate <= 0)
            throw new InvalidDataException("The exact encoded owner could not be inspected for channel and sample rate.");
        var tags = ImmutableSortedDictionary.CreateRange(StringComparer.Ordinal, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["title"] = tag.Title ?? string.Empty,
            ["artist"] = string.Join('\u001f', tag.Performers),
            ["album"] = tag.Album ?? string.Empty,
            ["albumartist"] = string.Join('\u001f', tag.AlbumArtists),
            ["genre"] = string.Join('\u001f', tag.Genres),
            ["comments"] = tag.Comment ?? string.Empty,
            ["year"] = tag.Year.ToString(CultureInfo.InvariantCulture),
            ["track"] = tag.Track.ToString(CultureInfo.InvariantCulture),
            ["disc"] = tag.Disc.ToString(CultureInfo.InvariantCulture),
            ["composer"] = string.Join('\u001f', tag.Composers),
            ["tracktotal"] = tag.TrackCount.ToString(CultureInfo.InvariantCulture),
            ["disctotal"] = tag.DiscCount.ToString(CultureInfo.InvariantCulture),
            ["lyrics"] = tag.Lyrics ?? string.Empty,
            ["copyright"] = tag.Copyright ?? string.Empty
        });
        var pictureDigests = tag.Pictures.Select(image => Convert.ToHexString(SHA256.HashData(image.Data.Data))).ToImmutableArray();
        var codec = FormattableString.Invariant($"{media.Properties.Description}\n{channels}\n{rate}\n{media.Properties.BitsPerSample}");
        file.Source.Position = 0;
        var format = new AudioFormat { Format = SampleFormat.F32, Channels = channels, SampleRate = rate };
        using var decoder = new MiniAudioCodecFactory().TryCreateDecoder(file.Source, out _, format)
            ?? throw new InvalidDataException("The protected encoded owner could not be decoded without audio output.");
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var frames = new float[8192];
        int count;
        var samples = 0L;
        while ((count = decoder.Decode(frames)) > 0)
        {
            token.ThrowIfCancellationRequested();
            digest.AppendData(MemoryMarshal.AsBytes(frames.AsSpan(0, count)));
            samples = checked(samples + count);
        }
        if (samples == 0)
            throw new InvalidDataException("The protected encoded owner contains no independently decoded samples.");
        return new(tags, codec, Convert.ToHexString(digest.GetHashAndReset()), pictureDigests);
    }

    private static void Apply(TagLib.Tag tag, NativeField field)
    {
        var text = field.Value!;
        switch (field.Name)
        {
            case "title": tag.Title = text; break;
            case "artist": tag.Performers = [text]; break;
            case "album": tag.Album = text; break;
            case "albumartist": tag.AlbumArtists = [text]; break;
            case "genre": tag.Genres = [text]; break;
            case "comments": tag.Comment = text; break;
            case "year": tag.Year = Number(text); break;
            case "track": tag.Track = Number(text); break;
            case "disc": tag.Disc = Number(text); break;
            default: throw new InvalidDataException("The reviewed embedded field is unsupported.");
        }
    }

    private static uint Number(string value) => uint.Parse(value, CultureInfo.InvariantCulture);

    private sealed class HeldFile(string name, Stream source) : TagLib.File.IFileAbstraction
    {
        public string Name { get; } = name;
        public Stream Source { get; } = source;

        public Stream ReadStream => Rewind();
        public Stream WriteStream => Rewind();

        public void CloseStream(Stream stream) { }

        private Stream Rewind()
        {
            Source.Position = 0;
            return Source;
        }
    }

    private sealed record Snapshot(ImmutableSortedDictionary<string, string> Tags, string Codec, string AudioSha256, ImmutableArray<string> PictureDigests);
}
