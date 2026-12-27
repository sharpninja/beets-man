using System.Collections.Immutable;
using System.Globalization;
using BeetsMan.Desktop.Adapters.MetadataProviders;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Adapters.Playback;

/// <summary>Reads the embedded tag owner and immutable audio format of the verified Track Details file.</summary>
/// <remarks>2026-12-27: Separate file tags from catalog tags and reject format editing for FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
internal sealed class NativeTrackDetailsMediaReader(ILogger logger) : INativeTrackDetailsMediaReader
{
    /// <inheritdoc />
    public Task<Outcome<NativeTrackDetailsMedia>> ReadDetailsMediaAsync(string path, CancellationToken token) =>
        Task.Run(() => Read(path, token), token);

    /// <summary>Reads only the verified local file through the same TagLib boundary as native intake.</summary>
    private Outcome<NativeTrackDetailsMedia> Read(string path, CancellationToken token)
    {
        try
        {
            using var file = TagLib.File.Create(path, TagLib.ReadStyle.Average);
            token.ThrowIfCancellationRequested();
            var tags = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
            var tag = file.Tag;
            Add("title", tag.Title);
            Add("artist", string.Join("; ", tag.Performers));
            Add("album", tag.Album);
            Add("albumartist", string.Join("; ", tag.AlbumArtists));
            Add("genre", string.Join("; ", tag.Genres));
            AddNumber("year", tag.Year);
            AddNumber("track", tag.Track);
            AddNumber("disc", tag.Disc);
            // 2026-12-27: Reuse the native import field reader under FR-PLAYBACKPROFILE-001#ac-track-details.
            foreach (var field in NativeImportTagReader.ReadExtendedTags(tag))
                Add(field.Name, field.Value);
            var props = file.Properties;
            var type = Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
            var channels = props.AudioChannels switch { 1 => "mono", 2 => "stereo", > 2 => FormattableString.Invariant($"{props.AudioChannels} channels"), _ => null };
            var rate = props.AudioSampleRate > 0 ? FormattableString.Invariant($"{props.AudioSampleRate / 1000d:0.###} kHz") : null;
            var format = string.Join(' ', new[] { type, rate, channels }.Where(value => !string.IsNullOrWhiteSpace(value)));
            return new Outcome<NativeTrackDetailsMedia>.Success(new(tags.ToImmutable(), format, props.Duration > TimeSpan.Zero ? props.Duration : null));

            void Add(string key, string? value)
            {
                if (!string.IsNullOrWhiteSpace(value))
                    tags.Add(key, value);
            }

            void AddNumber(string key, uint value)
            {
                if (value > 0)
                    tags.Add(key, value.ToString(CultureInfo.InvariantCulture));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or TagLib.CorruptFileException or TagLib.UnsupportedFormatException)
        {
            LogReadFailure(logger, error);
            return new Outcome<NativeTrackDetailsMedia>.DependencyFailure("track-details-embedded-tags-unavailable", error is IOException);
        }
    }

    /// <summary>Records unavailable file facts without reporting a native catalog write.</summary>
    private static readonly Action<ILogger, Exception?> LogReadFailure =
        LoggerMessage.Define(LogLevel.Warning, new EventId(6111, nameof(NativeTrackDetailsMediaReader)), "Track Details could not read the embedded file");
}
