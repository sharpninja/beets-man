using System.Diagnostics;
using System.Text;

namespace BeetsMan.Desktop.Adapters.MediaJobs;

/// <summary>Runs one local media tool with literal arguments and separately drains its two output streams.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-runtime-capabilities and ac-convert-extract keep worker I/O cancellable and off the dispatcher.</remarks>
internal static class MediaToolProcess
{
    /// <summary>Runs the tool and returns the directly observed stdout result and bounded diagnostics.</summary>
    internal static async Task<(int ExitCode, T Output, string Diagnostic)> RunAsync<T>(string executable,
        IEnumerable<string> arguments, Func<Stream, CancellationToken, Task<T>> readOutput, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true
        };
        start.Environment["LC_ALL"] = "C";
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new IOException("The media executable did not start.");
        try
        {
            process.StandardInput.Close();
            var output = readOutput(process.StandardOutput.BaseStream, cancellationToken);
            var diagnostic = ReadTextAsync(process.StandardError.BaseStream, 16_384, cancellationToken);
            await Task.WhenAll(output, diagnostic, process.WaitForExitAsync(cancellationToken)).ConfigureAwait(false);
            return (process.ExitCode, await output.ConfigureAwait(false), await diagnostic.ConfigureAwait(false));
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Reads bounded UTF-8 output, draining additional data to let the worker terminate.</summary>
    internal static async Task<string> ReadTextAsync(Stream stream, int maxChars, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        var value = new StringBuilder();
        var buffer = new char[4096];
        var truncated = false;
        while (await reader.ReadAsync(buffer, cancellationToken).ConfigureAwait(false) is var count && count > 0)
        {
            var remaining = maxChars - value.Length;
            if (remaining > 0)
                value.Append(buffer, 0, Math.Min(remaining, count));
            truncated |= count > remaining;
        }
        return truncated ? string.Empty : value.ToString();
    }
}
