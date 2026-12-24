using System.Buffers.Binary;
using System.Security.Cryptography;
using SoundFlow.Backends.MiniAudio;
using SoundFlow.Enums;
using SoundFlow.Structs;
using static BeetsMan.Testing.NativeUpdateWriteAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Creates private tagged FLAC fixtures and decodes fresh encoded bytes at the readback boundary.</summary>
/// <remarks>2026-12-13: TEST-NATIVELIBRARY-001#ac-mock-then-bind uses the same encoded samples and tags in both file-owner fixtures.</remarks>
internal sealed class NativeUpdateWriteEncodedMedia : IDisposable
{
    internal enum Signal { Read, Write, Missing, Unrelated, Changed }
    private sealed record EncodedSignal(string Bytes, string PcmSha256);

    // Five 32-sample PCM inputs, losslessly encoded with flac and verified independently before embedding.
    private static readonly EncodedSignal[] Signals =
    [
        new("ZkxhQwAAACIQABAAAAAxAAAxCsRA8AAAACC85CMGj9f07z/+v4tIECbjhAAAKCAAAAByZWZlcmVuY2UgbGliRkxBQyAxLjUuMCAyMDI1MDIxMQAAAAD/+GkIAB9AEYLTbmrujKjC4PxLLRoOoiCkL8e7+ISjCTJmoSoK6ti9MOyzSNi4AGDR",
            "B782EEA055A7D8171597AB2F961CE2A554D494B1A7D24C4907EE9A92682E7818"),
        new("ZkxhQwAAACIQABAAAAA3AAA3CsRA8AAAACA8C2G4SYBduONSqeqWtorRhAAAKCAAAAByZWZlcmVuY2UgbGliRkxBQyAxLjUuMCAyMDI1MDIxMQAAAAD/+GkIAB9AEAYlNUv2n6X8SVUF6aNzn4JCUwuxn62VvTjvSO5eb+N/BBlERG5JdMJOxRVUAKlR",
            "4EF123A80B33FEFC53F1F0F68E0BC488ACABE853FE71DC240D53E18FA00B33F3"),
        new("ZkxhQwAAACIQABAAAAAxAAAxCsRA8AAAACB4gNlAPt3IGlK3POk3y8HVhAAAKCAAAAByZWZlcmVuY2UgbGliRkxBQyAxLjUuMCAyMDI1MDIxMQAAAAD/+GkIAB9AEUFptzV3RlRhcH4llo0HURBSF+Pd/EJRhJkzUJUFdWxemHZZpGxcABVX",
            "9639C413388EEC44F00EB02D4ABBA1D4F3A1DBCED0B2A4EDF0BB0C28521D66FC"),
        new("ZkxhQwAAACIQABAAAAA6AAA6CsRA8AAAACAYcifPsJP/Pc8vra6lADK3hAAAKCAAAAByZWZlcmVuY2UgbGliRkxBQyAxLjUuMCAyMDI1MDIxMQAAAAD/+GkIAB9AEAZkWjLSxfXuk+lGCdldsCaQ416hDRL9JTJ2KYq8LfMBslNINquOOxPTv3ENCPJMAIqh",
            "7BE3D77C98E5A28221A523CF84540344E5607D5EA4666824CACD3275F07110D6"),
        new("ZkxhQwAAACIQABAAAAA3AAA3CsRA8AAAACDmokuU74oSLqffPtoe9qeohAAAKCAAAAByZWZlcmVuY2UgbGliRkxBQyAxLjUuMCAyMDI1MDIxMQAAAAD/+GkIAB9AEYMSmqX7T9L+JKqC9NG5z8EhKYXYz9bK3px3pHcvN/G/ggyiIjckumEnYoqqAIaZ",
            "9E2DEEB5E82856BAE6F705FA213A60C3E66CA4787627EC2DB3CF211D0EEF61E1")
    ];

    private readonly DirectoryInfo root;
    private readonly Dictionary<string, Signal> originalSignals = new(StringComparer.Ordinal);

    internal NativeUpdateWriteEncodedMedia()
        : this(Directory.CreateTempSubdirectory("beets-update-write-flac-"))
    {
    }

    internal NativeUpdateWriteEncodedMedia(DirectoryInfo root) => this.root = root;

    internal static string ExpectedPcm(Signal signal) => Signals[(int)signal].PcmSha256;

