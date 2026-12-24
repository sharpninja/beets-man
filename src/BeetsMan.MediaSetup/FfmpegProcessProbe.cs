using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace BeetsMan.MediaSetup;

/// <summary>Checks the identity and capabilities of resolved media executables with bounded, cancellable calls.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-runtime-capabilities, ac-wix-ffmpeg and TR-MEDIAWORKFLOW-ARCH-001#ac-contract require a successful FFprobe identity process before either caller reports readiness.</remarks>
public sealed class FfmpegProcessProbe : IFfmpegCapabilityProbe, IFfprobeIdentityProbe
{
    private const int MaximumOutputCharacters = 128 * 1024;

    /// <inheritdoc />
    public async Task<FfmpegCapabilityReport?> ProbeAsync(string executablePath, CancellationToken token)
    {
        var version = await ReadVersionAsync(executablePath, token).ConfigureAwait(false);
        if (version is null || !version.StartsWith("ffmpeg version ", StringComparison.OrdinalIgnoreCase))
            return null;

        var encoders = await ReadAsync(executablePath, "-encoders", token).ConfigureAwait(false);
        var formats = await ReadAsync(executablePath, "-muxers", token).ConfigureAwait(false);
        return encoders is null || formats is null ? null
            : new(version, Names(encoders, IsAudioEncoder), Names(formats, flags => flags.Contains('E', StringComparison.Ordinal)));
    }

    /// <inheritdoc />
    public async Task<bool> IsFfprobeAsync(string executablePath, CancellationToken token)
    {
        var version = await ReadVersionAsync(executablePath, token).ConfigureAwait(false);
        return version?.StartsWith("ffprobe version ", StringComparison.OrdinalIgnoreCase) == true;
    }

    private static async Task<string?> ReadVersionAsync(string executablePath, CancellationToken token)
    {
        var output = await ReadAsync(executablePath, "-version", token).ConfigureAwait(false);
        return output?.Split('\n', 2)[0].Trim();
    }

    private static bool IsAudioEncoder(string flags) => flags.Length == 6 && flags[0] == 'A';

    private static string[] Names(string text, Func<string, bool> accepts) =>
        [.. text.Split('\n').Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Where(columns => columns.Length > 1 && accepts(columns[0]) && columns[1] != "=")
            .SelectMany(columns => columns[1].Split(','))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    private static async Task<string?> ReadAsync(string path, string argument, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("-hide_banner");
        start.ArgumentList.Add(argument);
        start.Environment["LC_ALL"] = "C";

        try
        {
            using var process = Process.Start(start);
            if (process is null)
                return null;
            try
            {
                process.StandardInput.Close();
                var standard = ReadBoundedAsync(process.StandardOutput, deadline.Token);
                var errors = ReadBoundedAsync(process.StandardError, deadline.Token);
                await Task.WhenAll(standard, errors, process.WaitForExitAsync(deadline.Token)).ConfigureAwait(false);
                return process.ExitCode == 0 ? await standard.ConfigureAwait(false) : null;
            }
            finally
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    private static async Task<string?> ReadBoundedAsync(StreamReader reader, CancellationToken token)
    {
        var output = new StringBuilder();
        var buffer = new char[4096];
        var truncated = false;
        while (await reader.ReadAsync(buffer, token).ConfigureAwait(false) is var count && count > 0)
        {
            truncated |= count > MaximumOutputCharacters - output.Length;
            if (!truncated)
                output.Append(buffer, 0, count);
        }
        return truncated ? null : output.ToString();
    }
}
