using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using BeetsMan.MediaSetup;
using Nuke.Common;
using Nuke.Common.IO;
using Nuke.Common.Tools.DotNet;
using static Nuke.Common.Tools.DotNet.DotNetTasks;

namespace BeetsMan.BuildAutomation;

internal sealed partial class Build
{
    [Parameter("Output path for a Windows MSI", Name = "windows-msi")]
    private readonly string? windowsMsi = null;

    [Parameter("Three-part version for the Windows MSI", Name = "windows-msi-version")]
    private readonly string? windowsMsiVersion = null;

    [Parameter("Exact Windows FFmpeg provisioning manifest", Name = "ffmpeg-manifest")]
    private readonly string? ffmpegManifest = null;

    [Parameter("Approved SHA-256 of the FFmpeg provisioning manifest", Name = "ffmpeg-manifest-sha256")]
    private readonly string? ffmpegManifestSha256 = null;

    [Parameter("Approved FFmpeg archive for a bundled manifest", Name = "ffmpeg-bundle")]
    private readonly string? ffmpegBundle = null;

    [Parameter("Absolute path of the reviewed wix.exe", Name = "wix-tool")]
    private readonly string? wixTool = null;

    [Parameter("Exact first token reported by wix --version", Name = "wix-version")]
    private readonly string? wixVersion = null;

    [Parameter("Approved SHA-256 of the WiX executable", Name = "wix-tool-sha256")]
    private readonly string? wixToolSha256 = null;

    private AbsolutePath MediaSetupProject => RootDirectory / "src" / "BeetsMan.MediaSetup.Cli" / "BeetsMan.MediaSetup.Cli.csproj";

    /// <summary>Compiles the Windows setup helper on the build host for later no-build publication.</summary>
    private Target CompileWindowsSetup => target => target.Executes(() =>
        DotNetBuild(command => command.SetProjectFile(MediaSetupProject).SetConfiguration("Release").SetRuntime("win-x64")
            .SetSelfContained(true).SetArtifactsPath(Required(windowsArtifacts, "--windows-artifacts")).SetProperty("DebugType", "none")));

