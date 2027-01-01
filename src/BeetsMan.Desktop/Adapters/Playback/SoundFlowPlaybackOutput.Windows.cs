using System.Runtime.Versioning;
using BeetsMan.Desktop.Application.Playback;
using SoundFlow.Backends.MiniAudio;
using SoundFlow.Components;
using SoundFlow.Exceptions;
using SoundFlow.Structs;

namespace BeetsMan.Desktop.Adapters.Playback;

internal sealed partial class SoundFlowPlaybackOutput
{
    private readonly Lock renderLane = new();
    private PlaybackOutputProcessingPreference outputPreference;
    private Timer? routeMonitor;
    private (string? Endpoint, PlaybackOutputProcessingPreference Preference)? fallbackRoute;

    /// <inheritdoc />
    /// <remarks>2026-12-30: Publish a native output observation outside the render lock for TEST-PLAYBACKPROFILE-001#ac-live-output-proof-publication.</remarks>
    public event Action? OutputProcessingChanged;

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
            else
                return;
        }
        OutputProcessingChanged?.Invoke();
    }

    /// <inheritdoc />
    /// <remarks>2026-12-27: Read only proof emitted by the running stream at the proper durable revision under FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
    /// <remarks>2026-12-30: Read the initialized RAW client's failure against its running fallback for TEST-PLAYBACKPROFILE-001#ac-native-raw-failure-fallback.</remarks>
    public PlaybackOutputProcessingProof? ReadOutputProcessingProof(PlaybackOutputVerification attempt)
    {
        lock (renderLane)
            return graph?.Windows?.ReadProof(attempt);
    }

    /// <summary>Creates the Windows route over the existing mixer's sample format and starts the route watcher.</summary>
    /// <remarks>2026-12-27: Re-evaluate the active endpoint outside the render callback for FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
    /// <remarks>2027-01-01: Supply a read-only RAW eligibility check for TEST-PLAYBACKPROFILE-001#ac-raw-endpoint-crash-isolation.</remarks>
    /// <remarks>2027-01-01: Use the application mixer independently of any MiniAudio device.</remarks>
    [SupportedOSPlatform("windows")]
    private WindowsPlaybackRenderRoute CreateWindowsRoute(Mixer mixer, AudioFormat format)
    {
        routeMonitor ??= new Timer(_ => ObserveWindowsRoute(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        return new((endpoint, raw) => WasapiPlaybackRenderStream.Open(endpoint, raw, mixer, format),
            WindowsRawEndpointCompatibility.SupportsRaw);
    }

    /// <summary>Signals when the active endpoint, app stream, or route proof has changed.</summary>
    /// <remarks>2026-12-30: Hand native route updates to the desktop control loop for TEST-PLAYBACKPROFILE-001#ac-live-output-proof-publication.</remarks>
    private void ObserveWindowsRoute()
    {
        bool changed;
        lock (renderLane)
        {
            if (disposed || graph?.Windows is not { } windows)
                return;
            var before = windows.Read();
            var previousFallback = fallbackRoute;
            RefreshWindowsRoute(graph);
            changed = before != windows.Read() || previousFallback != fallbackRoute;
        }
        if (changed)
            OutputProcessingChanged?.Invoke();
    }

    /// <summary>Transfers exclusive ownership of the mixer, with conventional output as a fallback.</summary>
    /// <remarks>2026-12-27: Resume the same decks and positions across output changes for FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
    /// <remarks>2026-12-28: Keep the system default as the normal selector during native endpoint handoff verification.</remarks>
    /// <remarks>2027-01-01: Open MiniAudio only as an ordinary fallback for the default endpoint.</remarks>
    private void RefreshWindowsRoute(OutputGraph output)
    {
        if (!OperatingSystem.IsWindows() || output.Windows is not { } windows || output.WindowsMixer is not { } mixer)
            return;
        var defaultEndpoint = WasapiPlaybackRenderStream.DefaultEndpoint();
        var endpoint = readWindowsEndpoint?.Invoke() ?? defaultEndpoint;
        if (output.Device?.IsRunning == true && fallbackRoute is { } fallback &&
            string.Equals(fallback.Endpoint, endpoint, StringComparison.Ordinal) && fallback.Preference == outputPreference)
            return;
        try
        {
            fallbackRoute = null;
            output.RetireWindowsFallback();
            if (windows.Apply(endpoint, outputPreference))
                return;
            if (!string.Equals(endpoint, defaultEndpoint, StringComparison.Ordinal))
                return;
            var device = OpenPlaybackDevice(output.Engine);
            output.Device = device;
            device.MasterMixer.AddComponent(mixer);
            device.Start();
            output.StreamId = Guid.NewGuid();
            fallbackRoute = (endpoint, outputPreference);
        }
        catch (Exception error) when (error is BackendException or MiniaudioException or InvalidOperationException)
        {
            // Retry when a usable endpoint appears and publish no proof while output is unavailable.
        }
    }
}
