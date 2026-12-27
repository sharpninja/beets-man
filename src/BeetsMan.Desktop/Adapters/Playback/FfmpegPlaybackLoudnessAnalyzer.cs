using System.ComponentModel;
using System.Globalization;
using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.MediaJobs;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.MediaSetup;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Adapters.Playback;

/// <summary>Measures EBU R128 loudness and true peak through the desktop's validated FFmpeg runtime.</summary>
/// <remarks>2026-12-27: Measure the selected audio file without writing media for FR-PLAYBACKPROFILE-001#ac-loudness.</remarks>
internal sealed class FfmpegPlaybackLoudnessAnalyzer(FfmpegRuntimeDiscovery discovery, string[] candidates, ILogger logger)
    : IPlaybackLoudnessAnalyzer
{
    private MeasurementCache? last;

    /// <inheritdoc />
    public async Task<PlaybackLoudnessMeasurement?> MeasureAsync(string path, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var sourceHash = await DigestAsync(path, deadline.Token).ConfigureAwait(false);
            if (Volatile.Read(ref last) is { } prior && string.Equals(prior.Hash, sourceHash, StringComparison.Ordinal))
                return prior.Measurement;
            var runtime = await discovery.DiscoverAsync(candidates, deadline.Token).ConfigureAwait(false);
            if (runtime is null)
                return null;

            var result = await MediaToolProcess.RunAsync(runtime.Files.ExecutablePath,
                ["-nostdin", "-hide_banner", "-v", "info", "-nostats", "-i", path, "-map", "0:a:0",
                    "-af", "ebur128=peak=true:framelog=verbose", "-f", "null", "pipe:1"],
                static (stream, ct) => MediaToolProcess.ReadTextAsync(stream, 1024, ct), deadline.Token).ConfigureAwait(false);
            if (result.ExitCode != 0 || ReadSummary(result.Diagnostic) is not { } measurement ||
                !string.Equals(await DigestAsync(path, deadline.Token).ConfigureAwait(false), sourceHash, StringComparison.Ordinal))
                return null;
            Volatile.Write(ref last, new(sourceHash, measurement));
            return measurement;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception ||
            ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            LogUnavailable(logger, ex);
            return null;
        }
    }

    /// <summary>Parses only the final FFmpeg summary, excluding the periodic frame output.</summary>
    internal static PlaybackLoudnessMeasurement? ReadSummary(string text)
    {
        var integrated = text.LastIndexOf("Integrated loudness:", StringComparison.Ordinal);
        var peak = text.LastIndexOf("True peak:", StringComparison.Ordinal);
        return integrated < 0 || peak <= integrated ||
            ReadNumber(text.AsSpan(integrated, peak - integrated), "I:", "LUFS") is not { } loudness ||
            ReadNumber(text.AsSpan(peak), "Peak:", "dBFS") is not { } truePeak
            ? null : new(loudness, truePeak);
    }

    /// <summary>Reads one invariant measurement line from the validated tool output.</summary>
    private static double? ReadNumber(ReadOnlySpan<char> text, string label, string unit)
    {
        foreach (var range in text.Split('\n'))
        {
            var line = text[range].Trim();
            if (!line.StartsWith(label, StringComparison.Ordinal) || !line.EndsWith(unit, StringComparison.Ordinal))
                continue;
            var number = line[label.Length..^unit.Length].Trim();
            return double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
                ? value : null;
        }
        return null;
    }

    /// <summary>Identifies the exact media bytes before and after the read-only analysis.</summary>
    private static async Task<string> DigestAsync(string path, CancellationToken token)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
    }

    /// <summary>Reports a local analysis failure without interrupting neutral playback.</summary>
    private static readonly Action<ILogger, Exception?> LogUnavailable =
        LoggerMessage.Define(LogLevel.Warning, new EventId(6110, nameof(FfmpegPlaybackLoudnessAnalyzer)), "Playback loudness analysis is unavailable");

    /// <summary>Reuses the last exact-media measurement without growing a catalog-sized cache.</summary>
    private sealed record MeasurementCache(string Hash, PlaybackLoudnessMeasurement Measurement);
}
