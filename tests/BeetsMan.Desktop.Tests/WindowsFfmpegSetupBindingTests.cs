using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using BeetsMan.BuildAutomation;
using BeetsMan.MediaSetup;
using Xunit;
using SetupAssertions = BeetsMan.Desktop.Tests.WindowsFfmpegSetupAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Exercises the real setup dispatch, manifest, archive, disk and discovery boundaries using controlled process and transport inputs.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-wix-ffmpeg, TR-MEDIAWORKFLOW-ARCH-001#ac-contract, TEST-MEDIAWORKFLOW-001#ac-mock-then-bind.</remarks>
public sealed class WindowsFfmpegSetupBindingTests
{
    private static readonly XNamespace WixSchema = "http://wixtoolset.org/schemas/v4/wxs";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WixReusesOrProvisionsFfmpeg(bool hosted)
    {
        using var fixture = new Fixture();
        var manifest = fixture.SeedManifest(hosted);
        var provisioned = await fixture.DispatchAsync(manifest);
        Assert.False(provisioned.Reused);
        Assert.Null(provisioned.ErrorCode);
        Assert.Equal(fixture.Managed, provisioned.Runtime!.ExecutablePath);
        Assert.Equal(Digest(Fixture.ManagedContents), provisioned.Runtime.Sha256);
        Assert.Equal(Fixture.ManagedContents, File.ReadAllBytes(fixture.Managed));
        Assert.Equal(fixture.ManagedProbe, provisioned.Runtime.Files.ProbeExecutablePath);
        Assert.Equal(Digest(Fixture.ProbeContents), provisioned.Runtime.Files.ProbeSha256);
        Assert.Equal(Fixture.ProbeContents, File.ReadAllBytes(fixture.ManagedProbe));
        Assert.Equal(new[] { "flac", "aac", "mp3" }, provisioned.Runtime.Capabilities.Encoders);
        Assert.Equal(new[] { "flac", "mp4", "mp3" }, provisioned.Runtime.Capabilities.Containers);
        Assert.Empty(fixture.SetupProbe.Paths);
        Assert.Equal(new[] { fixture.Managed }, fixture.AppProbe.Paths);
        Assert.Equal(hosted ? new[] { Fixture.Hosted } : [], fixture.Download.Requests);
        VerifyLifecycle(fixture, provisioned, hosted, reuse: false);

        fixture.Steps.Clear();
        File.WriteAllText(fixture.External, "already-installed-ffmpeg");
        File.WriteAllBytes(fixture.ExternalProbe, Fixture.ProbeContents);
        var retainedExternal = await fixture.DispatchAsync(manifest);
        Assert.True(retainedExternal.Reused);
        Assert.Equal(fixture.External, retainedExternal.Runtime!.ExecutablePath);
        Assert.Equal("already-installed-ffmpeg", File.ReadAllText(fixture.External));
        Assert.Equal(fixture.ExternalProbe, retainedExternal.Runtime.Files.ProbeExecutablePath);
        Assert.Equal(Fixture.ProbeContents, File.ReadAllBytes(fixture.ExternalProbe));
        Assert.Equal(fixture.External, fixture.AppProbe.Paths[^1]);
        Assert.Equal(hosted ? 1 : 0, fixture.Download.Requests.Count);
        Assert.Equal("operator-music-library", File.ReadAllText(fixture.Settings));
        VerifyLifecycle(fixture, retainedExternal, hosted, reuse: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UsableExistingFfmpegAvoidsAllProvisioningEvenWithoutArchive(bool hosted)
    {
        using var fixture = new Fixture();
        var manifest = fixture.SeedManifest(hosted);
        File.Delete(fixture.Bundle);
        fixture.Download.Unavailable = true;
        File.WriteAllText(fixture.External, "already-installed-ffmpeg");
        File.WriteAllBytes(fixture.ExternalProbe, Fixture.ProbeContents);

        var result = await fixture.DispatchAsync(manifest);

        Assert.Equal(fixture.External, result.Runtime!.ExecutablePath);
        Assert.Equal(Digest(File.ReadAllBytes(fixture.External)), result.Runtime.Sha256);
        Assert.True(result.Reused);
        Assert.False(Directory.Exists(Path.GetDirectoryName(fixture.Managed)));
        Assert.Empty(fixture.Download.Requests);
    }

    [Theory]
    [InlineData("other-action", "setup-action-denied")]
    [InlineData("wrong-manifest", "ffmpeg-manifest-invalid")]
    [InlineData("missing-bundle", "bundle-unavailable")]
    [InlineData("wrong-archive", "payload-checksum-mismatch")]
    [InlineData("wrong-member", "payload-member-mismatch")]
    [InlineData("unavailable-download", "download-unavailable")]
    [InlineData("unowned-destination", "ffmpeg-destination-not-owned")]
    public async Task WrongInputsDoNotInstallOrAdvertiseRuntime(string fault, string diagnostic)
    {
        using var fixture = new Fixture();
        var manifest = fixture.SeedManifest(hosted: fault == "unavailable-download", wrongMemberDigest: fault == "wrong-member");
        var arguments = new[] { "install", manifest };
        switch (fault)
        {
            case "other-action": arguments[0] = "repair"; break;
            case "wrong-manifest": arguments[1] = new string('0', 64); break;
            case "missing-bundle": File.Delete(fixture.Bundle); break;
            case "wrong-archive": File.AppendAllText(fixture.Bundle, "changed"); break;
            case "unavailable-download": fixture.Download.Unavailable = true; break;
            case "unowned-destination": Directory.CreateDirectory(Path.GetDirectoryName(fixture.Managed)!); break;
        }

        var result = await fixture.Action.DispatchAsync(arguments, fixture.App, [fixture.External], [fixture.External], TestContext.Current.CancellationToken);
        Assert.Equal(diagnostic, result.ErrorCode);
        Assert.NotNull(result.Recovery);
        Assert.Null(result.Runtime);
        Assert.Empty(fixture.AppProbe.Paths);
        Assert.False(File.Exists(fixture.Managed));
        Assert.Equal(fault == "unavailable-download" ? 1 : 0, fixture.Download.Requests.Count);
    }

    [Theory]
    [InlineData("same-bytes-other-path")]
    [InlineData("disappeared-write")]
    [InlineData("unusable-installed-binary")]
    public async Task IndependentDesktopDiscoveryRejectsWrongOrIncompleteOutput(string fault)
    {
        using var fixture = new Fixture();
        var manifest = fixture.SeedManifest(false);
        string[] candidates = [];
        switch (fault)
        {
            case "same-bytes-other-path":
                File.WriteAllBytes(fixture.External, Fixture.ManagedContents);
                File.WriteAllBytes(fixture.ExternalProbe, Fixture.ProbeContents);
                candidates = [fixture.External];
                break;
            case "disappeared-write":
                fixture.AppProbe.OnProbe = File.Delete;
                break;
            case "unusable-installed-binary":
                fixture.AppProbe.Usable = false;
                break;
        }

        var result = await fixture.Action.DispatchAsync(["install", manifest], fixture.App, [], candidates, TestContext.Current.CancellationToken);

        Assert.Equal("compatible-encoder-discovery-failed", result.ErrorCode);
        Assert.Equal(new[] { fault == "same-bytes-other-path" ? fixture.External : fixture.Managed }, fixture.AppProbe.Paths);
        Assert.Null(result.Runtime);
        Assert.False(File.Exists(fixture.Managed));
        Assert.Equal("operator-music-library", File.ReadAllText(fixture.Settings));
    }

    [Fact]
    public async Task RepairFailureRetainsPreviousOwnedBytesAndCanBeRetried()
    {
        using var fixture = new Fixture();
        var manifest = fixture.SeedManifest(false);
        Assert.NotNull((await fixture.DispatchAsync(manifest)).Runtime);
        var previous = Encoding.UTF8.GetBytes("unusable-earlier-app-owned-ffmpeg");
        File.WriteAllBytes(fixture.Managed, previous);
        fixture.SetupProbe.OnProbe = _ => fixture.SetupProbe.Usable = false;
        fixture.AppProbe.Usable = false;

        var rejected = await fixture.DispatchAsync(manifest);
        Assert.Equal("compatible-encoder-discovery-failed", rejected.ErrorCode);
        Assert.Equal(previous, File.ReadAllBytes(fixture.Managed));

        fixture.AppProbe.Usable = true;
        var repaired = await fixture.DispatchAsync(manifest);
        Assert.False(repaired.Reused);
        Assert.Equal(fixture.Managed, repaired.Runtime!.ExecutablePath);
        Assert.Equal(Fixture.ManagedContents, File.ReadAllBytes(fixture.Managed));
    }

    [Fact]
    public void WixActionUsesAuthenticatedSetupFileAndNeverRunsForUninstall()
    {
        var package = ReadPackage();
        Assert.Equal("perUser", (string?)package.Attribute("Scope"));
        var setup = Assert.Single(package.Elements(WixSchema + "CustomAction"));
        Assert.Equal("BeetsManFfmpegSetup", (string?)setup.Attribute("FileRef"));
        Assert.Equal("install $(var.ManifestSha256)", (string?)setup.Attribute("ExeCommand"));
        Assert.Equal("deferred", (string?)setup.Attribute("Execute"));
        Assert.Equal("yes", (string?)setup.Attribute("Impersonate"));
        Assert.Equal("check", (string?)setup.Attribute("Return"));
        var scheduling = Assert.Single(package.Descendants(WixSchema + "Custom"));
        Assert.Equal((string?)setup.Attribute("Id"), (string?)scheduling.Attribute("Action"));
        Assert.Equal("InstallFiles", (string?)scheduling.Attribute("After"));
        Assert.Equal("NOT (REMOVE~=\"ALL\") AND (NOT Installed OR REINSTALL)", (string?)scheduling.Attribute("Condition"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NukeStagesOnlyTheAuthorizedManifestAndBundle(bool hosted)
    {
        using var fixture = new Fixture();
        var manifest = fixture.SeedManifest(hosted);
        var stage = Directory.CreateDirectory(Path.Combine(fixture.Root, "stage")).FullName;

        var verified = await WindowsInstallerProvisioningInputs.StageAsync(fixture.Manifest, manifest,
            hosted ? null : fixture.Bundle, stage, TestContext.Current.CancellationToken);

        var stagedManifest = Path.Combine(stage, FfmpegProvisioningManifest.FileName);
        Assert.Equal(manifest, Digest(File.ReadAllBytes(stagedManifest)));
        Assert.Equal(verified.Bytes.ToArray(), File.ReadAllBytes(stagedManifest));
        var stagedArchive = Path.Combine(stage, FfmpegProvisioningManifest.BundleName);
        Assert.Equal(!hosted, File.Exists(stagedArchive));
        if (!hosted)
            Assert.Equal(Digest(Fixture.Archive), Digest(File.ReadAllBytes(stagedArchive)));
        Assert.Empty(Directory.GetDirectories(stage));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NukeAuthoringUsesOnlyVerifiedFilesAndPreservesTheirIdentity(bool hosted)
    {
        using var fixture = new Fixture();
        var manifest = fixture.SeedManifest(hosted);
        var stage = Directory.CreateDirectory(Path.Combine(fixture.Root, "stage")).FullName;
        await WindowsInstallerProvisioningInputs.StageAsync(fixture.Manifest, manifest, hosted ? null : fixture.Bundle,
            stage, TestContext.Current.CancellationToken);
        var exe = Path.Combine(stage, FfmpegInstallLayout.SetupExecutableName);
        File.WriteAllText(exe, "staged-setup-executable");
        var desktop = Directory.CreateDirectory(Path.Combine(fixture.Root, "desktop")).FullName;
        File.WriteAllText(Path.Combine(desktop, "BeetsMan.Desktop.exe"), "staged-desktop");
        var subfolder = Directory.CreateDirectory(Path.Combine(desktop, "data")).FullName;
        File.WriteAllText(Path.Combine(subfolder, "first.txt"), "owned data");
        File.WriteAllText(Path.Combine(subfolder, "second.txt"), "separate owned data");
        var authoring = Path.Combine(fixture.Root, "PackageInputs.wxs");

        var inputs = WindowsInstallerAuthoring.Generate(desktop, stage, authoring);
        var generated = XDocument.Load(authoring);
        XNamespace schema = "http://wixtoolset.org/schemas/v4/wxs";
        var files = generated.Descendants(schema + "File").ToArray();
        Assert.Equal(hosted ? 5 : 6, inputs.Length);
        Assert.Equal(inputs.Length, files.Length);
        Assert.Contains(files, file => (string?)file.Attribute("Id") == "BeetsManFfmpegSetup" && (string?)file.Attribute("Source") == exe);
        Assert.Contains(inputs, input => input.Path == "setup/ffmpeg-manifest.json" && input.Sha256 == manifest);
        Assert.Equal(!hosted, inputs.Any(input => input.Path == "setup/ffmpeg-payload.zip" && input.Sha256 == Digest(Fixture.Archive)));
        var folder = generated.Descendants(schema + "RemoveFolder").ToArray();
        Assert.Equal(folder.Length, folder.Select(node => (string?)node.Attribute("Id")).Distinct(StringComparer.Ordinal).Count());
        Assert.All(generated.Descendants(schema + "Component"), component =>
            Assert.Equal("HKCU", (string?)Assert.Single(component.Elements(schema + "RegistryValue")).Attribute("Root")));
        WindowsInstallerAuthoring.VerifyInputs(inputs);
        File.AppendAllText(exe, "replacement");
        Assert.Contains("setup", Assert.Throws<InvalidDataException>(() => WindowsInstallerAuthoring.VerifyInputs(inputs)).Message,
            StringComparison.Ordinal);
        Directory.CreateDirectory(Path.Combine(desktop, "Setup"));
        Assert.Contains("managed tools directories",
            Assert.Throws<InvalidDataException>(() => WindowsInstallerAuthoring.Generate(desktop, stage, authoring)).Message,
            StringComparison.Ordinal);
    }

    private static void VerifyLifecycle(Fixture fixture, FfmpegSetupResult result, bool hosted, bool reuse)
    {
        var expectedExternal = new SetupAssertions.Binary(fixture.External, Digest(Encoding.UTF8.GetBytes("already-installed-ffmpeg")));
        var selected = reuse ? expectedExternal : new(fixture.Managed, Digest(Fixture.ManagedContents));
        SetupAssertions.Interaction probe = new(SetupAssertions.Step.SetupProbe, fixture.External);
        SetupAssertions.Interaction discovery = new(SetupAssertions.Step.AppDiscovery, selected.Path, selected.Sha256);
        var source = hosted ? Fixture.Hosted.AbsoluteUri : fixture.Bundle;
        SetupAssertions.Interaction[] interactions = reuse
            ? [probe, new(SetupAssertions.Step.Reuse, selected.Path, selected.Sha256), discovery]
            :
            [
                probe, new(hosted ? SetupAssertions.Step.Download : SetupAssertions.Step.BundleRead, source),
                new(SetupAssertions.Step.ValidatePayload, source, Digest(Fixture.Archive)),
                new(SetupAssertions.Step.InstallPayload, selected.Path, selected.Sha256), discovery
            ];
        var expected = new SetupAssertions.Observation("", "", SetupAssertions.State.Ready, reuse ? expectedExternal : null,
            Digest(Encoding.UTF8.GetBytes("operator-music-library")), new(selected, ["flac", "aac", "mp3"], ["flac", "mp4", "mp3"]),
            null, interactions);
        var runtime = Assert.IsType<DiscoveredFfmpeg>(result.Runtime);
        var observed = new SetupAssertions.Observation("", "", SetupAssertions.State.Ready,
            File.Exists(fixture.External) ? new(fixture.External, Digest(File.ReadAllBytes(fixture.External))) : null,
            Digest(File.ReadAllBytes(fixture.Settings)),
            new(new(runtime.ExecutablePath, runtime.Sha256), runtime.Capabilities.Encoders.ToArray(), runtime.Capabilities.Containers.ToArray()),
            null, fixture.Steps.Select(step => new SetupAssertions.Interaction(Enum.Parse<SetupAssertions.Step>(step.Step.ToString()),
                step.Subject, step.Sha256)).ToArray());
        SetupAssertions.VerifySetupEffects(expected, observed);
    }

    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static XElement ReadPackage()
    {
        using var resource = typeof(WindowsFfmpegSetupBindingTests).Assembly.GetManifestResourceStream("BeetsMan.Installer.Authoring");
        return Assert.Single(XDocument.Load(Assert.IsAssignableFrom<Stream>(resource)).Descendants(WixSchema + "Package"));
    }

    private static string[] AuthoredActionArguments(string manifest)
    {
        var action = Assert.Single(ReadPackage().Elements(WixSchema + "CustomAction"));
        var command = Assert.IsType<string>((string?)action.Attribute("ExeCommand"));
        return command.Replace("$(var.ManifestSha256)", manifest, StringComparison.Ordinal)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    private sealed class Fixture : IDisposable
    {
        internal static readonly byte[] ManagedContents = Encoding.UTF8.GetBytes("verified-app-owned-ffmpeg-binary");
        internal static readonly byte[] ProbeContents = Encoding.UTF8.GetBytes("verified-app-owned-ffprobe-binary");
        internal static readonly Uri Hosted = new("https://packages.example.invalid/ffmpeg.zip");
        internal static readonly byte[] Archive = CreateArchive();
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("beets-man-setup-tests-");
        internal string Root => root.FullName;
        internal string App => Path.Combine(Root, "app");
        internal string External => Path.Combine(Root, "ffmpeg.exe");
        internal string ExternalProbe => Path.Combine(Root, "ffprobe.exe");
        internal string Settings => Path.Combine(Root, "appsettings.json");
        internal string Setup => Path.Combine(App, "setup");
        internal string Managed => FfmpegInstallLayout.ManagedExecutable(App);
        internal string ManagedProbe => Path.Combine(Path.GetDirectoryName(Managed)!, "ffprobe.exe");
        internal string Bundle => Path.Combine(Setup, FfmpegProvisioningManifest.BundleName);
        internal string Manifest => Path.Combine(Setup, FfmpegProvisioningManifest.FileName);
        internal RecordingProbe SetupProbe { get; } = new();
        internal RecordingProbe AppProbe { get; } = new();
        internal RecordingDownload Download { get; } = new();
        internal List<FfmpegSetupObservation> Steps { get; } = [];
        internal FfmpegSetupAction Action => new(new(SetupProbe), new(AppProbe), Download, Steps.Add);

        internal Fixture()
        {
            Directory.CreateDirectory(Setup);
            File.WriteAllText(Settings, "operator-music-library");
        }

        internal string SeedManifest(bool hosted, bool wrongMemberDigest = false)
        {
            var manifest = JsonSerializer.SerializeToUtf8Bytes(new FfmpegProvisioningManifest(1, "test-distribution", "1.0",
                Archive.Length, Digest(Archive), hosted ? Hosted : null,
                [
                    new("vendor/bin/ffmpeg.exe", "ffmpeg.exe", ManagedContents.Length, wrongMemberDigest ? new string('0', 64) : Digest(ManagedContents)),
                    new("vendor/bin/ffprobe.exe", "ffprobe.exe", ProbeContents.Length, Digest(ProbeContents))
                ]),
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            File.WriteAllBytes(Manifest, manifest);
            if (!hosted)
                File.WriteAllBytes(Bundle, Archive);
            return Digest(manifest);
        }

        internal Task<FfmpegSetupResult> DispatchAsync(string manifest) =>
            Action.DispatchAsync(AuthoredActionArguments(manifest), App, [External], [External], TestContext.Current.CancellationToken);

        public void Dispose() => root.Delete(recursive: true);

        private static byte[] CreateArchive()
        {
            using var output = new MemoryStream();
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            {
                using (var encoder = zip.CreateEntry("vendor/bin/ffmpeg.exe").Open())
                    encoder.Write(ManagedContents);
                using var probe = zip.CreateEntry("vendor/bin/ffprobe.exe").Open();
                probe.Write(ProbeContents);
            }
            return output.ToArray();
        }
    }

    private sealed class RecordingProbe : IFfmpegCapabilityProbe, IFfprobeIdentityProbe
    {
        internal List<string> Paths { get; } = [];
        internal bool Usable { get; set; } = true;
        internal Action<string>? OnProbe { get; set; }

        public Task<bool> IsFfprobeAsync(string executablePath, CancellationToken token) =>
            Task.FromResult(File.ReadAllBytes(executablePath).AsSpan().SequenceEqual(Fixture.ProbeContents));

        public Task<FfmpegCapabilityReport?> ProbeAsync(string executablePath, CancellationToken token)
        {
            Paths.Add(executablePath);
            Assert.True(File.Exists(executablePath));
            OnProbe?.Invoke(executablePath);
            return Task.FromResult<FfmpegCapabilityReport?>(Usable ? new("test-version", ["flac", "aac", "mp3"], ["flac", "mp4", "mp3"]) : null);
        }
    }

    private sealed class RecordingDownload : IFfmpegArchiveDownload
    {
        internal List<Uri> Requests { get; } = [];
        internal bool Unavailable { get; set; }

        public Task<Stream> OpenAsync(Uri uri, CancellationToken token)
        {
            Requests.Add(uri);
            if (Unavailable)
                throw new FfmpegSetupFailure("download-unavailable", "select-vetted-offline-bundle");
            Assert.Equal(Fixture.Hosted, uri);
            return Task.FromResult<Stream>(new MemoryStream(Fixture.Archive, writable: false));
        }
    }
}
