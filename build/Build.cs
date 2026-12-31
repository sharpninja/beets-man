using System.Diagnostics;
using System.Globalization;
using System.Xml.Linq;
using Nuke.Common;
using Nuke.Common.IO;
using Nuke.Common.Tools.DotNet;
using static Nuke.Common.Tools.DotNet.DotNetTasks;

namespace BeetsMan.BuildAutomation;

/// <summary>Runs isolated and integration tests and retains per-project TRX results.</summary>
/// <remarks>2026-11-24: Establish the mock and production test gates for TEST-DISPATCH-001.</remarks>
/// <remarks>2026-11-24: Accept dedicated host test groups for TEST-RECORDS-001 and TEST-RECORDS-002.</remarks>
/// <remarks>2026-11-26: Build Windows artifacts separately from native execution for TEST-SETTINGS-002 and TEST-BEETS-002.</remarks>
/// <remarks>2026-11-28: Apply the shared Meziantou analyzer rules without changing the Nuke CLI or TRX selection.</remarks>
internal sealed partial class Build : NukeBuild
{
    private const string TestProject = "BeetsMan.Desktop.Tests";
    private const string IntegrationProject = "BeetsMan.Desktop.IntegrationTests";
    private const string HostTestProject = "BeetsMan.Host.Tests";
    private const string HostIntegrationProject = "BeetsMan.Host.IntegrationTests";

    [Parameter("Selected projects and test classes", Name = "test-groups")]
    private readonly string[] testGroupSelection = [];

    [Parameter("Test evidence directory identifier")]
    private readonly string? testRunId = null;

    [Parameter("Artifact directory for the Windows x64 build", Name = "windows-artifacts")]
    private readonly string? windowsArtifacts = null;

    [Parameter("Directory containing each prebuilt test project output", Name = "test-binaries")]
    private readonly string? testBinaries = null;

    [Parameter("Directory for a staged Linux publish", Name = "linux-artifacts")]
    private readonly string? linuxArtifacts = null;

    [Parameter("Inventory beside the qualified Omarchy release payload", Name = "qualified-omarchy-manifest")]
    private readonly string? qualifiedOmarchyManifest = null;

    [Parameter("Approved SHA-256 of the complete Omarchy inventory", Name = "qualified-omarchy-manifest-sha256")]
    private readonly string? qualifiedOmarchyManifestSha256 = null;

    [Parameter("Absolute storage directory for qualified Omarchy releases", Name = "qualified-omarchy-release-root")]
    private readonly string? qualifiedOmarchyReleaseRoot = null;

    [Parameter("Path to the appimagetool executable", Name = "appimage-tool")]
    private readonly string appImageTool = "appimagetool";

    [Parameter("Directory for a staged Windows publish", Name = "windows-publish")]
    private readonly string? windowsPublish = null;

    public static int Main() => Execute<Build>(build => build.Test);

    private Target Compile => _ => _.Executes(() =>
        DotNetBuild(settings => settings.SetProjectFile(RootDirectory / "BeetsMan.slnx")));

