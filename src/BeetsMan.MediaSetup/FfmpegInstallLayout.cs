namespace BeetsMan.MediaSetup;

/// <summary>Defines the package's fixed setup and managed runtime paths.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-runtime-capabilities and ac-wix-ffmpeg resolve the companion FFprobe beside the selected encoder.</remarks>
public static class FfmpegInstallLayout
{
    /// <summary>The setup directory under the selected application root.</summary>
    public const string SetupDirectoryName = "setup";

    /// <summary>The setup executable installed by the MSI.</summary>
    public const string SetupExecutableName = "BeetsMan.MediaSetup.Cli.exe";

    /// <summary>The fixed action name consumed by the setup executable.</summary>
    public const string InstallOperation = "install";

    /// <summary>Returns the path the desktop can independently probe after setup.</summary>
    public static string ManagedExecutable(string applicationRoot) =>
        Path.Combine(Path.GetFullPath(applicationRoot), "tools", "bin", "ffmpeg.exe");

    internal static string CompanionProbe(string executable) =>
        Path.Combine(Path.GetDirectoryName(executable)!,
            OperatingSystem.IsWindows() || string.Equals(Path.GetExtension(executable), ".exe", StringComparison.OrdinalIgnoreCase)
                ? "ffprobe.exe" : "ffprobe");

    /// <summary>Returns the candidate paths from the current Windows user's PATH.</summary>
    public static IEnumerable<string> WindowsPathCandidates(string? path)
    {
        foreach (var entry in (path ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var directory = entry.Trim('"');
            if (Path.IsPathFullyQualified(directory))
                yield return Path.Combine(directory, "ffmpeg.exe");
        }
    }

    internal static void EnsureLocalDirectories(string path)
    {
        for (var directory = new DirectoryInfo(path); directory is not null; directory = directory.Parent)
        {
            if (directory.LinkTarget is not null || directory.Exists && directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new FfmpegSetupFailure("ffmpeg-destination-redirected", "repair-setup-in-an-app-owned-directory");
        }
    }

    internal static void EnsureLocalFile(string path)
    {
        var file = new FileInfo(path);
        if (file.LinkTarget is not null || file.Exists && file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new FfmpegSetupFailure("ffmpeg-package-file-redirected", "run-setup-with-verified-manifest");
    }
}
