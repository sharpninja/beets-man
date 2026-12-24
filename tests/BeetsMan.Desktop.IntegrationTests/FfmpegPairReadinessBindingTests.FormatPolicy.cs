using BeetsMan.Desktop.Adapters.MediaJobs;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaJobs;
using BeetsMan.MediaSetup;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using PairAssertions = BeetsMan.Testing.FfmpegPairReadinessAssertions;
using static BeetsMan.Testing.FfmpegFormatAdmissionContract;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class FfmpegPairReadinessBindingTests
{
    /// <summary>Runs the mock-first admission scenarios through executable listings, Desktop and transactional setup.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-runtime-capabilities and ac-wix-ffmpeg, TR-MEDIAWORKFLOW-ARCH-001#ac-contract, TEST-MEDIAWORKFLOW-001#ac-mock-then-bind.</remarks>
    [Theory]
    [Trait("Platform", "Linux")]
    [InlineData("desktop", "unrelated")]
    [InlineData("desktop", "crossed")]
    [InlineData("reuse", "unrelated")]
    [InlineData("reuse", "crossed")]
    [InlineData("bundle", "unrelated")]
    [InlineData("bundle", "crossed")]
    [InlineData("download", "unrelated")]
    [InlineData("download", "crossed")]
    public async Task ActualListingsRequireOneSupportedEncodingPair(string route, string encoderCase)
    {
        var scenario = Create(route, encoderCase);
        using var fixture = new Fixture();
        var capabilities = new ObservedCapability();
        var earlier = fixture.CreateFormatTool("earlier", scenario.Incompatible, windowsNames: !scenario.IsDesktop);
        var later = fixture.CreateFormatTool("later", Valid, windowsNames: !scenario.IsDesktop);

        if (scenario.UsesArchive)
        {
            VerifyResult(scenario, await ProvisionThroughActualSetupAsync(fixture, scenario, capabilities, earlier, later));
            return;
        }

        if (scenario.IsReuse)
        {
            var manifest = fixture.SeedManifest(hosted: true, completeManifest: true, completeArchive: true);
            var install = await fixture.DispatchAsync(manifest, [earlier.Encoder, later.Encoder], capabilities);
            VerifyResult(scenario, new(earlier, later, later, fixture.Observe(install, later, later.Encoder, later.Probe),
                null, [.. capabilities.Reads], [], [], [], []));
            Assert.Empty(fixture.Downloads.Requests);
            Assert.DoesNotContain(fixture.Steps, step => step.Step is FfmpegSetupStep.Download or FfmpegSetupStep.BundleRead);
            Assert.False(Directory.Exists(Path.GetDirectoryName(fixture.Managed)));
            Assert.Equal(earlier, ReadPair(earlier.Encoder, earlier.Probe));
            return;
        }

        var token = TestContext.Current.CancellationToken;
        var worker = new FfmpegMediaFileWorker(new(capabilities, new FfmpegProcessProbe()),
            [earlier.Encoder, later.Encoder], NullLogger.Instance);
        var runtime = Assert.IsType<Outcome<MediaRuntime>.Success>(await worker.InspectRuntimeAsync(token)).Value;
        var selected = new PairAssertions.Pair(runtime.Executable, runtime.Sha256, runtime.ProbeExecutable, runtime.ProbeSha256);
        VerifyResult(scenario, new(earlier, later, null, new(selected, null, null, null, false, 0), null, [.. capabilities.Reads], [],
            [.. runtime.Encodings.Select(encoding => encoding.Encoder + ":" + encoding.Container)],
            [.. runtime.CopyRules.Select(copy => copy.Codec + ":" + copy.Container)], []));
        Assert.Equal(earlier, ReadPair(earlier.Encoder, earlier.Probe));
        Assert.Equal(later, ReadPair(later.Encoder, later.Probe));
        await fixture.ProveActualCopyAsync(worker, runtime, token);
    }

    private static async Task<Evidence> ProvisionThroughActualSetupAsync(Fixture fixture, Scenario scenario,
        ObservedCapability capabilities, PairAssertions.Pair earlier, PairAssertions.Pair later)
    {
        var retained = fixture.SeedPriorFormatTool(scenario.Incompatible);
        var hosted = string.Equals(scenario.Route, "download", StringComparison.Ordinal);
        var wrongManifest = fixture.SeedManifest(hosted, completeManifest: true, completeArchive: true, earlier.Encoder, earlier.Probe);
        var rejected = await fixture.DispatchAsync(wrongManifest, [], capabilities);
        var first = fixture.Observe(rejected, retained, fixture.Managed, fixture.ManagedProbe);
        var reads = capabilities.Reads.ToArray();
        var sources = Fixture.AcquiredSources(fixture.Steps);
        var downloads = hosted ? new[] { Fixture.ApprovedDownload } : [];
        Assert.Equal(downloads, fixture.Downloads.Requests);
        Assert.False(Directory.Exists(Path.GetDirectoryName(fixture.Managed) + ".previous"));

        fixture.Steps.Clear();
        capabilities.Reads.Clear();
        fixture.Downloads.Requests.Clear();
        var goodManifest = fixture.SeedManifest(hosted, completeManifest: true, completeArchive: true, later.Encoder, later.Probe);
        var retried = await fixture.DispatchAsync(goodManifest, [], capabilities);
        var second = fixture.Observe(retried, retained, fixture.Managed, fixture.ManagedProbe);
        Assert.Equal(downloads, fixture.Downloads.Requests);
        Assert.False(Directory.Exists(Path.GetDirectoryName(fixture.Managed) + ".previous"));
        var wrong = earlier with { Encoder = fixture.Managed, Probe = fixture.ManagedProbe };
        var correct = later with { Encoder = fixture.Managed, Probe = fixture.ManagedProbe };
        return new(wrong, correct, retained, first, second, reads, [.. capabilities.Reads], [], [],
            [.. sources, .. Fixture.AcquiredSources(fixture.Steps)]);
    }

    private sealed class ObservedCapability : IFfmpegCapabilityProbe
    {
        private readonly FfmpegProcessProbe process = new();
        internal List<ObservedListings> Reads { get; } = [];

        public async Task<FfmpegCapabilityReport?> ProbeAsync(string executablePath, CancellationToken token)
        {
            var report = await process.ProbeAsync(executablePath, token).ConfigureAwait(false);
            if (report is not null)
                Reads.Add(new(executablePath, new([.. report.Encoders], [.. report.Containers])));
            return report;
        }
    }

    private sealed partial class Fixture
    {
        internal PairAssertions.Pair CreateFormatTool(string directory, Listings profile, bool windowsNames)
        {
            var files = CopyPair(directory, windowsNames);
            WriteProfile(files.Encoder, profile, directory);
            File.AppendAllText(files.Probe, directory);
            return Assert.IsType<PairAssertions.Pair>(ReadPair(files.Encoder, files.Probe));
        }

        internal PairAssertions.Pair SeedPriorFormatTool(Listings profile)
        {
            var directory = Path.GetDirectoryName(Managed)!;
            Directory.CreateDirectory(directory);
            WriteProfile(Managed, profile, "retained installed runtime");
            File.Copy(sourceProbe, ManagedProbe);
            File.AppendAllText(ManagedProbe, "retained installed runtime");
            SeedManifest(hosted: false, completeManifest: true, completeArchive: true, Managed, ManagedProbe);
            File.Copy(Path.Combine(Setup, FfmpegProvisioningManifest.FileName), Path.Combine(directory, ".beets-man-ffmpeg.json"));
            return Assert.IsType<PairAssertions.Pair>(ReadPair(Managed, ManagedProbe));
        }

        private void WriteProfile(string path, Listings profile, string label)
        {
            var encoderRows = string.Join(Environment.NewLine, profile.Encoders.Select(name => "$rows += ' A..... " + name + " fixture'"));
            var muxerRows = string.Join(Environment.NewLine, profile.Muxers.Select(name => "$rows += ' E " + name + " fixture'"));
            var tool = sourceEncoder.Replace("'", "''", StringComparison.Ordinal);
            var encoders = string.Join(", ", profile.Encoders.Select(name => "'" + name + "'"));
            var script = $$"""
                #!/usr/bin/env -S pwsh -NoProfile -NonInteractive -File
                # {{label}}
                $ErrorActionPreference = 'Stop'
                # PowerShell's script argument binder splits native options such as -c:a.
                $invocation = [Environment]::GetCommandLineArgs()
                $startAt = [Array]::IndexOf($invocation, '-File') + 2
                $arguments = $invocation[$startAt..($invocation.Length - 1)]
                $rows = @()
                if ($arguments -contains '-encoders') {
                    {{encoderRows}}
                    $rows
                    exit 0
                }
                if ($arguments -contains '-muxers') {
                    {{muxerRows}}
                    $rows
                    exit 0
                }
                $format = [Array]::IndexOf($arguments, '-c:a')
                if ($format -ge 0 -and $arguments[($format + 1)] -notin @('copy', {{encoders}})) { exit 97 }
                $start = [Diagnostics.ProcessStartInfo]::new('{{tool}}')
                $start.UseShellExecute = $false
                foreach ($argument in $arguments) { $start.ArgumentList.Add($argument) }
                $process = [Diagnostics.Process]::Start($start)
                try {
                    $process.WaitForExit()
                    exit $process.ExitCode
                } finally { $process.Dispose() }
                """;
            File.WriteAllText(path, script + Environment.NewLine);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, File.GetUnixFileMode(sourceEncoder));
        }

        internal async Task ProveActualCopyAsync(FfmpegMediaFileWorker worker, MediaRuntime runtime, CancellationToken token)
        {
            var source = Path.Combine(root.FullName, "source.mp3");
            var staged = Path.Combine(root.FullName, "verified.part");
            var generated = await MediaToolProcess.RunAsync(sourceEncoder,
                ["-nostdin", "-v", "error", "-f", "lavfi", "-i", "sine=frequency=440:duration=0.3",
                    "-c:a", "libmp3lame", source],
                (stream, inner) => MediaToolProcess.ReadTextAsync(stream, 32768, inner), token);
            Assert.True(generated.ExitCode == 0, generated.Diagnostic);
            var original = Digest(source);
            var progress = new Progress<MediaWorkerProgress>();
            var opened = Assert.IsType<Outcome<IMediaWriteSession>.Success>(await worker.OpenWriteSessionAsync(runtime, token));
            var request = new MediaWorkerRequest(source, 0, staged, new("mp3", true, null, null, null),
                new(null, null, null, null, null));
            await using (var writer = opened.Value)
            {
                var written = await writer.WriteAsync(request, progress, token);
                Assert.True(written is Outcome<MediaWorkerWriteResult>.Success, written.ToString());
            }
            var sourceAudio = Assert.IsType<Outcome<string>.Success>(await worker.ReadAudioDigestAsync(runtime, source, 0, false, token));
            var stagedAudio = Assert.IsType<Outcome<string>.Success>(await worker.ReadAudioDigestAsync(runtime, staged, 0, false, token));
            Assert.Equal(sourceAudio.Value, stagedAudio.Value);
            Assert.Equal(original, Digest(source));
        }

        internal static string[] AcquiredSources(List<FfmpegSetupObservation> steps) => [.. steps
            .Where(step => step.Step is FfmpegSetupStep.Download or FfmpegSetupStep.BundleRead)
            .Select(step => step.Step is FfmpegSetupStep.Download ? "download" : "bundle")];
    }
}
