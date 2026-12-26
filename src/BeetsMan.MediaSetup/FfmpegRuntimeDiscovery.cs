using System.Security.Cryptography;

namespace BeetsMan.MediaSetup;

/// <summary>Probes one explicit FFmpeg executable for capabilities.</summary>
public interface IFfmpegCapabilityProbe
{
    /// <summary>Returns capabilities for a usable executable, or null when the probe fails.</summary>
    Task<FfmpegCapabilityReport?> ProbeAsync(string executablePath, CancellationToken token);
}

/// <summary>Identifies an executable as FFprobe by running the resolved file.</summary>
public interface IFfprobeIdentityProbe
{
    /// <summary>Returns whether the executable successfully identifies as FFprobe.</summary>
    Task<bool> IsFfprobeAsync(string executablePath, CancellationToken token);
}

/// <summary>Capabilities reported by the executable that was probed.</summary>
public sealed record FfmpegCapabilityReport(string Version, IReadOnlyList<string> Encoders, IReadOnlyList<string> Containers);

/// <summary>The independently observed paths and hashes of both executables.</summary>
public sealed record FfmpegExecutablePair(string ExecutablePath, string Sha256, string ProbeExecutablePath, string ProbeSha256);

/// <summary>An observed runtime pair and its audio capabilities.</summary>
public sealed record DiscoveredFfmpeg(FfmpegExecutablePair Files, FfmpegCapabilityReport Capabilities)
{
    /// <summary>The full path of the FFmpeg executable.</summary>
    public string ExecutablePath => Files.ExecutablePath;

    /// <summary>The observed SHA-256 of the FFmpeg executable.</summary>
    public string Sha256 => Files.Sha256;
}

/// <summary>Admits only an executable pair whose capabilities, identity and unchanged bytes were verified.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-runtime-capabilities, ac-wix-ffmpeg and TR-MEDIAWORKFLOW-ARCH-001#ac-contract.</remarks>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-runtime-capabilities and ac-wix-ffmpeg require a matching encoder and muxer for at least one supported format.</remarks>
public sealed class FfmpegRuntimeDiscovery(IFfmpegCapabilityProbe probe, IFfprobeIdentityProbe? probeIdentity = null)
{
    private readonly IFfprobeIdentityProbe companionProbe = probeIdentity ?? probe as IFfprobeIdentityProbe ?? new FfmpegProcessProbe();

    /// <summary>Returns the first usable, unchanged pair from the supplied search order.</summary>
    public async Task<DiscoveredFfmpeg?> DiscoverAsync(IEnumerable<string> candidates, CancellationToken token)
    {
        foreach (var candidate in candidates)
        {
            token.ThrowIfCancellationRequested();
            if (!Path.IsPathFullyQualified(candidate))
                continue;
            var path = Path.GetFullPath(candidate);
            var companion = FfmpegInstallLayout.CompanionProbe(path);
            var before = await ReadPairAsync(path, companion, token).ConfigureAwait(false);
            if (before is null)
                continue;

            if (!await companionProbe.IsFfprobeAsync(companion, token).ConfigureAwait(false))
                continue;
            var capabilities = await probe.ProbeAsync(path, token).ConfigureAwait(false);
            if (capabilities is null || string.IsNullOrWhiteSpace(capabilities.Version) ||
                !FfmpegAudioFormats.AvailableEncodings(capabilities).Any())
                continue;

            var after = await ReadPairAsync(path, companion, token).ConfigureAwait(false);
            if (before == after)
                return new(before, capabilities);
        }
        return null;
    }

    private static async Task<FfmpegExecutablePair?> ReadPairAsync(string path, string companion, CancellationToken token)
    {
        var digest = await ReadDigestAsync(path, token).ConfigureAwait(false);
        if (digest is null)
            return null;
        var probeDigest = await ReadDigestAsync(companion, token).ConfigureAwait(false);
        return probeDigest is null ? null : new(path, digest, companion, probeDigest);
    }

    /// <summary>Reads the verified candidate bytes asynchronously through a sequentially buffered stream.</summary>
    /// <remarks>2026-12-25: FR-MEDIAWORKFLOW-001#ac-runtime-capabilities and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind use buffered asynchronous reads while preserving full executable digest verification and cancellation.</remarks>
    private static async Task<string?> ReadDigestAsync(string path, CancellationToken token)
    {
        try
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            return Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
