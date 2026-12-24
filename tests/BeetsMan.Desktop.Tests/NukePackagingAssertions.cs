using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Compares independently read package outputs and packaging-command observations for Task 4.</summary>
/// <remarks>2026-12-12: TR-MEDIAWORKFLOW-ARCH-001#ac-contract, FR-MEDIAWORKFLOW-001#ac-wix-ffmpeg,
/// TEST-MEDIAWORKFLOW-001#ac-mock-then-bind and independent review finding F05.
/// The same observations can be collected from the actual Nuke targets and native package inspectors at the later binding gate.</remarks>
internal static class NukePackagingAssertions
{
    internal enum PackagingHost { Windows, Linux }
    internal enum Route { WindowsInstaller, LinuxPublish, LinuxAppImage }
    internal enum Source { VettedBundle, VerifiedDownload }
    internal enum Step { NukeTarget, ReadInput, VerifyInput, RunWix, PublishDotNet, RunAppImageTool, PublishArtifact }
    internal sealed record FileDigest(string Path, string Sha256);
    internal sealed record Effect(Step Step, PackagingHost Host, string Subject, string? Sha256 = null);
    internal sealed record PublishOptions(string Project, string Configuration, string Rid, string Profile, bool SelfContained,
        bool ReadyToRun, bool SingleFile, bool IncludeNativeRuntime);
    internal sealed record SetupArguments(string Operation, string ManifestPath);
    internal sealed record SetupAction(string Id, string EntryPoint, string Owner, SetupArguments Arguments);
    internal sealed record InstallTable(string[] FileRows, SetupAction Action, Source SetupSource);
    internal sealed record WindowsOutput(string Path, bool HasCompoundInstallerSignature, FileDigest[] Files, InstallTable Install);
    internal sealed record LinuxOutput(string Path, bool IsExecutable, bool HasX64LinuxAppHost, bool HasBundledRuntime,
        bool HasReadyToRunManagedCode, string? AppRunTarget);
    internal sealed record Observation(Effect[] Effects, string? Failure, PublishOptions? EffectiveOptions,
        WindowsOutput? Installer, LinuxOutput? Linux);

    internal static void Verify(Observation expected, Observation actual)
    {
        Assert.True(expected.Failure == actual.Failure, "Packaging must report the exact pre-publish failure.");
        VerifyWindows(expected.Installer, actual.Installer);
        Assert.True(expected.EffectiveOptions == actual.EffectiveOptions,
            "The effective dotnet publish options must preserve the Linux project, RID, Release, self-contained and ReadyToRun profile.");
        VerifyLinux(expected.Linux, actual.Linux);
        Assert.True(expected.Effects.SequenceEqual(actual.Effects),
            "The Nuke route must record the exact host, tool, input verification order and actual output publication.");
    }

    private static void VerifyWindows(WindowsOutput? expected, WindowsOutput? actual)
    {
        if (expected is null)
        {
            Assert.True(actual is null, "Failed setup input verification must leave no Windows installer output.");
            return;
        }
        Assert.True(actual is { HasCompoundInstallerSignature: true } && actual.Path == expected.Path,
            "WiX must produce a Windows Installer artifact at the requested output.");
        Assert.True(actual!.Files.SequenceEqual(expected.Files),
            "Independently read installer payload bytes must match every pinned setup input.");
        Assert.True(actual.Install.Action == expected.Install.Action
            && actual.Install.SetupSource == expected.Install.SetupSource
            && actual.Install.FileRows.SequenceEqual(expected.Install.FileRows),
            "Installer file rows and setup action must bind the verified setup inputs to the installed route.");
    }

    private static void VerifyLinux(LinuxOutput? expected, LinuxOutput? actual)
    {
        if (expected is null)
        {
            Assert.True(actual is null, "Failed or wrong-host Linux packaging must leave no output.");
            return;
        }
        Assert.True(actual is { IsExecutable: true, HasX64LinuxAppHost: true } && actual.Path == expected.Path,
            "Linux packaging must produce an executable x64 Linux app host at the requested output.");
        Assert.True(actual!.HasBundledRuntime, "The published artifact itself must carry its self-contained runtime.");
        Assert.True(actual.HasReadyToRunManagedCode, "Inspect the managed native header in the published artifact for ReadyToRun code.");
        Assert.True(actual.AppRunTarget == expected.AppRunTarget, "The AppImage launcher must use the inspected published executable.");
    }
}
