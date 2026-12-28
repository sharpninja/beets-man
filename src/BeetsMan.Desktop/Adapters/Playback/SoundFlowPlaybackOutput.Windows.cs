using System.Runtime.Versioning;
using BeetsMan.Desktop.Application.Playback;
using SoundFlow.Abstracts.Devices;
using SoundFlow.Backends.MiniAudio;
using SoundFlow.Exceptions;

namespace BeetsMan.Desktop.Adapters.Playback;

internal sealed partial class SoundFlowPlaybackOutput
{
    private readonly Lock renderLane = new();
    private PlaybackOutputProcessingPreference outputPreference;
    private Timer? routeMonitor;
    private (string? Endpoint, PlaybackOutputProcessingPreference Preference)? fallbackRoute;

    /// <summary>Accepts the newest persisted app-local request without opening an idle playback graph.</summary>
    /// <remarks>2026-12-27: Change only the application's render stream for FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
    internal void ApplyOutputPreference(PlaybackOutputProcessingPreference preference)
    {
        lock (renderLane)
        {
            if (disposed || preference.Revision < outputPreference.Revision || preference == outputPreference)
                return;
            outputPreference = preference;
            if (graph?.Windows is not null)
                RefreshWindowsRoute(graph);
        }
    }

    /// <inheritdoc />
    /// <remarks>2026-12-27: Read only proof emitted by the running stream at the proper durable revision under FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
    public PlaybackOutputProcessingProof? ReadOutputProcessingProof(PlaybackOutputVerification attempt)
    {
        lock (renderLane)
        {
            if (graph?.Windows?.Read() is not { } actual || actual.VerifiedRevision != attempt.PreferenceRevision ||
                actual.Endpoint.StreamId != attempt.Endpoint.StreamId ||
                !string.Equals(actual.Endpoint.EndpointId, attempt.Endpoint.EndpointId, StringComparison.Ordinal) ||
                !string.Equals(actual.Endpoint.BackendId, attempt.Endpoint.BackendId, StringComparison.Ordinal))
                return null;
            return new(attempt, true);
        }
    }

    /// <summary>Creates the Windows route over the existing mixer's sample format and starts the route watcher.</summary>
    /// <remarks>2026-12-27: Re-evaluate the active endpoint outside the render callback for FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
    [SupportedOSPlatform("windows")]
    private WindowsPlaybackRenderRoute CreateWindowsRoute(AudioPlaybackDevice device)
    {
        routeMonitor ??= new Timer(_ =>
        {
            lock (renderLane)
            {
                if (!disposed && graph?.Windows is not null)
                    RefreshWindowsRoute(graph);
            }
        }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        return new((endpoint, raw) => WasapiPlaybackRenderStream.Open(endpoint, raw, device.MasterMixer, device.Format));
    }

    /// <summary>Transfers exclusive ownership of the mixer, with conventional output as a fallback.</summary>
    /// <remarks>2026-12-27: Resume the same decks and positions across output changes for FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
    /// <remarks>2026-12-28: Keep the system default as the normal selector during native endpoint handoff verification.</remarks>
    private void RefreshWindowsRoute(OutputGraph output)
    {
        if (!OperatingSystem.IsWindows() || output.Windows is not { } windows)
            return;
        var endpoint = readWindowsEndpoint?.Invoke() ?? WasapiPlaybackRenderStream.DefaultEndpoint();
        if (output.Device.IsRunning && fallbackRoute is { } fallback &&
            string.Equals(fallback.Endpoint, endpoint, StringComparison.Ordinal) && fallback.Preference == outputPreference)
            return;
        try
        {
            if (output.Device.IsRunning)
                output.Device.Stop();
            if (windows.Apply(endpoint, outputPreference))
            {
                fallbackRoute = null;
                return;
            }
            output.Device.Start();
            output.StreamId = Guid.NewGuid();
            fallbackRoute = (endpoint, outputPreference);
        }
        catch (Exception error) when (error is BackendException or MiniaudioException or InvalidOperationException)
        {
            // Retry when a usable endpoint appears and publish no proof while output is unavailable.
        }
    }
}