    /// <summary>Stages a Linux package without changing the installed launcher.</summary>
    /// <remarks>2026-11-26: Verify the requested Linux publish mode before deploying the normal FR-CONFIG-001#ac-defaults entry point.</remarks>
    private Target PublishLinux => _ => _.Executes(() =>
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Linux desktop packaging runs on Linux.");
        var output = Required(linuxArtifacts, "--linux-artifacts");
        PublishLinuxDesktop(output);
        SealPublishedOmarchyPayload(output);
    });

    /// <summary>Records the complete inventory of an existing unpacked Omarchy payload.</summary>
    /// <remarks>2026-12-29: Seal the files selected for the exact PLAN-BEETSMAN-001 release without publishing again.</remarks>
    private Target SealOmarchyPayload => _ => _.Executes(() =>
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Omarchy payload inventory runs on Linux.");
        SealPublishedOmarchyPayload(Required(linuxArtifacts, "--linux-artifacts"));
    });

    /// <summary>Emits the manifest identity used by the qualification and activation gates.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    private static void SealPublishedOmarchyPayload(string output)
    {
        var manifest = QualifiedOmarchyPayload.Seal(output);
        Serilog.Log.Information("Omarchy payload inventory {Manifest} has SHA-256 {Sha256}", manifest.Path, manifest.Sha256);
    }

    /// <summary>Packages the self-contained Linux desktop and its launcher assets as an x86-64 AppImage.</summary>
    /// <remarks>2026-11-30: Offer a portable FR-CONFIG-001#ac-defaults entry point using the existing ReadyToRun publish profile.</remarks>
    private Target PublishAppImage => _ => _.Executes(() =>
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("AppImage publishing runs on Linux.");
        var output = Path.GetFullPath(linuxArtifacts ?? throw new InvalidOperationException("Specify --linux-artifacts for the AppImage output."));
        const string desktopId = "io.github.sharpninja.BeetsMan";
        const string imageName = "BeetsMan-x86_64.AppImage";
        const string relativeExecutable = "usr/bin/BeetsMan.Desktop";
        var project = RootDirectory / "src" / "BeetsMan.Desktop";
        var staging = Directory.CreateTempSubdirectory("beets-man-appimage-");
        try
        {
            var appDir = Path.Combine(staging.FullName, "BeetsMan.AppDir");
            var executable = Path.Combine(appDir, relativeExecutable);
            PublishLinuxDesktop(Path.GetDirectoryName(executable)!);
            File.CreateSymbolicLink(Path.Combine(appDir, "AppRun"), relativeExecutable);
            File.Copy(project / "Packaging" / $"{desktopId}.desktop", Path.Combine(appDir, $"{desktopId}.desktop"));
            File.Copy(project / "Assets" / $"{desktopId}.png", Path.Combine(appDir, $"{desktopId}.png"));
            File.CreateSymbolicLink(Path.Combine(appDir, ".DirIcon"), $"{desktopId}.png");

            var stagedImage = Path.Combine(staging.FullName, imageName);
            var packager = new ProcessStartInfo(appImageTool) { UseShellExecute = false };
            packager.Environment["ARCH"] = "x86_64";
            packager.Environment["APPIMAGE_EXTRACT_AND_RUN"] = "1";
            RunDesktopTool(packager, "--no-appstream", appDir, stagedImage);
            Directory.CreateDirectory(output);
            var image = Path.Combine(output, imageName);
            File.Copy(stagedImage, image, overwrite: true);
            File.SetUnixFileMode(image, File.GetUnixFileMode(stagedImage));
            Serilog.Log.Information("Published Beets Man AppImage at {AppImage}", image);
        }
        finally
        {
            staging.Delete(recursive: true);
        }
    });

    /// <summary>Publishes Beets Man for Linux and registers the versioned desktop executable for the current Omarchy user.</summary>
    /// <remarks>2026-11-26: Deploy the normal FR-CONFIG-001#ac-defaults and FR-SETTINGS-001#ac-shortcuts entry point without changing the desktop profile.</remarks>
    /// <remarks>2026-12-29: Keep the qualified application and its extracted runtime on the selected volume for PLAN-BEETSMAN-001.</remarks>
    private Target DeployOmarchy => _ => _.Executes(() =>
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("The Omarchy desktop target runs on Linux.");
        const string desktopId = "io.github.sharpninja.BeetsMan.desktop";
        var dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (string.IsNullOrEmpty(dataHome) || !Path.IsPathFullyQualified(dataHome))
            dataHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        var version = DateTime.Now.ToString("yyyyMMddTHHmmss", CultureInfo.InvariantCulture) + "-" + Path.GetRandomFileName();
        var releaseRoot = Path.Combine(dataHome, "beets-man-desktop", "releases");
        if (qualifiedOmarchyReleaseRoot is { } external)
        {
            if (!Path.IsPathFullyQualified(external) || qualifiedOmarchyManifest is null || qualifiedOmarchyManifestSha256 is null)
                throw new InvalidOperationException("External release storage requires an absolute path and the qualified Omarchy payload.");
            releaseRoot = Path.GetFullPath(external);
        }
        var release = Path.Combine(releaseRoot, version);
        var binaries = Path.Combine(release, "app");
        var executable = Path.Combine(binaries, "BeetsMan.Desktop");
        var launcher = Path.Combine(dataHome, "applications", desktopId);
        var project = RootDirectory / "src" / "BeetsMan.Desktop";
        var launcherSource = project / "Packaging" / desktopId;
        var runtime = qualifiedOmarchyReleaseRoot is null ? null : Path.Combine(release, "runtime");
        var command = DesktopExec(executable, runtime);
        if (qualifiedOmarchyManifest is null && qualifiedOmarchyManifestSha256 is null)
            PublishLinuxDesktop(binaries);
        else
            QualifiedOmarchyPayload.Stage(Required(qualifiedOmarchyManifest, "--qualified-omarchy-manifest"),
                Required(qualifiedOmarchyManifestSha256, "--qualified-omarchy-manifest-sha256"), binaries);
        if (!File.Exists(executable) || (File.GetUnixFileMode(executable) & UnixFileMode.UserExecute) == UnixFileMode.None)
            throw new InvalidOperationException($"The desktop executable was not published at '{executable}'.");
        if (runtime is not null)
            Directory.CreateDirectory(runtime, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var staging = Path.Combine(release, "launcher");
        Directory.CreateDirectory(staging);
        var icon = Path.Combine(staging, Path.GetFileNameWithoutExtension(desktopId) + ".svg");
        File.Copy(project / "Assets" / Path.GetFileName(icon), icon);
        RunDesktopTool("desktop-file-install", "--dir", staging, "--set-key=Exec", $"--set-value={command}",
            "--set-key=Icon", $"--set-value={icon}", launcherSource);
        var stagedLauncher = Path.Combine(staging, desktopId);
        RunDesktopTool("desktop-file-validate", stagedLauncher);
        Directory.CreateDirectory(Path.GetDirectoryName(launcher)!);
        if (File.Exists(launcher))
            File.Copy(launcher, Path.Combine(release, "previous-" + desktopId));
        RunDesktopTool("desktop-file-install", "--dir", Path.GetDirectoryName(launcher)!, stagedLauncher);
        if (!File.ReadAllBytes(launcher).AsSpan().SequenceEqual(File.ReadAllBytes(stagedLauncher)))
            throw new InvalidOperationException("The installed desktop entry differs from the validated launcher.");
        Serilog.Log.Information("Deployed Beets Man {Executable} and registered {Launcher}", executable, launcher);
    });

    /// <summary>Publishes the Linux desktop as a self-contained ReadyToRun executable.</summary>
    /// <remarks>2026-11-26: Stage the same FR-CONFIG-001#ac-defaults package in publish and deployment.</remarks>
    private void PublishLinuxDesktop(string output)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("The Linux desktop publish target runs on Linux.");
        var project = RootDirectory / "src" / "BeetsMan.Desktop" / "BeetsMan.Desktop.csproj";
        DotNetPublish(settings => settings.SetProject(project).SetConfiguration("Release").SetRuntime("linux-x64")
            .SetSelfContained(true).SetOutput(Path.GetFullPath(output)).SetProperty("PublishProfile", "Linux"));
        StageYouTubePlugin(output);
    }

    /// <summary>Quotes one executable path for the freedesktop launcher format.</summary>
    /// <remarks>2026-11-26: Keep an absolute, user-scoped desktop command for FR-SETTINGS-001#ac-shortcuts.</remarks>
    /// <remarks>2026-11-30: Retain the operator's fixed listener for FR-PEERSYNC-001#ac-discovery in the installed launcher.</remarks>
    /// <remarks>2026-12-29: Locate the extracted runtime with releases activated on another volume for PLAN-BEETSMAN-001.</remarks>
    private static string DesktopExec(string path, string? runtime)
    {
        var executable = $"\"{EscapeDesktopPath(path)}\"";
        const string setting = "BEETSMAN_DIRECT_SYNC_TCP_PORT";
        var configured = Environment.GetEnvironmentVariable(setting);
        if (string.IsNullOrEmpty(configured) && runtime is null)
            return executable;
        var command = new List<string> { "\"/usr/bin/env\"" };
        if (!string.IsNullOrEmpty(configured))
        {
            if (!int.TryParse(configured, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1024 or > 65535)
                throw new InvalidOperationException($"{setting} must be a TCP port between 1024 and 65535.");
            command.Add($"\"{setting}={configured}\"");
        }
        if (runtime is not null)
            command.Add($"\"DOTNET_BUNDLE_EXTRACT_BASE_DIR={EscapeDesktopPath(runtime)}\"");
        command.Add(executable);
        return string.Join(' ', command);
    }

    /// <summary>Escapes a literal path inside a freedesktop quoted command argument.</summary>
    private static string EscapeDesktopPath(string path)
    {
        if (path.Any(character => char.IsControl(character) || character == '='))
            throw new InvalidOperationException("The desktop launch paths cannot contain control characters or an equals sign.");
        return path.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("$", "\\$", StringComparison.Ordinal).Replace("`", "\\`", StringComparison.Ordinal)
            .Replace("%", "%%", StringComparison.Ordinal);
    }

    /// <summary>Runs a desktop packaging utility with literal arguments and requires a successful exit.</summary>
    /// <remarks>2026-11-30: Reuse process execution for the portable FR-CONFIG-001#ac-defaults package.</remarks>
    private static void RunDesktopTool(string executable, params string[] arguments) =>
        RunDesktopTool(new ProcessStartInfo(executable) { UseShellExecute = false }, arguments);

    /// <summary>Runs a configured packaging command with literal arguments and checks its exit status.</summary>
    /// <remarks>2026-11-30: Allow the FR-CONFIG-001#ac-defaults packager to use its own architecture and extraction settings.</remarks>
    private static void RunDesktopTool(ProcessStartInfo command, params string[] arguments)
    {
        foreach (var argument in arguments)
            command.ArgumentList.Add(argument);
        using var process = Process.Start(command) ?? throw new InvalidOperationException($"Could not start {command.FileName}.");
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{command.FileName} exited with status {process.ExitCode}.");
    }

    /// <summary>Builds the Windows x64 test runner, test projects and their application dependencies.</summary>
    private Target CompileWindows => _ => _.Executes(() =>
    {
        var artifacts = windowsArtifacts ?? throw new InvalidOperationException("Specify --windows-artifacts for the Windows output.");
        var projects = new[]
        {
            RootDirectory / "build" / "BeetsMan.Build.csproj",
            TestProjectFile(TestProject), TestProjectFile(HostTestProject),
            TestProjectFile(IntegrationProject), TestProjectFile(HostIntegrationProject)
        };
        foreach (var project in projects)
        {
            DotNetBuild(settings => settings.SetProjectFile(project)
                .SetRuntime("win-x64").SetSelfContained(false).SetArtifactsPath(artifacts));
        }
    });

    /// <summary>Builds the Windows desktop preview and its native fixture without running tests.</summary>
    /// <remarks>2026-12-29: Produce only the preview inputs for FR-DESKTOPSTYLE-001#ac-alternating-rows.</remarks>
    private Target CompileWindowsPreview => _ => _.Executes(() =>
    {
        var artifacts = windowsArtifacts ?? throw new InvalidOperationException("Specify --windows-artifacts for the Windows preview.");
        foreach (var project in new[] { RootDirectory / "build" / "BeetsMan.Build.csproj", TestProjectFile(IntegrationProject) })
        {
            DotNetBuild(settings => settings.SetProjectFile(project).SetRuntime("win-x64")
                .SetSelfContained(false).SetArtifactsPath(artifacts));
        }
    });

    /// <summary>Builds the Windows desktop managed assemblies on the build host.</summary>
    /// <remarks>2026-11-28: Prepare FR-CONFIG-001#ac-defaults for the native Windows ReadyToRun publish without compiling project sources twice.</remarks>
    private Target CompileWindowsDesktop => _ => _.Executes(() =>
    {
        var artifacts = windowsArtifacts ?? throw new InvalidOperationException("Specify --windows-artifacts for the Windows build.");
        var project = RootDirectory / "src" / "BeetsMan.Desktop" / "BeetsMan.Desktop.csproj";
        DotNetBuild(settings => settings.SetProjectFile(project).SetConfiguration("Release").SetRuntime("win-x64")
            .SetSelfContained(true).SetArtifactsPath(artifacts).SetProperty("DebugType", "none"));
    });

    /// <summary>Converts a prebuilt Windows desktop to a self-contained ReadyToRun deployment.</summary>
    /// <remarks>2026-11-28: Run the Windows native compiler for the normal FR-CONFIG-001#ac-defaults entry point.</remarks>
    private Target PublishWindows => _ => _.Executes(() =>
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows ReadyToRun publishing requires the Windows SDK host.");
        var artifacts = windowsArtifacts ?? throw new InvalidOperationException("Specify --windows-artifacts for the prebuilt Windows inputs.");
        var output = windowsPublish ?? throw new InvalidOperationException("Specify --windows-publish for the ReadyToRun output.");
        var project = RootDirectory / "src" / "BeetsMan.Desktop" / "BeetsMan.Desktop.csproj";
        DotNetRestore(settings => settings.SetProjectFile(project).SetRuntime("win-x64")
            .SetProperty("Configuration", "Release").SetProperty("SelfContained", true)
            .SetProperty("PublishReadyToRun", true).SetProperty("ArtifactsPath", artifacts));
        DotNetPublish(settings => settings.SetProject(project).SetConfiguration("Release").SetRuntime("win-x64")
            .SetSelfContained(true).SetArtifactsPath(artifacts).SetOutput(Path.GetFullPath(output)).EnableNoBuild()
            .SetProperty("PublishReadyToRun", true).SetProperty("PublishTrimmed", false)
            .SetProperty("DebugType", "none").SetProperty("CopyOutputSymbolsToPublishDirectory", false));
        StageYouTubePlugin(output);
    });

    private Target Test => _ => _.Executes(() => RunGate("all", TestProject, HostTestProject));

    private Target MigrationIntegrationTests => _ => _.Executes(() => RunGate("integration", IntegrationProject, HostIntegrationProject));

    /// <summary>Retains the independent desktop and host reports even when one project fails.</summary>
    /// <remarks>2026-12-29: Preserve both host and desktop evidence for TEST-SETTINGS-002#ac-fluent-settings-desktop and its shared release gate.</remarks>
    private void RunGate(string lane, params string[] projects)
    {
        var failures = new List<Exception>();
        foreach (var project in projects)
        {
            try
            {
                RunTests(project, null, lane);
            }
            catch (Exception failure) when (failure is not (OperationCanceledException or OutOfMemoryException))
            {
                failures.Add(new InvalidOperationException($"The {project} {lane} tests failed.", failure));
            }
        }
        if (failures.Count > 0)
            throw new AggregateException($"The {lane} gate failed.", failures);
    }

    // 2026-12-04: Reserve multicast and listener checks for the prepared lane under FR-UNATTENDED-001.
    private Target NetworkIntegrationTests => _ => _.Executes(() =>
    {
        LanTestPrerequisites.RequirePrepared(Environment.GetEnvironmentVariable("BEETSMAN_TEST_NETWORK"), HasLanInterface);
        RunTests(IntegrationProject, null, "network", networkOnly: true);
    });

    private Target TestGroups => _ => _.Executes(() =>
    {
        if (testGroupSelection.Length == 0)
            throw new InvalidOperationException($"Specify --test-groups {TestProject}:TestClass[,TestClass] [Project:TestClass].");
        foreach (var group in testGroupSelection.Select(ParseGroup).GroupBy(group => group.Project, StringComparer.Ordinal))
            RunTests(group.Key, group.SelectMany(group => group.Classes).Distinct(StringComparer.Ordinal).ToArray(), "groups");
    });

    private static (string Project, string[] Classes) ParseGroup(string group)
    {
        if (group.Split(':', 2) is not [var project, var classes] ||
            project is not (TestProject or IntegrationProject or HostTestProject or HostIntegrationProject) || string.IsNullOrWhiteSpace(classes))
            throw new ArgumentException($"Unknown project or missing test classes in '{group}'.", nameof(group));
        var names = classes.Split(',', StringSplitOptions.TrimEntries);
        if (names.Any(name => name.Length == 0 || name.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '_')))
            throw new ArgumentException("Test class names must be simple identifiers.", nameof(group));
        return (project, names);
    }

    private void RunTests(string testProject, string[]? classes, string lane, bool networkOnly = false)
    {
        var runId = testRunId ?? DateTime.Now.ToString("yyyyMMddTHHmmss", System.Globalization.CultureInfo.InvariantCulture);
        if (runId.Length == 0 || runId.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_'))
            throw new InvalidOperationException("Test run IDs use letters, digits, hyphens and underscores.");

        var project = testBinaries is null ? TestProjectFile(testProject) :
            (AbsolutePath)Path.GetFullPath(testBinaries) / testProject / $"{testProject}.dll";
        if (!File.Exists(project))
            throw new FileNotFoundException("The test project or its prebuilt assembly is missing.", project);
        var results = RootDirectory / "TestResults" / runId / lane / testProject;
        // 2026-11-25: Keep the TEST-SETTINGS-002 user32 probe on its native host without skipping in the other platform's gate.
        var platformFilter = OperatingSystem.IsWindows() ? "Platform!=Linux" : "Platform!=Windows";
        // 2026-11-27: Select real window tests for TEST-SETTINGS-002 only in an explicitly prepared native session.
        if (!string.Equals(Environment.GetEnvironmentVariable("BEETSMAN_TEST_NATIVE_DESKTOP"), "1", StringComparison.Ordinal))
            platformFilter += "&Category!=NativeDesktop";
        // 2026-11-30: TEST-PEERSYNC-001 requires a coordinated TestGroups run on both peers.
        if (classes is null)
            platformFilter += "&Category!=CrossMachine";
        platformFilter += networkOnly ? "&Category=NetworkIntegration" : "&Category!=NetworkIntegration";
        var filter = classes is null ? platformFilter :
            $"({string.Join('|', classes.Select(name => $"FullyQualifiedName~.{name}."))})&{platformFilter}";
        DotNetTest(settings =>
        {
            var configured = settings.SetProjectFile(project).SetResultsDirectory(results)
                .AddLoggers($"trx;LogFileName={testProject}.trx");
            return configured.SetFilter(filter);
        });

        var receipt = XDocument.Load(results / $"{testProject}.trx");
        var ns = receipt.Root!.Name.Namespace;
        var tests = receipt.Descendants(ns + "UnitTestResult").ToArray();
        if (tests.Length == 0 || tests.Any(test => !string.Equals((string?)test.Attribute("outcome"), "Passed", StringComparison.Ordinal)))
            throw new InvalidOperationException("The gate requires at least one test and zero failures or skips.");

        var executed = tests.Select(test => (string?)test.Attribute("testId")).ToHashSet(StringComparer.Ordinal);
        var testedClasses = receipt.Descendants(ns + "UnitTest")
            .Where(test => executed.Contains((string?)test.Attribute("id")))
            .Select(test => ((string?)test.Element(ns + "TestMethod")?.Attribute("className"))?.Split('.').Last())
            .ToHashSet(StringComparer.Ordinal);
        if (classes?.Any(name => !testedClasses.Contains(name)) == true)
            throw new InvalidOperationException("At least one requested test class did not execute.");
    }

    private static bool HasLanInterface() => System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces().Any(network =>
        network.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up && network.SupportsMulticast &&
        network.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Loopback &&
        network.GetIPProperties().UnicastAddresses.Any(address => address.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
            !System.Net.IPAddress.IsLoopback(address.Address)));

    private AbsolutePath TestProjectFile(string name) => RootDirectory / "tests" / name / $"{name}.csproj";
}
