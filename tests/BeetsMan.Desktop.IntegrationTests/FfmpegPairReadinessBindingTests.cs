using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeetsMan.Desktop.Adapters.MediaJobs;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaJobs;
using BeetsMan.MediaSetup;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using PairAssertions = BeetsMan.Testing.FfmpegPairReadinessAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Checks pair readiness against actual encoder/probe subprocesses and setup-owned files.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-runtime-capabilities, ac-wix-ffmpeg, TR-MEDIAWORKFLOW-ARCH-001#ac-contract and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind.</remarks>
[Trait("Category", "NativeDesktop")]
public sealed partial class FfmpegPairReadinessBindingTests
{
    /// <summary>Rejects a bad earlier probe and confirms the fallback identity without changing its bytes.</summary>
    [Theory]
    [InlineData("absent")]
    [InlineData("wrong-tool")]
    [InlineData("unlaunchable")]
    [InlineData("changed")]
    public async Task DesktopSelectsFirstCompleteUsablePair(string fault)
    {
        using var fixture = new Fixture();
        var windowsNames = OperatingSystem.IsWindows();
        var first = fixture.CopyPair("first", windowsNames);
        var retained = fixture.CopyPair("fallback", windowsNames);
        switch (fault)
        {
            case "absent": File.Delete(first.Probe); break;
            case "wrong-tool": File.Copy(first.Encoder, first.Probe, overwrite: true); break;
            case "unlaunchable": File.Delete(first.Probe); File.WriteAllText(first.Probe, "No executable."); break;
        }

        var probe = new RecordedIdentity
        {
            AfterIdentification = path =>
            {
                if (string.Equals(fault, "changed", StringComparison.Ordinal) && string.Equals(path, first.Probe, StringComparison.Ordinal))
                    File.AppendAllText(path, "Changed during probe.");
            }
        };
        var worker = new FfmpegMediaFileWorker(new(new FfmpegProcessProbe(), probe), [first.Encoder, retained.Encoder], NullLogger.Instance);
        var result = Assert.IsType<Outcome<MediaRuntime>.Success>(
            await worker.InspectRuntimeAsync(TestContext.Current.CancellationToken));
        var runtime = result.Value;
        Assert.Contains(runtime.Encodings, choice => string.Equals(choice.Encoder, "flac", StringComparison.Ordinal));
        var selected = new PairAssertions.Pair(runtime.Executable, runtime.Sha256, runtime.ProbeExecutable, runtime.ProbeSha256);
        PairAssertions.Verify(retained, retained, null, false, 0, new(selected, retained, ReadPair(retained.Encoder, retained.Probe), null, false, 0));
        var expectedCalls = new (string, bool)[] { (retained.Probe, true) };
        if (!string.Equals(fault, "absent", StringComparison.Ordinal))
            expectedCalls = [(first.Probe, string.Equals(fault, "changed", StringComparison.Ordinal)), .. expectedCalls];
        Assert.Equal(expectedCalls, probe.Calls);
    }

    /// <summary>Reuses the exact existing pair even when the earlier candidate and archive are unavailable.</summary>
    [Fact]
    public async Task SetupReusesTheFirstCompleteInstalledPairWithoutAcquiringPayload()
    {
        using var fixture = new Fixture();
        var invalid = fixture.CopyPair("invalid", windowsNames: true);
        File.Copy(invalid.Encoder, invalid.Probe, overwrite: true);
        var external = fixture.CopyPair("existing", windowsNames: true);
        var manifest = fixture.SeedManifest(hosted: true, completeManifest: true, completeArchive: true);
        var result = await fixture.DispatchAsync(manifest, [invalid.Encoder, external.Encoder]);
        PairAssertions.Verify(external, external, null, true, 0, fixture.Observe(result, external, external.Encoder, external.Probe));
        Assert.Empty(fixture.Downloads.Requests);
        Assert.False(Directory.Exists(Path.GetDirectoryName(fixture.Managed)));
        Assert.Equal([(invalid.Probe, false), (external.Probe, true)], fixture.SetupIdentity.Calls);
        Assert.Equal(fixture.SetupIdentity.Calls, fixture.AppIdentity.Calls);
    }

