using Xunit;
using static BeetsMan.Desktop.Tests.NukePackagingAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Checks the Task 4 artifact and setup observations at their pre-code and later real binding.</summary>
/// <remarks>2026-12-12: F05, FR-MEDIAWORKFLOW-001#ac-wix-ffmpeg, TR-MEDIAWORKFLOW-ARCH-001#ac-contract,
/// TEST-MEDIAWORKFLOW-001#ac-mock-then-bind. The build and installer each observe package bytes independently.</remarks>
internal static class PackagedSetupLineageAssertions
{
    internal enum End { Ready, Reused, RejectedPackage, RejectedPayload }
    internal enum Boundary { Dispatch, Handler, Acquire, Extract, Write, Discover }
    internal sealed record Package(string Path, string Sha256);
    internal sealed record ActionBinding(SetupAction Row, string Sha256, string ManifestSha256);
    internal sealed record HandlerCall(string Handler, ActionBinding Invocation);
    internal sealed record Acquisition(Source Source, string Locator, string Pin, string BytesSha256);
    internal sealed record Extracted(string ArchiveSha256, string Member, string BinarySha256);
    internal sealed record Written(string Owner, string Target, string BinarySha256);
    internal sealed record Discovered(string? Path, string? BinarySha256, string[] Lookups);
    internal sealed record Chain(Observation Build, Package Emitted, Package Opened, ActionBinding? PackageAction,
        ActionBinding? Dispatch, HandlerCall? Handler, Acquisition? Acquired, Extracted? Extracted, Written? WriteRequest,
        Written? InstalledFile, Discovered? AppRead, WindowsFfmpegSetupAssertions.Observation? Setup, string? Refusal, Boundary[] Boundaries);
    internal sealed record Expectation(Source Source, string Locator, string ManifestSha256, string PayloadSha256, string ExecutableSha256,
        string SetupSha256, End End);