    /// <summary>Packages the precompiled Windows desktop and verified FFmpeg setup inputs as a per-user WiX MSI.</summary>
    private Target PublishWindowsInstaller => target => target.Executes(async () =>
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows MSI publication runs on the Windows SDK and WiX host.");

        var desktop = Path.GetFullPath(Required(windowsPublish, "--windows-publish"));
        var output = Path.GetFullPath(Required(windowsMsi, "--windows-msi"));
        var version = InstallerVersion(Required(windowsMsiVersion, "--windows-msi-version"));
        var tool = Required(wixTool, "--wix-tool");
        if (!Path.IsPathFullyQualified(tool))
            throw new InvalidOperationException("--wix-tool must be an absolute executable path.");
        var toolExpectedHash = Required(wixToolSha256, "--wix-tool-sha256");
        var expectedVersion = Required(wixVersion, "--wix-version");
        var observedToolHash = ReadSha256(tool);
        if (!string.Equals(observedToolHash, toolExpectedHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The staged WiX executable does not match --wix-tool-sha256.");
        if (!string.Equals(await ReadWixVersionAsync(tool).ConfigureAwait(false), expectedVersion, StringComparison.Ordinal))
            throw new InvalidDataException("The WiX executable version does not match --wix-version.");

        using var stage = new InstallerStagingDirectory(Path.GetDirectoryName(output)!);
        var setup = Directory.CreateDirectory(Path.Combine(stage.Path, "setup")).FullName;
        var manifestDigest = Required(ffmpegManifestSha256, "--ffmpeg-manifest-sha256");
        var manifest = await WindowsInstallerProvisioningInputs.StageAsync(Required(ffmpegManifest, "--ffmpeg-manifest"),
            manifestDigest, ffmpegBundle, setup, CancellationToken.None).ConfigureAwait(false);
        var standaloneSetup = Directory.CreateDirectory(Path.Combine(stage.Path, "publish")).FullName;
        PublishWindowsSetup(standaloneSetup);
        var executable = Path.Combine(setup, FfmpegInstallLayout.SetupExecutableName);
        File.Copy(Path.Combine(standaloneSetup, FfmpegInstallLayout.SetupExecutableName), executable);

        var inputAuthoring = Path.Combine(stage.Path, "PackageInputs.wxs");
        var installedInputs = WindowsInstallerAuthoring.Generate(desktop, setup, inputAuthoring);
        var stagedMsi = Path.Combine(stage.Path, "BeetsMan.msi");
        var authoring = RootDirectory / "build" / "windows-installer" / "BeetsMan.wxs";
        RunDesktopTool(tool, "build", "-arch", "x64", "-d", $"ProductVersion={version}",
            "-d", $"ManifestSha256={manifestDigest}", "-o", stagedMsi, authoring, inputAuthoring);

        VerifyCompoundInstaller(stagedMsi);
        WindowsInstallerAuthoring.VerifyInputs(installedInputs);
        if (!string.Equals(ReadSha256(tool), observedToolHash, StringComparison.Ordinal))
            throw new InvalidDataException("The WiX tool changed during MSI construction.");
        var packageHash = ReadSha256(stagedMsi);
        var evidence = new
        {
            Version = version.ToString(3), InstallerSha256 = packageHash, WixVersion = expectedVersion, WixToolSha256 = observedToolHash,
            ManifestSha256 = manifestDigest.ToUpperInvariant(), ArchiveSha256 = manifest.Contents.ArchiveSha256, manifest.Contents.Distribution,
            manifest.Contents.IsBundled, InputFiles = installedInputs.Select(input => new { input.Path, input.Sha256 }),
            ActionId = "ProvisionFfmpeg", Arguments = new[] { FfmpegInstallLayout.InstallOperation, manifestDigest }
        };
        var stagedReceipt = Path.Combine(stage.Path, "receipt.json");
        await File.WriteAllTextAsync(stagedReceipt, JsonSerializer.Serialize(evidence, new JsonSerializerOptions { WriteIndented = true }))
            .ConfigureAwait(false);
        File.Move(stagedMsi, output, overwrite: true);
        File.Move(stagedReceipt, output + ".json", overwrite: true);
        Serilog.Log.Information("Published Windows MSI {Msi} with SHA-256 {Sha256}", output, packageHash);
    });

    private void PublishWindowsSetup(string output)
    {
        var compiled = Required(windowsArtifacts, "--windows-artifacts");
        DotNetRestore(command => command.SetProjectFile(MediaSetupProject).SetRuntime("win-x64")
            .SetProperty("Configuration", "Release").SetProperty("SelfContained", true)
            .SetProperty("ArtifactsPath", compiled).SetProperty("PublishReadyToRun", true));
        DotNetPublish(command => command.SetProject(MediaSetupProject).SetConfiguration("Release").SetRuntime("win-x64")
            .SetSelfContained(true).SetArtifactsPath(compiled).SetOutput(output).EnableNoBuild()
            .SetProperty("PublishReadyToRun", true).SetProperty("PublishSingleFile", true)
            .SetProperty("IncludeNativeLibrariesForSelfExtract", true).SetProperty("DebugType", "none"));
    }

    private static string Required(string? value, string option) =>
        string.IsNullOrWhiteSpace(value) ? throw new InvalidOperationException($"Specify {option}.") : value;

    private static Version InstallerVersion(string version) =>
        Version.TryParse(version, out var value) && value is { Major: <= 255, Minor: <= 255, Build: >= 0 and <= 65535, Revision: -1 }
            ? value : throw new InvalidOperationException("Supply a three-part Windows MSI version with Major.Minor.Build in range.");

    private static async Task<string> ReadWixVersionAsync(string tool)
    {
        var start = new ProcessStartInfo(tool) { UseShellExecute = false, RedirectStandardOutput = true };
        start.ArgumentList.Add("--version");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the approved WiX executable.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            var output = await process.StandardOutput.ReadToEndAsync(deadline.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            return process.ExitCode == 0 ? output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty
                : throw new InvalidOperationException("Could not verify the approved WiX executable.");
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
    }

    private static string ReadSha256(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    private static void VerifyCompoundInstaller(string path)
    {
        using var stream = File.OpenRead(path);
        Span<byte> signature = stackalloc byte[8];
        stream.ReadExactly(signature);
        if (!signature.SequenceEqual(new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }))
            throw new InvalidDataException("The produced file is not a compound installer package.");
    }

    private sealed class InstallerStagingDirectory : IDisposable
    {
        private readonly DirectoryInfo directory;

        internal InstallerStagingDirectory(string destination)
        {
            Directory.CreateDirectory(destination);
            directory = Directory.CreateDirectory(System.IO.Path.Combine(destination, ".beetsman-msi-" + Guid.NewGuid().ToString("N")));
        }

        internal string Path => directory.FullName;

        public void Dispose() => directory.Delete(recursive: true);
    }
}