    /// <summary>Rejects an incomplete manifest or incomplete archive in either setup acquisition route.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task SetupRejectsSingleMemberPayloads(bool hosted, bool listsBoth)
    {
        using var fixture = new Fixture();
        var manifest = fixture.SeedManifest(hosted, completeManifest: listsBoth, completeArchive: false);
        var result = await fixture.DispatchAsync(manifest, []);
        PairAssertions.Verify(null, null, listsBoth ? "payload-member-mismatch" : "ffmpeg-manifest-invalid", false,
            listsBoth ? 1 : 0, fixture.Observe(result, null, fixture.Managed, fixture.ManagedProbe));
        Assert.Equal(hosted && listsBoth ? new[] { Fixture.ApprovedDownload } : [], fixture.Downloads.Requests);
        Assert.False(Directory.Exists(Path.GetDirectoryName(fixture.Managed)));
        Assert.Empty(fixture.AppIdentity.Calls);
        Assert.NotNull(result.Recovery);

        // A hosted archive is admitted at setup. The packaging build checks its manifest without contacting the URL.
        if (!hosted || !listsBoth)
        {
            var stagingFailure = await Assert.ThrowsAsync<FfmpegSetupFailure>(() => fixture.StagePackageInputsAsync(manifest, hosted));
            Assert.Equal(result.ErrorCode, stagingFailure.Code);
        }
    }

    /// <summary>Publishes and independently rediscovers both vetted members through bundled and hosted setup.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SetupPublishesAndConfirmsTheExactPair(bool hosted)
    {
        using var fixture = new Fixture();
        var manifest = fixture.SeedManifest(hosted, completeManifest: true, completeArchive: true);
        var result = await fixture.DispatchAsync(manifest, []);
        PairAssertions.Verify(fixture.ExpectedManaged, null, null, false, 1, fixture.Observe(result, null, fixture.Managed, fixture.ManagedProbe));
        Assert.Equal(hosted ? new[] { Fixture.ApprovedDownload } : [], fixture.Downloads.Requests);
        Assert.Equal([(fixture.ManagedProbe, true)], fixture.AppIdentity.Calls);
        Assert.DoesNotContain(fixture.Steps, step => step.Step is FfmpegSetupStep.Reuse);

        fixture.Steps.Clear();
        fixture.Downloads.Requests.Clear();
        fixture.AppIdentity.Calls.Clear();
        var repair = await fixture.DispatchAsync(manifest, []);
        PairAssertions.Verify(fixture.ExpectedManaged, fixture.ExpectedManaged, null, true, 0,
            fixture.Observe(repair, fixture.ExpectedManaged, fixture.Managed, fixture.ManagedProbe));
        Assert.Empty(fixture.Downloads.Requests);
        Assert.Equal([(fixture.ManagedProbe, true)], fixture.AppIdentity.Calls);
    }

    /// <summary>Rolls back a changed yet launchable installed probe and allows retry from the original pair.</summary>
    /// <remarks>2026-12-28: Wait for the test-owned executable to become writable before seeding the prior pair for TEST-MEDIAWORKFLOW-001#ac-mock-then-bind.</remarks>
    [Fact]
    public async Task PostPublicationProbeMismatchRestoresBothPreviousFilesAndCanBeRetried()
    {
        using var fixture = new Fixture();
        var manifest = fixture.SeedManifest(hosted: false, completeManifest: true, completeArchive: true);
        Assert.NotNull((await fixture.DispatchAsync(manifest, [])).Runtime);

        var token = TestContext.Current.CancellationToken;
        await WritePriorFixtureAsync(fixture.Managed, FileMode.Append, "Earlier owned encoder.", token);
        await WritePriorFixtureAsync(fixture.ManagedProbe, FileMode.Create, "Earlier unusable owned probe.", token);
        var retained = Assert.IsType<PairAssertions.Pair>(ReadPair(fixture.Managed, fixture.ManagedProbe));
        fixture.Steps.Clear();
        fixture.AppIdentity.Calls.Clear();
        fixture.AfterInstall = () => File.AppendAllText(fixture.ManagedProbe, "Different after installation.");
        var rejected = await fixture.DispatchAsync(manifest, []);

        PairAssertions.Verify(null, retained, "compatible-encoder-discovery-failed", false, 1,
            fixture.Observe(rejected, retained, fixture.Managed, fixture.ManagedProbe));
        Assert.Equal([(fixture.ManagedProbe, true)], fixture.AppIdentity.Calls);
        Assert.NotNull(rejected.Recovery);
        Assert.False(Directory.Exists(Path.GetDirectoryName(fixture.Managed) + ".previous"));

        fixture.AfterInstall = null;
        fixture.Steps.Clear();
        var retried = await fixture.DispatchAsync(manifest, []);
        PairAssertions.Verify(fixture.ExpectedManaged, retained, null, false, 1,
            fixture.Observe(retried, retained, fixture.Managed, fixture.ManagedProbe));
    }