    internal static void Verify(Expectation expected, Chain actual)
    {
        VerifyBuild(expected, actual.Build);
        Assert.True(actual.Emitted.Path == "out/windows/BeetsMan.msi" && actual.Emitted.Sha256.Length == 64,
            "The emitted Nuke package must have a recorded content identity.");
        if (expected.End == End.RejectedPackage)
        {
            Assert.True(actual.Opened.Path == actual.Emitted.Path && actual.Emitted != actual.Opened && actual.Refusal == "package-identity-mismatch",
                "Reject the same-name package with a different emitted content identity.");
            Assert.True(actual is { PackageAction: null, Dispatch: null, Handler: null, Acquired: null, WriteRequest: null, AppRead: null, Setup: null }
                && actual.Boundaries.Length == 0,
                "Package rejection must precede setup and any installed-file effect.");
            return;
        }

        Assert.True(actual.Opened == actual.Emitted, "Setup must open the exact emitted package bytes, even for the same filename.");
        var binding = new ActionBinding(ExpectedAction(), expected.SetupSha256, expected.ManifestSha256);
        Assert.True(actual.PackageAction == binding, "The MSI must carry the bound installer action and trusted executable and manifest.");
        Assert.True(actual.Dispatch is not null, "Setup must go through the installer dispatcher.");
        Assert.True((actual.Dispatch!.Row with { Arguments = binding.Row.Arguments }) == binding.Row
            && actual.Dispatch.Sha256 == binding.Sha256 && actual.Dispatch.ManifestSha256 == binding.ManifestSha256,
            "The dispatcher must run the bound installer action and verified setup and manifest bytes.");
        Assert.True(actual.Dispatch.Row.Arguments == binding.Row.Arguments && actual.Handler?.Invocation.Row.Arguments == binding.Row.Arguments,
            "Dispatch must use the exact rehydrated action arguments and forward them to the handler.");
        Assert.True(actual.Handler == new HandlerCall("app-ffmpeg-install-handler", binding) && actual.Refusal is null,
            "The dispatcher must invoke the intended setup handler under the app authority.");

        if (expected.End == End.Reused)
        {
            Assert.True(actual is { Acquired: null, Extracted: null, WriteRequest: null, InstalledFile: null },
                "Reusing the external FFmpeg must cause no acquisition or app-owned writes.");
            VerifyBoundaries(actual, [Boundary.Dispatch, Boundary.Handler, Boundary.Discover]);
            VerifyDiscovery(expected, actual.AppRead);
            VerifySetup(expected, actual.Setup!);
            return;
        }

        Assert.True(actual.Acquired is { } acquired && acquired.Source == expected.Source && acquired.Locator == expected.Locator,
            "Provisioning must use the exact bundle member or download URI rehydrated from the emitted package.");
        Assert.True(actual.Acquired!.Pin == expected.PayloadSha256, "Provisioning must verify against the exact package pin.");
        if (expected.End == End.RejectedPayload)
        {
            Assert.True(actual.Acquired!.BytesSha256 != expected.PayloadSha256 && actual is { Extracted: null, WriteRequest: null, InstalledFile: null, AppRead: null },
                "Reject unverified acquisition before extracting or writing an executable.");
            VerifyBoundaries(actual, [Boundary.Dispatch, Boundary.Handler, Boundary.Acquire]);
            Assert.True(actual.Setup?.SetupIssue == new WindowsFfmpegSetupAssertions.Issue("payload-checksum-mismatch", "replace-payload-from-approved-source") &&
                actual.Setup is { AppRuntime: null }, "Report actionable verification failure with no runtime discovery.");
            return;
        }

        Assert.True(actual.Acquired!.BytesSha256 == expected.PayloadSha256, "Acquired bytes must match the package-authorized payload digest.");
        Assert.True(actual.Extracted == new Extracted(expected.PayloadSha256, "bin/ffmpeg.exe", expected.ExecutableSha256),
            "The executable must be independently observed from the verified archive member.");
        Assert.True(actual.WriteRequest is { Owner: "beets-man-app" }, "Only the intended app installer authority may write the provisioned executable.");
        var installed = new Written("beets-man-app", "Program Files/Beets Man/tools/bin/ffmpeg.exe", expected.ExecutableSha256);
        Assert.True(actual.WriteRequest == installed,
            "The installed file must be the verified executable at the app-owned destination.");
        Assert.True(actual.InstalledFile == installed, "Setup must make the executable visible in the separately keyed installed files.");
        VerifyBoundaries(actual, [Boundary.Dispatch, Boundary.Handler, Boundary.Acquire, Boundary.Extract, Boundary.Write, Boundary.Discover]);
        VerifyDiscovery(expected, actual.AppRead);
        VerifySetup(expected, actual.Setup!);
    }

    /// <summary>Checks malformed invocations at the actual dispatcher boundary, before any setup effect.</summary>
    internal static void VerifyRefusedDispatch(Chain actual, string refusal)
    {
        Assert.Equal(refusal, actual.Refusal);
        Assert.True(actual is { Dispatch: not null, Handler: null, Acquired: null, Extracted: null, WriteRequest: null,
            InstalledFile: null, AppRead: null, Setup: null }, "Rejected dispatch must cause no handler, acquisition, write or discovery.");
        VerifyBoundaries(actual, [Boundary.Dispatch]);
    }

    private static SetupAction ExpectedAction() =>
        new("ProvisionFfmpeg", "install/ffmpeg-setup.exe", "beets-man-app", new("install", "install/ffmpeg-pin.txt"));

    private static void VerifyBoundaries(Chain actual, Boundary[] expected) =>
        Assert.True(actual.Boundaries.SequenceEqual(expected), "The effective dispatch, handler and setup effects must occur exactly once in order.");

