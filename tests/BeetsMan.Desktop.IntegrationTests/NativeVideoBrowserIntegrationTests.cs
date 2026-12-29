using System.Diagnostics;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises the platform browser lifecycle in a real desktop process.</summary>
/// <remarks>2026-12-29: Verify the native mount, bridge, and detach for FR-MUSICVIDEO-001#ac-single-source-fallback.</remarks>
[Trait("Category", "NativeDesktop")]
public sealed class NativeVideoBrowserIntegrationTests
{
    /// <summary>Waits for both the document bridge and the native adapter release after removing the browser.</summary>
    [Fact]
    public async Task NativeAdapterLoadsReportsAndDetachesWithoutProviderMedia()
    {
        var token = TestContext.Current.CancellationToken;
        var tests = typeof(NativeVideoBrowserIntegrationTests).Assembly.Location;
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        string[] arguments = ["exec", "--runtimeconfig", Path.ChangeExtension(tests, ".runtimeconfig.json"), "--depsfile",
            Path.ChangeExtension(tests, ".deps.json"), typeof(NativeFixture.Program).Assembly.Location, "--video-browser-probe"];
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("The native browser probe did not start.");
        var output = process.StandardOutput.ReadToEndAsync(token);
        var errors = process.StandardError.ReadToEndAsync(token);
        try
        {
            await process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(35), token);
            Assert.True(process.ExitCode == 0, $"Native browser probe exit {process.ExitCode}: {await errors}");
            Assert.Contains("native-adapter-created; document-message-received; native-adapter-destroyed", await output, StringComparison.Ordinal);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }
}