    /// <summary>Writes the prior-pair fixture after any transient Windows lock on its freshly probed file clears.</summary>
    /// <remarks>2026-12-28: Retry only a denied open and write the original fixture bytes once for TEST-MEDIAWORKFLOW-001#ac-mock-then-bind.</remarks>
    private static async Task WritePriorFixtureAsync(string path, FileMode mode, string text, CancellationToken token)
    {
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        FileStream file;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                file = File.Open(path, mode, FileAccess.Write, FileShare.Read);
                break;
            }
            catch (IOException error) when (OperatingSystem.IsWindows() &&
                (error.HResult & 0xffff) is 32 or 33 && elapsed.Elapsed < TimeSpan.FromSeconds(15))
            {
                await Task.Delay(100, token).ConfigureAwait(false);
            }
        }
        await using (file)
            await file.WriteAsync(Encoding.UTF8.GetBytes(text), token).ConfigureAwait(false);
    }

    private static PairAssertions.Pair? ReadPair(string encoder, string probe) =>
        File.Exists(encoder) && File.Exists(probe) ? new(encoder, Digest(encoder), probe, Digest(probe)) : null;

    private static string Digest(string path)
    {
        using var source = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(source));
    }

    private sealed class RecordedIdentity : IFfprobeIdentityProbe
    {
        private readonly FfmpegProcessProbe real = new();
        internal List<(string Path, bool Identified)> Calls { get; } = [];
        internal Action<string>? AfterIdentification { get; init; }

        public async Task<bool> IsFfprobeAsync(string executablePath, CancellationToken token)
        {
            var identified = await real.IsFfprobeAsync(executablePath, token).ConfigureAwait(false);
            Calls.Add((executablePath, identified));
            AfterIdentification?.Invoke(executablePath);
            return identified;
        }
    }

    private sealed partial class Fixture : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("beets-ffmpeg-pair-");
        private readonly string sourceEncoder = FindTool("ffmpeg");
        private readonly string sourceProbe = FindTool("ffprobe");
        internal static readonly Uri ApprovedDownload = new("https://packages.example.invalid/task4-ffmpeg.zip");

        private string Setup => Path.Combine(root.FullName, FfmpegInstallLayout.SetupDirectoryName);
        internal string Managed => FfmpegInstallLayout.ManagedExecutable(root.FullName);
        internal string ManagedProbe => Path.Combine(Path.GetDirectoryName(Managed)!, "ffprobe.exe");
        internal PairAssertions.Pair ExpectedManaged => new(Managed, Digest(sourceEncoder), ManagedProbe, Digest(sourceProbe));
        internal RecordingDownload Downloads { get; } = new();
        internal RecordedIdentity SetupIdentity { get; } = new();
        internal RecordedIdentity AppIdentity { get; } = new();
        internal List<FfmpegSetupObservation> Steps { get; } = [];
        internal Action? AfterInstall { get; set; }

        internal PairAssertions.Pair CopyPair(string directory, bool windowsNames = false)
        {
            var location = Directory.CreateDirectory(Path.Combine(root.FullName, directory)).FullName;
            var encoder = Path.Combine(location, windowsNames ? "ffmpeg.exe" : "ffmpeg");
            var probe = Path.Combine(location, windowsNames ? "ffprobe.exe" : "ffprobe");
            File.Copy(sourceEncoder, encoder);
            File.Copy(sourceProbe, probe);
            return Assert.IsType<PairAssertions.Pair>(ReadPair(encoder, probe));
        }

        internal string SeedManifest(bool hosted, bool completeManifest, bool completeArchive, string? candidateEncoder = null,
            string? candidateProbe = null)
        {
            var encoder = candidateEncoder ?? sourceEncoder;
            var probe = candidateProbe ?? sourceProbe;
            Directory.CreateDirectory(Setup);
            using var output = new MemoryStream();
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            {
                zip.CreateEntryFromFile(encoder, "reviewed/bin/ffmpeg.exe");
                if (completeArchive)
                    zip.CreateEntryFromFile(probe, "reviewed/bin/ffprobe.exe");
            }

            var bytes = output.ToArray();
            Downloads.Payload = bytes;
            if (!hosted)
                File.WriteAllBytes(Path.Combine(Setup, FfmpegProvisioningManifest.BundleName), bytes);
            List<FfmpegPayloadMember> members = [Member(encoder, "ffmpeg.exe")];
            if (completeManifest)
                members.Add(Member(probe, "ffprobe.exe"));
            var manifest = JsonSerializer.SerializeToUtf8Bytes(new FfmpegProvisioningManifest(1, "reviewed-pair", "1",
                bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), hosted ? ApprovedDownload : null, members),
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            File.WriteAllBytes(Path.Combine(Setup, FfmpegProvisioningManifest.FileName), manifest);
            return Convert.ToHexString(SHA256.HashData(manifest));
        }

        internal Task<FfmpegSetupResult> DispatchAsync(string manifest, string[] external, IFfmpegCapabilityProbe? capability = null)
        {
            var process = capability ?? new FfmpegProcessProbe();
            var action = new FfmpegSetupAction(new(process, SetupIdentity),
                new(process, AppIdentity), Downloads, observation =>
                {
                    Steps.Add(observation);
                    if (observation.Step is not FfmpegSetupStep.InstallPayload)
                        return;
                    // The Windows package uses .exe files. Give the test's native ELF binaries execute permissions on Omarchy.
                    if (!OperatingSystem.IsWindows())
                    {
                        File.SetUnixFileMode(Managed, File.GetUnixFileMode(sourceEncoder));
                        File.SetUnixFileMode(ManagedProbe, File.GetUnixFileMode(sourceProbe));
                    }
                    AfterInstall?.Invoke();
                });
            return action.DispatchAsync(["install", manifest], root.FullName, external, external, TestContext.Current.CancellationToken);
        }

        internal Task<VerifiedFfmpegManifest> StagePackageInputsAsync(string manifest, bool hosted)
        {
            var stage = Directory.CreateDirectory(Path.Combine(root.FullName, "package")).FullName;
            return WindowsInstallerProvisioningInputs.StageAsync(Path.Combine(Setup, FfmpegProvisioningManifest.FileName), manifest,
                hosted ? null : Path.Combine(Setup, FfmpegProvisioningManifest.BundleName), stage, TestContext.Current.CancellationToken);
        }

        internal PairAssertions.Observation Observe(FfmpegSetupResult result, PairAssertions.Pair? before, string encoder, string probe)
        {
            var selected = result.Runtime?.Files is { } pair
                ? new PairAssertions.Pair(pair.ExecutablePath, pair.Sha256, pair.ProbeExecutablePath, pair.ProbeSha256) : null;
            return new(selected, before, ReadPair(encoder, probe), result.ErrorCode, result.Reused,
                Steps.Count(step => step.Step is FfmpegSetupStep.Download or FfmpegSetupStep.BundleRead));
        }

        public void Dispose() => root.Delete(recursive: true);

        private static FfmpegPayloadMember Member(string source, string name) =>
            new("reviewed/bin/" + name, name, new FileInfo(source).Length, Digest(source));

        private static string FindTool(string name)
        {
            var executable = OperatingSystem.IsWindows() ? name + ".exe" : name;
            return (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Where(Path.IsPathFullyQualified).Select(directory => Path.Combine(directory, executable)).First(File.Exists);
        }
    }

    private sealed class RecordingDownload : IFfmpegArchiveDownload
    {
        internal List<Uri> Requests { get; } = [];
        internal byte[] Payload { get; set; } = [];

        public Task<Stream> OpenAsync(Uri uri, CancellationToken token)
        {
            Requests.Add(uri);
            return Task.FromResult<Stream>(new MemoryStream(Payload, writable: false));
        }
    }
}
