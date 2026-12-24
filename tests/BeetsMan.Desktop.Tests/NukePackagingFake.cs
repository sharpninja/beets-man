using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static BeetsMan.Desktop.Tests.NukePackagingAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Independent Task 4 fake ports for the build tools, staged bytes and package inspectors.</summary>
/// <remarks>2026-12-12: Uses an in-memory observation format for package contents and headers. No native MSI or AppImage is
/// built, no publish target is executed, and no dependency or archive is downloaded.</remarks>
internal sealed class NukePackagingFake(PackagingHost executionHost)
{
    internal const string ProjectPath = "src/BeetsMan.Desktop/BeetsMan.Desktop.csproj";
    internal const string AppFile = "BeetsMan.Desktop";
    internal const string SetupFile = "install/ffmpeg-setup.exe";
    internal const string PinFile = "install/ffmpeg-pin.txt";
    internal const string PayloadFile = "install/ffmpeg.zip";
    internal const string MsiPath = "out/windows/BeetsMan.msi";
    internal const string LinuxPath = "out/linux/BeetsMan.Desktop";
    internal const string AppImagePath = "out/linux/BeetsMan-x86_64.AppImage";

    internal enum Fault
    {
        None, UntrustedSetup, UntrustedPin, UntrustedBundle, MissingSetup, SkipWix, DropSetupBytes, SubstituteSetupBytes,
        DropInstallerRow, ChangeSetupAction, UseWrongSetupSource, FrameworkDependent, DisableReadyToRun, WrongRid,
        MissingRuntime, MissingRuntimeHost, MissingNativeHeader, WrongAppHost, NonExecutable, WrongAppRun
    }

    private sealed record Artifact(string Path, bool IsExecutable, byte[] Bytes);
    internal sealed record PublishedInstaller(string Path, ReadOnlyMemory<byte> Bytes);
    private sealed record EffectivePublish(string Project, string[] Arguments);
    private sealed record InstallInspection(string Signature, InstallTable Table);
    private readonly List<Effect> effects = [];
    private readonly Dictionary<string, Artifact> output = new(StringComparer.Ordinal);

    internal Observation RunWindows(Source channel, Fault fault) =>
        RunWindows(channel, fault, StageInputs(channel, fault), TrustedInputs(channel));

    /// <summary>Uses the same WiX build route with the externally reviewed input and trust records for a joined scenario.</summary>
    internal Observation RunWindows(Source channel, Fault fault, IReadOnlyDictionary<string, byte[]> staged, IEnumerable<FileDigest> trusted)
    {
        effects.Add(new(Step.NukeTarget, executionHost, "Windows MSI"));
        if (executionHost != PackagingHost.Windows)
            return new(effects.ToArray(), "windows-packaging-host-required", null, null, null);

        foreach (var pin in trusted)
        {
            effects.Add(new(Step.ReadInput, executionHost, pin.Path));
            if (!staged.TryGetValue(pin.Path, out var bytes))
                return new(effects.ToArray(), "required-setup-input-missing", null, null, null);

            var sha = Digest(bytes);
            effects.Add(new(Step.VerifyInput, executionHost, pin.Path, sha));
            if (sha != pin.Sha256)
                return new(effects.ToArray(), "setup-input-digest-mismatch", null, null, null);
        }

        if (fault is not Fault.SkipWix)
        {
            effects.Add(new(Step.RunWix, executionHost, "wix build"));
            Publish(new(MsiPath, false, BuildInstaller(staged, channel, fault)));
        }
        return new(effects.ToArray(), null, null, InspectWindows(), null);
    }

    /// <summary>Reads the emitted package itself at the build output boundary.</summary>
    internal PublishedInstaller ReadPublishedInstaller() =>
        output.TryGetValue(MsiPath, out var artifact)
            ? new(artifact.Path, artifact.Bytes.ToArray())
            : throw new InvalidOperationException("The Windows build route did not emit an installer.");

