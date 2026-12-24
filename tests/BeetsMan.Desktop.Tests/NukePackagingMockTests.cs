using Xunit;
using Xunit.Sdk;
using static BeetsMan.Desktop.Tests.NukePackagingAssertions;
using static BeetsMan.Desktop.Tests.NukePackagingFake;

namespace BeetsMan.Desktop.Tests;

/// <summary>Covers build-stage provenance and output observations raised in the Task 4 review.</summary>
/// <remarks>2026-12-12: F05 and TR-MEDIAWORKFLOW-ARCH-001#ac-contract.
/// Companion to the FR-MEDIAWORKFLOW-001#ac-wix-ffmpeg setup behavior and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind.</remarks>
public sealed class NukePackagingMockTests
{
    private static readonly FileDigest VerifiedSetup = new("install/ffmpeg-setup.exe",
        "C577C18D74627B78F4C2F808E2442ABC5E176C6895DFCCBDD9EB052052BB3580");
    private static readonly FileDigest VerifiedBundle = new("install/ffmpeg.zip",
        "DB932BEFDDD5D6979BDEFDAADD60CB21317356C6AEDE164DC9819EC9F1E91048");
    private static readonly FileDigest BundleMetadata = new("install/ffmpeg-pin.txt",
        "4274A4AF915FCBF6761003B551BEC62DBD69C37DD83651DD0DADF886C6D8BA8B");
    private static readonly FileDigest DownloadMetadata = new("install/ffmpeg-pin.txt",
        "6B2FDEF6FA29AF7A78F371E5C37606E6D46BF8821159EC6523C276746E95F538");

    /// <summary>Verifies WiX input provenance and installation binding, and rejects untrusted or missing inputs before publication.</summary>
    [Theory]
    [InlineData("offline-bundle")]
    [InlineData("verified-download")]
    [InlineData("untrusted-setup")]
    [InlineData("untrusted-pin")]
    [InlineData("untrusted-bundle")]
    [InlineData("missing-setup")]
    [InlineData("linux-for-windows-installer")]
    public void NukePackagingUsesVerifiedSetupInputs(string scenario)
    {
        var (expected, host, channel, fault) = WindowsCase(scenario);
        Verify(expected, new NukePackagingFake(host).RunWindows(channel, fault));
    }

    /// <summary>Checks effective Linux options, apphost identity, bundled runtime, and managed native header of the output.</summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public void LinuxPublishRetainsSelfContainedReadyToRun(bool appImage, bool correctHost)
    {
        var host = correctHost ? PackagingHost.Linux : PackagingHost.Windows;
        var route = appImage ? Route.LinuxAppImage : Route.LinuxPublish;
        Verify(ExpectedLinux(appImage, host), new NukePackagingFake(host).RunLinux(route, Fault.None));
    }

    /// <summary>Rejects faulty WiX output and faulty Linux publish observations using the positive-case oracle.</summary>
    [Theory]
    [InlineData("skip-wix", "Windows Installer artifact")]
    [InlineData("drop-setup-bytes", "installer payload bytes")]
    [InlineData("replace-setup-after-verification", "installer payload bytes")]
    [InlineData("drop-installer-row", "Installer file rows")]
    [InlineData("wrong-setup-action", "Installer file rows")]
    [InlineData("wrong-channel-in-installer", "Installer file rows")]
    [InlineData("framework-dependent-option", "effective dotnet publish options")]
    [InlineData("disable-readytorun-option", "effective dotnet publish options")]
    [InlineData("wrong-rid", "effective dotnet publish options")]
    [InlineData("omitted-runtime", "artifact itself must carry")]
    [InlineData("omitted-runtime-host", "artifact itself must carry")]
    [InlineData("missing-native-header", "managed native header")]
    [InlineData("windows-apphost", "executable x64 Linux app host")]
    [InlineData("not-executable", "executable x64 Linux app host")]
    [InlineData("appimage-wrong-launcher", "AppImage launcher")]
    public void RejectsIncorrectPackagingEffects(string defect, string expectedFailure)
    {
        var (route, fault) = Defect(defect);
        var observed = route == Route.WindowsInstaller
            ? new NukePackagingFake(PackagingHost.Windows).RunWindows(Source.VettedBundle, fault)
            : new NukePackagingFake(PackagingHost.Linux).RunLinux(route, fault);
        var expected = route == Route.WindowsInstaller ? CompletedWindows(Source.VettedBundle) :
            ExpectedLinux(route == Route.LinuxAppImage, PackagingHost.Linux);
        var failure = Assert.ThrowsAny<XunitException>(() => Verify(expected, observed));
        Assert.Contains(expectedFailure, failure.Message, StringComparison.Ordinal);
    }