    private static void VerifyDiscovery(Expectation expected, Discovered? actual)
    {
        const string external = "Tools/ffmpeg/bin/ffmpeg.exe";
        const string app = "Program Files/Beets Man/tools/bin/ffmpeg.exe";
        const string externalSha = "87DEB63A7C65A12BB55CAC8A7F716EDEBE4FFF02DD16513EF50D5F28AE3C38A1";
        var reuse = expected.End == End.Reused;
        Assert.True(actual is not null && actual.Path == (reuse ? external : app)
            && actual.BinarySha256 == (reuse ? externalSha : expected.ExecutableSha256)
            && actual.Lookups.SequenceEqual(reuse ? [external] : new[] { external, app }),
            "Independent desktop discovery must read the selected executable at its real lookup key.");
    }

    private static void VerifyBuild(Expectation expected, Observation actual)
    {
        FileDigest setup = new("install/ffmpeg-setup.exe", expected.SetupSha256);
        FileDigest pin = new("install/ffmpeg-pin.txt", expected.ManifestSha256);
        FileDigest bundle = new("install/ffmpeg.zip", expected.PayloadSha256);
        FileDigest[] files = expected.Source == Source.VettedBundle ? [pin, setup, bundle] : [pin, setup];
        var route = new List<Effect> { new(Step.NukeTarget, PackagingHost.Windows, "Windows MSI") };
        foreach (var entry in expected.Source == Source.VettedBundle ? new[] { setup, pin, bundle } : [setup, pin])
        {
            route.Add(new(Step.ReadInput, PackagingHost.Windows, entry.Path));
            route.Add(new(Step.VerifyInput, PackagingHost.Windows, entry.Path, entry.Sha256));
        }
        route.Add(new(Step.RunWix, PackagingHost.Windows, "wix build"));
        route.Add(new(Step.PublishArtifact, PackagingHost.Windows, "out/windows/BeetsMan.msi"));
        NukePackagingAssertions.Verify(new(route.ToArray(), null, null,
            new("out/windows/BeetsMan.msi", true, files, new(files.Select(file => file.Path).ToArray(), ExpectedAction(), expected.Source)), null), actual);
    }

    private static void VerifySetup(Expectation expected, WindowsFfmpegSetupAssertions.Observation actual)
    {
        const string external = "Tools/ffmpeg/bin/ffmpeg.exe";
        const string app = "Program Files/Beets Man/tools/bin/ffmpeg.exe";
        const string externalSha = "87DEB63A7C65A12BB55CAC8A7F716EDEBE4FFF02DD16513EF50D5F28AE3C38A1";
        const string settingsSha = "CADD7F7B16856F435652474EF4F81DE827856DC7B3D9806A7DB385D85EFFD01A";
        var externalBinary = new WindowsFfmpegSetupAssertions.Binary(external, externalSha);
        var reuse = expected.End == End.Reused;
        var selected = reuse ? externalBinary : new(app, expected.ExecutableSha256);
        WindowsFfmpegSetupAssertions.Interaction probe = new(WindowsFfmpegSetupAssertions.Step.SetupProbe, external);
        WindowsFfmpegSetupAssertions.Interaction discover = new(WindowsFfmpegSetupAssertions.Step.AppDiscovery, selected.Path, selected.Sha256);
        WindowsFfmpegSetupAssertions.Interaction[] path = reuse ? [probe, new(WindowsFfmpegSetupAssertions.Step.Reuse, external, externalSha), discover] :
        [
            probe, new(expected.Source == Source.VettedBundle ? WindowsFfmpegSetupAssertions.Step.BundleRead : WindowsFfmpegSetupAssertions.Step.Download, expected.Locator),
            new(WindowsFfmpegSetupAssertions.Step.ValidatePayload, expected.Locator, expected.PayloadSha256),
            new(WindowsFfmpegSetupAssertions.Step.InstallPayload, app, expected.ExecutableSha256), discover
        ];
        Assert.True(actual.AppRuntime?.Binary == selected, "Independent desktop discovery must identify the same external or provisioned executable.");
        WindowsFfmpegSetupAssertions.Verify(new("MSI", "WiX", WindowsFfmpegSetupAssertions.State.Ready, reuse ? externalBinary : null, settingsSha,
            new(selected, ["flac", "aac", "mp3"], ["flac", "mp4", "mp3"]), null, path), actual);
    }
}
