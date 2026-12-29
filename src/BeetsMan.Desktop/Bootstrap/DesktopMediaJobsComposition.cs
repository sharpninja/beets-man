using System.Collections.Immutable;
using BeetsMan.Desktop.Adapters.MediaJobs;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaJobs;
using BeetsMan.Desktop.Application.MetadataProviders;
using BeetsMan.MediaSetup;

namespace BeetsMan.Desktop.Bootstrap;

public sealed partial class DesktopStartup
{
    /// <summary>Binds native media sources, the common provider and the desktop-local job repository.</summary>
    /// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract connects both desktop compositions before the ViewModels use the commands.</remarks>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag reuses the same checked published media draft for native intake.</remarks>
    private MediaJobCoordinator RegisterMediaJobs(RequestDispatcher.Builder routes, LiteDbDesktopPlaylistStore store, IMetadataLookup metadata,
        string databasePath, IAudioDiscReader reader)
    {
        var discovery = new FfmpegRuntimeDiscovery(new FfmpegProcessProbe());
        var runtime = new FfmpegMediaFileWorker(discovery, EnumerateFfmpegCandidates().ToArray(), recoveryLog);
        var jobs = new MediaJobCoordinator(reader, runtime, store, metadata, Path.GetDirectoryName(Path.GetFullPath(databasePath))!,
            recoveryLog, new NativeDiscPublicationFiles());
        jobs.Register(routes);
        return jobs;
    }

    /// <summary>Provides the same native reader for disc playback and intake.</summary>
    /// <remarks>2026-12-29: Bind native drive selection for FR-PLAYQUEUE-001#ac-cd-album-mode.</remarks>
    private static IAudioDiscReader CreateAudioDiscReader() => OperatingSystem.IsWindows() ? new WindowsAudioDiscReader() :
        OperatingSystem.IsLinux() ? new LinuxAudioDiscReader() : new UnsupportedAudioDiscReader();

    /// <summary>Provides only absolute FFmpeg candidates, preferring the user's installed runtime on Windows.</summary>
    /// <remarks>2026-12-27: Reuse the verified candidate search for FR-PLAYBACKPROFILE-001#ac-loudness.</remarks>
    internal static IEnumerable<string> EnumerateFfmpegCandidates()
    {
        var path = Environment.GetEnvironmentVariable("PATH");
        if (OperatingSystem.IsWindows())
        {
            foreach (var candidate in FfmpegInstallLayout.WindowsPathCandidates(path))
                yield return candidate;
            yield return FfmpegInstallLayout.ManagedExecutable(AppContext.BaseDirectory);
            yield break;
        }

        foreach (var entry in (path ?? string.Empty).Split(Path.PathSeparator,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (Path.IsPathFullyQualified(entry))
                yield return Path.Combine(entry, "ffmpeg");
    }

    /// <summary>Reports the ordinary unavailable result on unsupported optical hosts.</summary>
    private sealed class UnsupportedAudioDiscReader : IAudioDiscReader
    {
        public ValueTask<ImmutableArray<AudioDiscDevice>> ListAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(ImmutableArray<AudioDiscDevice>.Empty);

        public ValueTask<Outcome<IAudioDiscSession>> OpenAsync(string deviceId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<Outcome<IAudioDiscSession>>(new Outcome<IAudioDiscSession>.DependencyFailure("disc-reader-unsupported", false));
    }
}