    private static (Observation, PackagingHost, Source, Fault) WindowsCase(string scenario) => scenario switch
    {
        "offline-bundle" => (CompletedWindows(Source.VettedBundle), PackagingHost.Windows, Source.VettedBundle, Fault.None),
        "verified-download" => (CompletedWindows(Source.VerifiedDownload), PackagingHost.Windows, Source.VerifiedDownload, Fault.None),
        "untrusted-setup" => (FailedWindows("setup-input-digest-mismatch", PackagingHost.Windows,
            Read(VerifiedSetup), Compared(VerifiedSetup, "FB693186960D531A95FD7C502DE7FAD38E0F3B2D4F4E973D0495BD6E9477A967")),
            PackagingHost.Windows, Source.VettedBundle, Fault.UntrustedSetup),
        "untrusted-pin" => (FailedWindows("setup-input-digest-mismatch", PackagingHost.Windows, Read(VerifiedSetup), Compared(VerifiedSetup),
            Read(DownloadMetadata), Compared(DownloadMetadata, "1A0A81E6C438D40BA2C52148AD773BF2F4BB5795EFBDE6419B5C28CF8D11C38B")),
            PackagingHost.Windows, Source.VerifiedDownload, Fault.UntrustedPin),
        "untrusted-bundle" => (FailedWindows("setup-input-digest-mismatch", PackagingHost.Windows, Read(VerifiedSetup), Compared(VerifiedSetup),
            Read(BundleMetadata), Compared(BundleMetadata), Read(VerifiedBundle),
            Compared(VerifiedBundle, "0D703D60FF6AF1917D54BB7F1A472C06E1B2CCEC2C9E3576A56A739F65CFEAC8")),
            PackagingHost.Windows, Source.VettedBundle, Fault.UntrustedBundle),
        "missing-setup" => (FailedWindows("required-setup-input-missing", PackagingHost.Windows, Read(VerifiedSetup)),
            PackagingHost.Windows, Source.VettedBundle, Fault.MissingSetup),
        "linux-for-windows-installer" => (FailedWindows("windows-packaging-host-required", PackagingHost.Linux),
            PackagingHost.Linux, Source.VettedBundle, Fault.None),
        _ => throw new ArgumentOutOfRangeException(nameof(scenario))
    };

    private static Observation CompletedWindows(Source source)
    {
        var outcome = source == Source.VettedBundle
            ? new WindowsOutput("out/windows/BeetsMan.msi", true, [BundleMetadata, VerifiedSetup, VerifiedBundle],
                new(["install/ffmpeg-pin.txt", "install/ffmpeg-setup.exe", "install/ffmpeg.zip"],
                    new("ProvisionFfmpeg", "install/ffmpeg-setup.exe", "beets-man-app", new("install", "install/ffmpeg-pin.txt")), Source.VettedBundle))
            : new WindowsOutput("out/windows/BeetsMan.msi", true, [DownloadMetadata, VerifiedSetup],
                new(["install/ffmpeg-pin.txt", "install/ffmpeg-setup.exe"],
                    new("ProvisionFfmpeg", "install/ffmpeg-setup.exe", "beets-man-app", new("install", "install/ffmpeg-pin.txt")), Source.VerifiedDownload));
        var routeEffects = source == Source.VettedBundle
            ? new[] { Read(BundleMetadata), Compared(BundleMetadata), Read(VerifiedBundle), Compared(VerifiedBundle) }
            : [Read(DownloadMetadata), Compared(DownloadMetadata)];
        return new([new(Step.NukeTarget, PackagingHost.Windows, "Windows MSI"), Read(VerifiedSetup), Compared(VerifiedSetup),
            .. routeEffects, new(Step.RunWix, PackagingHost.Windows, "wix build"), new(Step.PublishArtifact, PackagingHost.Windows, "out/windows/BeetsMan.msi")],
            null, null, outcome, null);
    }