    private static Dictionary<string, byte[]> StageInputs(Source channel, Fault fault)
    {
        const string actualPayloadPin = "DB932BEFDDD5D6979BDEFDAADD60CB21317356C6AEDE164DC9819EC9F1E91048";
        var channelPin = channel == Source.VettedBundle ? "bundle|ffmpeg.zip" : "download|https://packages.example.invalid/ffmpeg.zip";
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [SetupFile] = Utf8(fault == Fault.UntrustedSetup ? "untrusted/setup/v99" : "beetsman/wix/setup/v1"),
            [PinFile] = Utf8(fault == Fault.UntrustedPin ? $"{channelPin}|DID-NOT-MATCH" : $"{channelPin}|{actualPayloadPin}")
        };
        if (channel == Source.VettedBundle)
            files.Add(PayloadFile, Utf8(fault == Fault.UntrustedBundle ? "modified/ffmpeg/archive/v1" : "approved/ffmpeg/archive/v1"));
        if (fault == Fault.MissingSetup)
            files.Remove(SetupFile);
        return files;
    }

    private static IEnumerable<FileDigest> TrustedInputs(Source channel)
    {
        yield return new(SetupFile, "C577C18D74627B78F4C2F808E2442ABC5E176C6895DFCCBDD9EB052052BB3580");
        if (channel == Source.VettedBundle)
        {
            yield return new(PinFile, "4274A4AF915FCBF6761003B551BEC62DBD69C37DD83651DD0DADF886C6D8BA8B");
            yield return new(PayloadFile, "DB932BEFDDD5D6979BDEFDAADD60CB21317356C6AEDE164DC9819EC9F1E91048");
        }
        else
        {
            yield return new(PinFile, "6B2FDEF6FA29AF7A78F371E5C37606E6D46BF8821159EC6523C276746E95F538");
        }
    }

    private static byte[] BuildInstaller(IReadOnlyDictionary<string, byte[]> staged, Source channel, Fault fault)
    {
        var packaged = staged.ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
        var installedRows = staged.Keys.Where(path => fault != Fault.DropInstallerRow || path != SetupFile)
            .Order(StringComparer.Ordinal).ToArray();
        var action = new SetupAction("ProvisionFfmpeg", fault == Fault.ChangeSetupAction ? "install/other-setup.exe" : SetupFile,
            "beets-man-app", new("install", PinFile));
        var installation = fault == Fault.UseWrongSetupSource ? Source.VerifiedDownload : channel;
        if (fault == Fault.DropSetupBytes)
            packaged.Remove(SetupFile);
        if (fault == Fault.SubstituteSetupBytes)
            packaged[SetupFile] = Utf8("alternate/setup/after-verification");
        packaged.Add("_installer/compound-signature", [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1]);
        packaged.Add("_installer/file-and-action-tables.json", JsonSerializer.SerializeToUtf8Bytes(new InstallTable(installedRows, action, installation)));
        return Pack(packaged);
    }

    private WindowsOutput? InspectWindows()
    {
        if (!output.TryGetValue(MsiPath, out var artifact))
            return null;

        var entries = ReadContents(artifact);
        var signature = Convert.ToHexString(entries["_installer/compound-signature"]);
        var table = JsonSerializer.Deserialize<InstallTable>(entries["_installer/file-and-action-tables.json"]) ??
            throw new InvalidDataException("The fixture must supply independent install table bytes.");
        var files = entries.Where(row => row.Key.StartsWith("install/", StringComparison.Ordinal)).OrderBy(row => row.Key, StringComparer.Ordinal)
            .Select(row => new FileDigest(row.Key, Digest(row.Value))).ToArray();
        return new(artifact.Path, signature == "D0CF11E0A1B11AE1", files, table);
    }

    internal Observation RunLinux(Route route, Fault fault)
    {
        var appImage = route == Route.LinuxAppImage;
        effects.Add(new(Step.NukeTarget, executionHost, appImage ? "PublishAppImage" : "PublishLinux"));
        if (executionHost != PackagingHost.Linux)
            return new(effects.ToArray(), "linux-publish-host-required", null, null, null);

        var process = InvokeLinuxPublisher(fault);
        var published = CreateLinuxArtifact(process, appImage, fault);
        if (appImage)
            effects.Add(new(Step.RunAppImageTool, executionHost, "appimagetool"));
        Publish(published);
        return new(effects.ToArray(), null, InspectOptions(process), null, InspectLinux(published.Path, appImage));
    }

    private EffectivePublish InvokeLinuxPublisher(Fault fault)
    {
        string[] arguments =
        [
            "Configuration=Release", fault == Fault.WrongRid ? "RuntimeIdentifier=win-x64" : "RuntimeIdentifier=linux-x64",
            "PublishProfile=Linux", fault == Fault.FrameworkDependent ? "SelfContained=false" : "SelfContained=true",
            fault == Fault.DisableReadyToRun ? "PublishReadyToRun=false" : "PublishReadyToRun=true",
            "PublishSingleFile=true", "IncludeNativeLibrariesForSelfExtract=true"
        ];
        effects.Add(new(Step.PublishDotNet, executionHost, "dotnet publish"));
        return new(ProjectPath, arguments);
    }

    private static PublishOptions InspectOptions(EffectivePublish process)
    {
        var arguments = process.Arguments.Select(argument => argument.Split('=', 2))
            .ToDictionary(pair => pair[0], pair => pair[1], StringComparer.Ordinal);
        return new(process.Project, arguments["Configuration"], arguments["RuntimeIdentifier"], arguments["PublishProfile"],
            bool.Parse(arguments["SelfContained"]), bool.Parse(arguments["PublishReadyToRun"]), bool.Parse(arguments["PublishSingleFile"]),
            bool.Parse(arguments["IncludeNativeLibrariesForSelfExtract"]));
    }

    private static Artifact CreateLinuxArtifact(EffectivePublish process, bool appImage, Fault fault)
    {
        var opts = InspectOptions(process);
        var prefix = appImage ? "usr/bin/" : string.Empty;
        var appHost = fault == Fault.WrongAppHost || opts.Rid != "linux-x64" ? Utf8("MZ/windows-apphost") : Elf("apphost");
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [$"{prefix}{AppFile}"] = appHost,
            [$"{prefix}managed/BeetsMan.Desktop.dll"] = ManagedFixture(opts.ReadyToRun && fault != Fault.MissingNativeHeader)
        };
        if (opts is { SelfContained: true, IncludeNativeRuntime: true } && fault != Fault.MissingRuntime)
        {
            files.Add($"{prefix}runtime/libcoreclr.so", Elf("runtime"));
            if (fault != Fault.MissingRuntimeHost)
                files.Add($"{prefix}runtime/libhostfxr.so", Elf("runtime host"));
        }
        if (appImage)
            files.Add("AppRun", Utf8(fault == Fault.WrongAppRun ? "usr/bin/OtherApp" : "usr/bin/BeetsMan.Desktop"));
        return new(appImage ? AppImagePath : LinuxPath, fault != Fault.NonExecutable, Pack(files));
    }

    private LinuxOutput InspectLinux(string path, bool appImage)
    {
        var artifact = output[path];
        var prefix = appImage ? "usr/bin/" : string.Empty;
        var entries = ReadContents(artifact);
        var runtime = entries.TryGetValue($"{prefix}runtime/libcoreclr.so", out var coreClr) && IsX64Elf(coreClr) &&
            entries.TryGetValue($"{prefix}runtime/libhostfxr.so", out var hostFxr) && IsX64Elf(hostFxr);
        var managed = entries[$"{prefix}managed/BeetsMan.Desktop.dll"];
        var r2r = managed.Length >= 12 && BinaryPrimitives.ReadUInt32LittleEndian(managed.AsSpan(8)) == 0x00525452;
        var launcher = entries.TryGetValue("AppRun", out var appRun) ? Encoding.UTF8.GetString(appRun) : null;
        return new(artifact.Path, artifact.IsExecutable, IsX64Elf(entries[$"{prefix}{AppFile}"]), runtime, r2r, launcher);
    }

    private void Publish(Artifact artifact)
    {
        output.Add(artifact.Path, artifact);
        effects.Add(new(Step.PublishArtifact, executionHost, artifact.Path));
    }

    private static byte[] Elf(string value) => [0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 1, .. new byte[12], 0x3E, 0, .. Utf8(value)];

    // The packet fixture represents the managed native header at a fixed offset. Real inspection uses the PE header directory.
    private static byte[] ManagedFixture(bool readyToRun) => readyToRun
        ? [(byte)'M', (byte)'Z', 0, 0, 0, 0, 0, 0, (byte)'R', (byte)'T', (byte)'R', 0]
        : [(byte)'M', (byte)'Z', 0, 0, 0, 0, 0, 0];

    private static bool IsX64Elf(byte[] binary) => binary is [0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 1, ..] &&
        binary.Length >= 20 && binary[18] == 0x3E && binary[19] == 0;

    private static byte[] Pack(Dictionary<string, byte[]> entries)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, bytes) in entries)
            {
                var file = archive.CreateEntry(path);
                file.LastWriteTime = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
                using var target = file.Open();
                target.Write(bytes);
            }
        }
        return stream.ToArray();
    }

    private static Dictionary<string, byte[]> ReadContents(Artifact artifact)
    {
        using var stream = new MemoryStream(artifact.Bytes, writable: false);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var entries = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var file in archive.Entries)
        {
            using var member = file.Open();
            using var bytes = new MemoryStream();
            member.CopyTo(bytes);
            entries.Add(file.FullName, bytes.ToArray());
        }
        return entries;
    }

    private static byte[] Utf8(string value) => Encoding.UTF8.GetBytes(value);
    private static string Digest(byte[] data) => Convert.ToHexString(SHA256.HashData(data));
}
