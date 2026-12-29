using System.IO.Compression;
using Nuke.Common;
using Nuke.Common.IO;
using Nuke.Common.Tools.DotNet;
using static Nuke.Common.Tools.DotNet.DotNetTasks;

namespace BeetsMan.BuildAutomation;

internal sealed partial class Build
{
    [Parameter("Directory for a staged YouTube plugin archive", Name = "video-plugin-artifacts")]
    private readonly string? videoPluginArtifacts = null;

    /// <summary>Stages the same opt-in worker archive shipped alongside the desktop.</summary>
    /// <remarks>2026-12-29: Package the registered provider for FR-MUSICVIDEO-001#ac-video-choice.</remarks>
    private Target PackageYouTubePlugin => target => target.Executes(() =>
        StageYouTubePlugin(videoPluginArtifacts ?? throw new InvalidOperationException("Specify --video-plugin-artifacts.")));

    /// <summary>Publishes a platform-neutral worker and packs it for the existing local installer.</summary>
    /// <remarks>2026-12-29: Keep installation separate from trust and enablement for FR-PLUGINS-001#ac-manage.</remarks>
    private void StageYouTubePlugin(string output)
    {
        var destination = Path.GetFullPath(output);
        Directory.CreateDirectory(destination);
        const string archiveName = "BeetsMan.YouTube.zip";
        var project = RootDirectory / "src" / "BeetsMan.Plugin.YouTube" / "BeetsMan.Plugin.YouTube.csproj";
        var staging = Path.Combine(destination, ".youtube-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            DotNetPublish(settings => settings.SetProject(project).SetConfiguration("Release").SetSelfContained(false)
                .SetProperty("UseAppHost", "false").SetProperty("ArtifactsPath", Path.Combine(staging, "build"))
                .SetOutput(Path.Combine(staging, "publish")));
            var archive = Path.Combine(staging, archiveName);
            ZipFile.CreateFromDirectory(Path.Combine(staging, "publish"), archive);
            File.Copy(archive, Path.Combine(destination, archiveName), overwrite: true);
        }
        finally
        {
            Directory.Delete(staging, recursive: true);
        }
    }
}