    internal void Seed(string logicalPath, string title, Tags tags, OtherFields fields, Signal signal)
    {
        var path = PhysicalPath(logicalPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Convert.FromBase64String(Signals[(int)signal].Bytes));
        originalSignals.Add(logicalPath, signal);
        WriteEmbedded(logicalPath, title, tags, fields);
    }

    internal AudioFile[] ReadTagSnapshots() => [.. originalSignals.Keys.Where(Exists).Select(ReadTags)];

    internal bool Exists(string logicalPath) => File.Exists(PhysicalPath(logicalPath));

    internal void Remove(string logicalPath) => File.Delete(PhysicalPath(logicalPath));

    internal AudioFile ReadTags(string logicalPath)
    {
        var path = PhysicalPath(logicalPath);
        using var encoded = TagLib.File.Create(path, TagLib.ReadStyle.None);
        var tag = encoded.Tag;
        return new(logicalPath, tag.Title!, new(tag.Genres.Single(), (int)tag.Year), Hash(File.ReadAllBytes(path)),
            ExpectedPcm(originalSignals[logicalPath]), new(tag.Performers.Single(), tag.Album!, tag.AlbumArtists.Single(),
                (int)tag.Track, (int)tag.Disc, tag.Comment ?? ""));
    }

    internal void WriteGenreAndYear(string logicalPath, Tags tags, string? title = null, string? comment = null)
    {
        using var encoded = TagLib.File.Create(PhysicalPath(logicalPath), TagLib.ReadStyle.None);
        encoded.Tag.Genres = [tags.Genre];
        encoded.Tag.Year = (uint)tags.Year;
        if (title is not null) encoded.Tag.Title = title;
        if (comment is not null) encoded.Tag.Comment = comment;
        encoded.Save();
    }

    internal void ChangeAudioOnly(string logicalPath)
    {
        var embedded = ReadTags(logicalPath);
        File.WriteAllBytes(PhysicalPath(logicalPath), Convert.FromBase64String(Signals[(int)Signal.Changed].Bytes));
        WriteEmbedded(logicalPath, embedded.EmbeddedTitle, embedded.Tags, embedded.Other);
    }

    internal DecodedAudio DecodeFile(string logicalPath)
    {
        // Read the exact encoded file once so the full-file hash and independently decoded PCM cover the same bytes.
        var encoded = File.ReadAllBytes(PhysicalPath(logicalPath));
        using var input = new MemoryStream(encoded, writable: false);
        var format = new AudioFormat { Format = SampleFormat.F32, Channels = 1, SampleRate = 44_100 };
        using var decoder = new MiniAudioCodecFactory().TryCreateDecoder(input, out _, format)
            ?? throw new InvalidDataException($"The encoded audio fixture could not be decoded: {logicalPath}");
        Span<float> samples = stackalloc float[64];
        using var pcm = new MemoryStream();
        Span<byte> sampleBytes = stackalloc byte[sizeof(short)];
        int count;
        while ((count = decoder.Decode(samples)) > 0)
        {
            foreach (var sample in samples[..count])
            {
                BinaryPrimitives.WriteInt16LittleEndian(sampleBytes, checked((short)MathF.Round(sample * 32768)));
                pcm.Write(sampleBytes);
            }
        }
        return new(logicalPath, Hash(encoded), decoder.SampleRate, decoder.Channels, (int)(pcm.Length / sizeof(short)),
            Hash(pcm.ToArray()));
    }

    private void WriteEmbedded(string logicalPath, string title, Tags tags, OtherFields fields)
    {
        using var encoded = TagLib.File.Create(PhysicalPath(logicalPath), TagLib.ReadStyle.None);
        var tag = encoded.Tag;
        tag.Title = title;
        tag.Genres = [tags.Genre];
        tag.Year = (uint)tags.Year;
        tag.Performers = [fields.Artist];
        tag.Album = fields.Album;
        tag.AlbumArtists = [fields.AlbumArtist];
        tag.Track = (uint)fields.Track;
        tag.Disc = (uint)fields.Disc;
        tag.Comment = fields.Comment;
        encoded.Save();
    }

    private string PhysicalPath(string logicalPath) => Path.Combine(root.FullName, logicalPath);

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    public void Dispose() => root.Delete(recursive: true);
}
