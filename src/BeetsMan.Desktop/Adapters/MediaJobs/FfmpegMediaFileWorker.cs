using System.Collections.Immutable;
using System.ComponentModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaJobs;
using BeetsMan.MediaSetup;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Adapters.MediaJobs;

/// <summary>Inspects and processes local files through the exact resolved FFmpeg and FFprobe executables.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-runtime-capabilities, ac-convert-extract and TR-MEDIAWORKFLOW-ARCH-001#ac-contract bind runtime and output observations to actual processes.</remarks>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-runtime-capabilities uses the shared setup encoding match while retaining compatible stream copy after admission.</remarks>
internal sealed class FfmpegMediaFileWorker(FfmpegRuntimeDiscovery discovery, IEnumerable<string> candidates, ILogger logger)
    : IMediaFileWorker
{
    /// <inheritdoc />
    public async Task<Outcome<MediaRuntime>> InspectRuntimeAsync(CancellationToken cancellationToken)
    {
        try
        {
            var resolved = await discovery.DiscoverAsync(candidates, cancellationToken).ConfigureAwait(false);
            if (resolved is null)
                return new Outcome<MediaRuntime>.DependencyFailure("media-runtime-unavailable", true);

            var encodings = FfmpegAudioFormats.AvailableEncodings(resolved.Capabilities)
                .Select(format => new MediaEncodingCapability(format.Container, format.Encoder, format.Codec,
                    format.Setting, format.Minimum, format.Maximum)).ToImmutableArray();
            var copy = FfmpegAudioFormats.Supported.Where(format =>
                    resolved.Capabilities.Containers.Contains(format.Muxer, StringComparer.Ordinal))
                .Select(format => new MediaCopyCapability(format.Container, format.Codec)).ToImmutableArray();
            var files = resolved.Files;
            return new Outcome<MediaRuntime>.Success(new(files.ExecutablePath, files.ProbeExecutablePath, resolved.Capabilities.Version,
                files.Sha256, files.ProbeSha256, encodings, copy));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new Outcome<MediaRuntime>.Cancelled();
        }
        catch (Exception error) when (IsWorkerError(error))
        {
            return ReportFailure<MediaRuntime>(error, "media-runtime-unavailable");
        }
    }

    /// <inheritdoc />
    public async Task<Outcome<MediaFileFacts>> InspectFileAsync(MediaRuntime runtime, string path, CancellationToken cancellationToken)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            if (!await MatchesAsync(runtime.ProbeExecutable, runtime.ProbeSha256, deadline.Token).ConfigureAwait(false))
                return new Outcome<MediaFileFacts>.DependencyFailure("media-runtime-changed", true);

            var fullPath = Path.GetFullPath(path);
            var before = await HashFileAsync(fullPath, deadline.Token).ConfigureAwait(false);
            var result = await MediaToolProcess.RunAsync(runtime.ProbeExecutable,
                ["-v", "error", "-show_entries", "stream=index,codec_type,codec_name,channels:stream_tags:format=format_name,duration:format_tags",
                    "-of", "json", "-i", fullPath],
                (stream, token) => MediaToolProcess.ReadTextAsync(stream, 262_144, token), deadline.Token).ConfigureAwait(false);
            if (result.ExitCode != 0 || string.IsNullOrEmpty(result.Output))
                return ReportProcessFailure<MediaFileFacts>("media-file-inspection-failed", result.Diagnostic);
            if (!await MatchesAsync(fullPath, before, deadline.Token).ConfigureAwait(false))
                return new Outcome<MediaFileFacts>.Conflict("media-source-changed", null);

            using var document = JsonDocument.Parse(result.Output);
            var format = document.RootElement.GetProperty("format");
            var descriptors = document.RootElement.GetProperty("streams").EnumerateArray().ToArray();
            var streams = descriptors.Select(ReadStream).ToImmutableArray();
            var container = Text(format, "format_name") ?? string.Empty;
            var opus = string.Equals(container, "ogg", StringComparison.Ordinal) && streams.Length == 1 &&
                string.Equals(streams[0].Codec, "opus", StringComparison.Ordinal);
            var tags = ReadTags(opus ? descriptors[0] : format);
            var duration = double.TryParse(Text(format, "duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) &&
                double.IsFinite(seconds) && seconds > 0 ? seconds : (double?)null;
            return new Outcome<MediaFileFacts>.Success(new(fullPath, before, opus ? "ogg,opus" : container, tags, streams, duration));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new Outcome<MediaFileFacts>.Cancelled();
        }
        catch (Exception error) when (IsWorkerError(error) || error is OperationCanceledException or JsonException or KeyNotFoundException)
        {
            return ReportFailure<MediaFileFacts>(error, "media-file-inspection-failed");
        }
    }

    /// <inheritdoc />
    public async Task<Outcome<IMediaWriteSession>> OpenWriteSessionAsync(MediaRuntime runtime, CancellationToken cancellationToken)
    {
        try
        {
            return await MatchesAsync(runtime.Executable, runtime.Sha256, cancellationToken).ConfigureAwait(false)
                ? new Outcome<IMediaWriteSession>.Success(new WriteSession(this, runtime, cancellationToken))
                : new Outcome<IMediaWriteSession>.DependencyFailure("media-runtime-changed", true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new Outcome<IMediaWriteSession>.Cancelled();
        }
        catch (Exception error) when (IsWorkerError(error))
        {
            return ReportFailure<IMediaWriteSession>(error, "media-worker-unavailable");
        }
    }

    /// <summary>Runs a reviewed operation and reads its actual stream mapping and progress from FFmpeg.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-convert-extract and TR-MEDIAWORKFLOW-ARCH-001#ac-contract observe the executed mapping and bounded worker lifetime.</remarks>
    /// <remarks>2026-12-31: FR-MEDIAWORKFLOW-001#ac-convert-extract and FR-NATIVELIBRARY-001#ac-import-retag preserve stock beets-compatible M4A tags and reviewed additional fields before independent verification.</remarks>
    private async Task<Outcome<MediaWorkerWriteResult>> WriteMediaAsync(MediaRuntime runtime, MediaWorkerRequest request,
        IProgress<MediaWorkerProgress> progress, CancellationToken cancellationToken)
    {
        try
        {
            var encoding = request.Encoding;
            var arguments = new List<string>
            {
                "-nostdin", "-hide_banner", "-v", "info", "-nostats", "-progress", "pipe:1", "-n", "-i", request.InputPath, "-map",
                FormattableString.Invariant($"0:{request.InputStream}"), "-vn", "-sn", "-dn", "-map_metadata", "-1",
                "-c:a", encoding.CopyStream ? "copy" : encoding.Encoder!
            };
            if (encoding.QualityValue is { } quality && !encoding.CopyStream)
            {
                var compression = string.Equals(encoding.Quality, "compression", StringComparison.Ordinal);
                arguments.Add(compression ? "-compression_level" : "-b:a");
                arguments.Add(compression ? quality.ToString(CultureInfo.InvariantCulture) :
                    FormattableString.Invariant($"{quality}k"));
            }
            AddTags(arguments, request.Tags);
            if (!string.IsNullOrWhiteSpace(request.Language))
                arguments.AddRange(["-metadata:s:a:0", $"language={request.Language}"]);
            arguments.AddRange(["-f", Muxer(encoding.Container), request.StagedPath]);
            progress.Report(new(request.DurationSeconds is > 0 ? 0 : null));
            var result = await MediaToolProcess.RunAsync(runtime.Executable, arguments,
                (stream, token) => ReadProgressAsync(stream, request.DurationSeconds, progress, token), cancellationToken).ConfigureAwait(false);
            if (result.ExitCode != 0)
                return ReportProcessFailure<MediaWorkerWriteResult>("media-worker-failed", result.Diagnostic);
            if (ReadMappedInputStream(result.Diagnostic) is not { } mapped)
                return ReportProcessFailure<MediaWorkerWriteResult>("media-worker-map-unavailable", result.Diagnostic);
            cancellationToken.ThrowIfCancellationRequested();
            if (string.Equals(encoding.Container, "m4a", StringComparison.Ordinal) && request.Tags.Additional is { Count: > 0 } additional)
                WriteM4aAdditionalTags(request.StagedPath, additional);
            return new Outcome<MediaWorkerWriteResult>.Success(new(mapped));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new Outcome<MediaWorkerWriteResult>.Cancelled();
        }
        catch (Exception error) when (IsWorkerError(error) || error is TagLib.CorruptFileException or TagLib.UnsupportedFormatException)
        {
            return ReportFailure<MediaWorkerWriteResult>(error, "media-worker-failed");
        }
    }

    /// <summary>Stores reviewed additional fields in the staged M4A alongside its conventional MP4 tags.</summary>
    /// <remarks>2026-12-31: FR-MEDIAWORKFLOW-001#ac-convert-extract and FR-NATIVELIBRARY-001#ac-import-retag keep fields unsupported by FFmpeg's conventional MP4 writer available to independent readback.</remarks>
    private static void WriteM4aAdditionalTags(string path, ImmutableDictionary<string, string> additional)
    {
        using var media = TagLib.File.Create(path, "taglib/m4a", TagLib.ReadStyle.None);
        if (media.GetTag(TagLib.TagTypes.Apple, create: true) is not TagLib.Mpeg4.AppleTag tag)
            throw new InvalidDataException("The staged M4A could not open its Apple metadata.");
        foreach (var pair in additional)
            tag.SetDashBox("com.apple.iTunes", pair.Key, pair.Value);
        media.Save();
    }

    /// <summary>Decodes FFmpeg's progress records and leaves the verified completion to the coordinator.</summary>
    private static async Task<bool> ReadProgressAsync(Stream stream, double? duration, IProgress<MediaWorkerProgress> progress,
        CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream, leaveOpen: true);
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            const string elapsedKey = "out_time_us=";
            if (duration is > 0 && line.StartsWith(elapsedKey, StringComparison.Ordinal) &&
                long.TryParse(line.AsSpan(elapsedKey.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var elapsed) && elapsed >= 0)
                progress.Report(new(Math.Min(0.99, elapsed / 1_000_000.0 / duration.Value)));
        }
        return true;
    }

    /// <summary>Reads the one source stream that FFmpeg reported mapping into its only output.</summary>
    private static int? ReadMappedInputStream(string diagnostic)
    {
        const string source = "Stream #0:";
        const string destination = " -> #0:0 ";
        using var reader = new StringReader(diagnostic);
        int? mapping = null;
        while (reader.ReadLine() is { } line)
        {
            var trimmed = line.Trim();
            if (string.Equals(trimmed, "Stream mapping:", StringComparison.Ordinal))
            {
                mapping = null;
                while (reader.Peek() is ' ' or '\t' && reader.ReadLine() is { } entry)
                {
                    var observed = entry.Trim().AsSpan();
                    if (!observed.StartsWith(source, StringComparison.Ordinal))
                        break;
                    var operatorIndex = observed.IndexOf(destination, StringComparison.Ordinal);
                    if (mapping is not null || operatorIndex <= source.Length ||
                        !int.TryParse(observed[source.Length..operatorIndex], NumberStyles.None, CultureInfo.InvariantCulture, out var index))
                        return null;
                    mapping = index;
                }
            }
        }
        return mapping;
    }

    /// <summary>Owns the cancellation source for one native encoding operation through output verification.</summary>
    private sealed class WriteSession(FfmpegMediaFileWorker worker, MediaRuntime runtime, CancellationToken lifetime) : IMediaWriteSession
    {
        private readonly CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        private int written;

        public async Task<Outcome<MediaWorkerWriteResult>> WriteAsync(MediaWorkerRequest request, IProgress<MediaWorkerProgress> progress,
            CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref written, 1) != 0)
                return new Outcome<MediaWorkerWriteResult>.Conflict("media-worker-session-used", null);
            using var command = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, cancellationToken);
            return await worker.WriteMediaAsync(runtime, request, progress, command.Token).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync().ConfigureAwait(false);
            stop.Dispose();
        }
    }

    /// <inheritdoc />
    public async Task<Outcome<string>> ReadTranscodeReferenceAsync(MediaRuntime runtime, MediaWorkerRequest approved,
        string referencePath, CancellationToken cancellationToken)
    {
        try
        {
            if (!await MatchesAsync(runtime.Executable, runtime.Sha256, cancellationToken).ConfigureAwait(false))
                return new Outcome<string>.DependencyFailure("media-runtime-changed", true);
            var arguments = new List<string>
            {
                "-v", "error", "-nostdin", "-n", "-i", approved.InputPath, "-map",
                FormattableString.Invariant($"0:{approved.InputStream}"), "-c:a", approved.Encoding.Encoder!, "-f", Muxer(approved.Encoding.Container)
            };
            if (approved.Encoding.QualityValue is { } bitrate)
                arguments.AddRange(["-b:a", FormattableString.Invariant($"{bitrate}k")]);
            arguments.Add(referencePath);
            var reference = await MediaToolProcess.RunAsync(runtime.Executable, arguments,
                (stream, token) => MediaToolProcess.ReadTextAsync(stream, 4096, token), cancellationToken).ConfigureAwait(false);
            if (reference.ExitCode != 0)
                return ReportProcessFailure<string>("media-reference-readback-failed", reference.Diagnostic);
            return await ReadAudioDigestAsync(runtime, referencePath, 0, decoded: true, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new Outcome<string>.Cancelled();
        }
        catch (Exception error) when (IsWorkerError(error))
        {
            return ReportFailure<string>(error, "media-reference-readback-failed");
        }
    }

    /// <inheritdoc />
    public async Task<Outcome<string>> ReadAudioDigestAsync(MediaRuntime runtime, string path, int streamIndex, bool decoded,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!await MatchesAsync(runtime.Executable, runtime.Sha256, cancellationToken).ConfigureAwait(false))
                return new Outcome<string>.DependencyFailure("media-runtime-changed", true);

            var arguments = new List<string>
            {
                "-nostdin", "-v", "error", "-i", path, "-map", FormattableString.Invariant($"0:{streamIndex}"),
                "-vn", "-sn", "-dn"
            };
            if (decoded)
            {
                arguments.AddRange(["-c:a", "pcm_s16le", "-f", "s16le", "pipe:1"]);
                var result = await MediaToolProcess.RunAsync(runtime.Executable, arguments, HashStreamAsync,
                    cancellationToken).ConfigureAwait(false);
                return result.ExitCode == 0 ? new Outcome<string>.Success(result.Output)
                    : ReportProcessFailure<string>("media-audio-readback-failed", result.Diagnostic);
            }

            arguments.AddRange(["-c:a", "copy", "-f", "hash", "-hash", "sha256", "pipe:1"]);
            var hashResult = await MediaToolProcess.RunAsync(runtime.Executable, arguments,
                (stream, token) => MediaToolProcess.ReadTextAsync(stream, 4096, token), cancellationToken).ConfigureAwait(false);
            var text = hashResult.Output.Trim();
            return hashResult.ExitCode == 0 && text.StartsWith("SHA256=", StringComparison.Ordinal) && text.Length == 71 &&
                text.AsSpan(7).ToString().All(Uri.IsHexDigit)
                ? new Outcome<string>.Success(text[7..].ToUpperInvariant())
                : ReportProcessFailure<string>("media-audio-readback-failed", hashResult.Diagnostic);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new Outcome<string>.Cancelled();
        }
        catch (Exception error) when (IsWorkerError(error))
        {
            return ReportFailure<string>(error, "media-audio-readback-failed");
        }
    }

    /// <summary>Maps ordinary container aliases to FFmpeg muxer identifiers.</summary>
    private static string Muxer(string container) => string.Equals(container, "m4a", StringComparison.Ordinal) ? "mp4" : container;

    /// <summary>Reads an observed stream and its optional language tag.</summary>
    private static MediaStream ReadStream(JsonElement value)
    {
        var kind = Text(value, "codec_type") switch
        {
            "audio" => MediaStreamKind.Audio,
            "video" => MediaStreamKind.Video,
            "subtitle" => MediaStreamKind.Subtitle,
            _ => MediaStreamKind.Other
        };
        var language = value.TryGetProperty("tags", out var tags) ? Text(tags, "language") : null;
        var channels = value.TryGetProperty("channels", out var count) && count.TryGetInt32(out var channelsValue)
            ? channelsValue : 0;
        return new(value.GetProperty("index").GetInt32(), kind, Text(value, "codec_name") ?? string.Empty, channels, language);
    }

    /// <summary>Reads descriptive media tags while excluding container-specific technical values.</summary>
    private static MediaTags ReadTags(JsonElement format)
    {
        var values = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.OrdinalIgnoreCase);
        if (format.TryGetProperty("tags", out var tags))
            foreach (var property in tags.EnumerateObject())
                if (property.Value.ValueKind == JsonValueKind.String)
                    values[property.Name] = property.Value.GetString()!;
        var track = values.GetValueOrDefault("track")?.Split('/', 2)[0];
        int? trackNumber = int.TryParse(track, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
        var result = new MediaTags(values.GetValueOrDefault("title"), values.GetValueOrDefault("artist"),
            values.GetValueOrDefault("album"), values.GetValueOrDefault("album_artist"), trackNumber);
        foreach (var technical in new[] { "title", "artist", "album", "album_artist", "track", "encoder", "major_brand",
            "minor_version", "compatible_brands", "duration", "language" })
            values.Remove(technical);
        return result with { Additional = values.ToImmutable() };
    }

    /// <summary>Supplies approved descriptive tags as individual media arguments.</summary>
    private static void AddTags(List<string> arguments, MediaTags tags)
    {
        var pairs = tags.Additional ?? ImmutableDictionary<string, string>.Empty;
        foreach (var pair in pairs)
            arguments.AddRange(["-metadata", $"{pair.Key}={pair.Value}"]);
        foreach (var pair in new (string Key, string? Value)[]
        {
            ("title", tags.Title), ("artist", tags.Artist), ("album", tags.Album), ("album_artist", tags.AlbumArtist),
            ("track", tags.TrackNumber?.ToString(CultureInfo.InvariantCulture))
        })
            if (pair.Value is not null)
                arguments.AddRange(["-metadata", $"{pair.Key}={pair.Value}"]);
    }

    /// <summary>Reads a string-valued element without guessing values for absent or numeric fields.</summary>
    private static string? Text(JsonElement source, string name) =>
        source.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;

    /// <summary>Hashes an actual file opened for readback.</summary>
    /// <remarks>2026-12-25: FR-MEDIAWORKFLOW-001#ac-runtime-capabilities and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind use buffered asynchronous reads while preserving full executable digest verification and cancellation.</remarks>
    internal static async Task<string> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using (stream.ConfigureAwait(false))
            return await HashStreamAsync(stream, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Hashes the actual bytes from a tool's separately opened stream.</summary>
    private static async Task<string> HashStreamAsync(Stream stream, CancellationToken cancellationToken) =>
        Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));

    /// <summary>Compares the current file bytes with one reviewed digest.</summary>
    private static async Task<bool> MatchesAsync(string path, string digest, CancellationToken cancellationToken) =>
        string.Equals(await HashFileAsync(path, cancellationToken).ConfigureAwait(false), digest, StringComparison.Ordinal);

    /// <summary>Recognizes expected platform failures when opening and running a local media tool.</summary>
    private static bool IsWorkerError(Exception error) => error is IOException or UnauthorizedAccessException
        or Win32Exception or InvalidOperationException or ArgumentException;

    /// <summary>Records an exception before producing a typed dependency failure.</summary>
    private Outcome<T> ReportFailure<T>(Exception error, string code)
    {
        logger.LogWarning(error, "Local media worker failed with {MediaCode}.", code);
        return new Outcome<T>.DependencyFailure(code, true);
    }

    /// <summary>Records tool diagnostics before producing a typed dependency failure.</summary>
    private Outcome<T> ReportProcessFailure<T>(string code, string diagnostic)
    {
        logger.LogWarning("Local media worker failed with {MediaCode}. {MediaDiagnostic}", code, diagnostic);
        return new Outcome<T>.DependencyFailure(code, true);
    }
}