    private static Observation FailedWindows(string reason, PackagingHost host, params Effect[] effects) =>
        new([new(Step.NukeTarget, host, "Windows MSI"), .. effects], reason, null, null, null);

    private static Effect Read(FileDigest item) => new(Step.ReadInput, PackagingHost.Windows, item.Path);
    private static Effect Compared(FileDigest item, string? readSha = null) => new(Step.VerifyInput, PackagingHost.Windows, item.Path, readSha ?? item.Sha256);

    private static Observation ExpectedLinux(bool appImage, PackagingHost host)
    {
        Effect entry = new(Step.NukeTarget, host, appImage ? "PublishAppImage" : "PublishLinux");
        if (host == PackagingHost.Windows)
            return new([entry], "linux-publish-host-required", null, null, null);

        var options = new PublishOptions("src/BeetsMan.Desktop/BeetsMan.Desktop.csproj", "Release", "linux-x64", "Linux",
            SelfContained: true, ReadyToRun: true, SingleFile: true, IncludeNativeRuntime: true);
        Effect publish = new(Step.PublishDotNet, PackagingHost.Linux, "dotnet publish");
        if (appImage)
            return new([entry, publish, new(Step.RunAppImageTool, PackagingHost.Linux, "appimagetool"),
                new(Step.PublishArtifact, PackagingHost.Linux, "out/linux/BeetsMan-x86_64.AppImage")], null, options, null,
                new("out/linux/BeetsMan-x86_64.AppImage", true, true, true, true, "usr/bin/BeetsMan.Desktop"));

        return new([entry, publish, new(Step.PublishArtifact, PackagingHost.Linux, "out/linux/BeetsMan.Desktop")], null, options, null,
            new("out/linux/BeetsMan.Desktop", true, true, true, true, null));
    }

    private static (Route, Fault) Defect(string defect) => defect switch
    {
        "skip-wix" => (Route.WindowsInstaller, Fault.SkipWix),
        "drop-setup-bytes" => (Route.WindowsInstaller, Fault.DropSetupBytes),
        "replace-setup-after-verification" => (Route.WindowsInstaller, Fault.SubstituteSetupBytes),
        "drop-installer-row" => (Route.WindowsInstaller, Fault.DropInstallerRow),
        "wrong-setup-action" => (Route.WindowsInstaller, Fault.ChangeSetupAction),
        "wrong-channel-in-installer" => (Route.WindowsInstaller, Fault.UseWrongSetupSource),
        "framework-dependent-option" => (Route.LinuxPublish, Fault.FrameworkDependent),
        "disable-readytorun-option" => (Route.LinuxPublish, Fault.DisableReadyToRun),
        "wrong-rid" => (Route.LinuxPublish, Fault.WrongRid),
        "omitted-runtime" => (Route.LinuxPublish, Fault.MissingRuntime),
        "omitted-runtime-host" => (Route.LinuxPublish, Fault.MissingRuntimeHost),
        "missing-native-header" => (Route.LinuxPublish, Fault.MissingNativeHeader),
        "windows-apphost" => (Route.LinuxPublish, Fault.WrongAppHost),
        "not-executable" => (Route.LinuxPublish, Fault.NonExecutable),
        "appimage-wrong-launcher" => (Route.LinuxAppImage, Fault.WrongAppRun),
        _ => throw new ArgumentOutOfRangeException(nameof(defect))
    };
}
