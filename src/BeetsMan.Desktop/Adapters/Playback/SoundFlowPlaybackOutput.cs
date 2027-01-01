using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Bootstrap;
using SoundFlow.Abstracts;
using SoundFlow.Abstracts.Devices;
using SoundFlow.Backends.MiniAudio;
using SoundFlow.Components;
using SoundFlow.Exceptions;
using SoundFlow.Structs;

namespace BeetsMan.Desktop.Adapters.Playback;

/// <summary>Routes the desktop's SoundFlow decks through the default system playback device.</summary>
/// <remarks>2026-11-25: Initialize native output on first use and release it after checkpointing for FR-PLAYER-001#ac-transport and ac-resume-playback-after-restart.</remarks>
/// <remarks>2026-11-25: Retain mixer controls before creating the system output for FR-PLAYER-001#ac-mix.</remarks>
/// <remarks>2026-11-26: Exercise native-engine initialization failures for FR-PLAYER-001#ac-transport and FR-CLI-001#ac-switch.</remarks>
/// <remarks>2026-11-30: Prepare selected shared media for TR-PEERSYNC-ARCH-001#ac-scoped-effects.</remarks>
/// <remarks>2026-12-27: Share the native playback mixer between Windows output routes for FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
/// <remarks>2026-12-28: Allow the native endpoint observer to exercise route changes under TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
/// <remarks>2027-01-01: Start Windows audio on the selected renderer without first opening the MiniAudio default device for TEST-PLAYBACKPROFILE-001#ac-windows-selected-renderer-startup.</remarks>
internal sealed partial class SoundFlowPlaybackOutput(LiteDbCatalogReader catalog, Func<MiniAudioEngine>? createEngine = null,
    IPlaybackLoudnessAnalyzer? analysis = null, Func<string?>? readWindowsEndpoint = null,
    Func<MiniAudioEngine, AudioPlaybackDevice>? initializeDevice = null) : IDesktopPlaybackOutput, IPlaybackMixTarget, IPlaybackVisualizationSource,
    IPlaybackPolicyFileTarget, IPlaybackOccurrenceTarget, IPlaybackRecordingTarget, IPlaybackOutputProcessingProofSource, IPlaybackEqualizerReadback,
    IPlaybackOutputChangeSource,
    IPlaybackLevelingReadback, INativePlaybackLevelingTarget, IOpticalPlaybackTarget
{
    private OutputGraph? graph;
    private PlaybackMixSettings initialMix = PlaybackMixSettings.Default;
    private bool disposed;

    /// <inheritdoc />
    public Task<Outcome<DeckState>> ChangeAsync(DeckId deck, Guid trackId, TimeSpan? position, TransportStatus status, CancellationToken token) =>
        UseAsync(output => output.ChangeAsync(deck, trackId, position, status, token), token);

    /// <inheritdoc />
    public Task<Outcome<DeckState>> PrepareOccurrenceAsync(DeckId deck, Guid track, Guid? albumContext, TimeSpan position,
        TransportStatus status, CancellationToken token) =>
        UseAsync(output => output.PrepareOccurrenceAsync(deck, track, albumContext, position, status, token), token);

    /// <inheritdoc />
    public Task<Outcome<DeckState>> PrepareRecordingAsync(DeckId deck, QueueEntry occurrence, RecordingVersionCandidate recording,
        TimeSpan position, TransportStatus status, CancellationToken token) =>
        UseAsync(output => output.PrepareRecordingAsync(deck, occurrence, recording, position, status, token), token);

    /// <inheritdoc />
    public AppliedPlaybackEqualizer? ReadAppliedEqualizer() => Volatile.Read(ref graph)?.Decks.ReadAppliedEqualizer();

    /// <inheritdoc />
    /// <remarks>2026-12-27: Project the current mixer's requested and applied gain for FR-PLAYBACKPROFILE-001#ac-loudness.</remarks>
    public AppliedPlaybackLeveling? ReadAppliedLeveling() => Volatile.Read(ref graph)?.Decks.ReadAppliedLeveling();

    /// <inheritdoc />
    /// <remarks>2026-12-28: Deliver accepted leveling to this output without initializing a new device for FR-PLAYBACKPROFILE-001#ac-loudness.</remarks>
    public Task ApplyLevelingAsync(NativePlaybackPolicy accepted)
    {
        SoundFlowDecks? decks;
        lock (renderLane)
            decks = graph?.Decks;
        return decks?.ApplyLevelingAsync(accepted) ?? Task.CompletedTask;
    }

    /// <inheritdoc />
    public TimeSpan? ReadPreparedCrossfadeOffset(DeckId deck, Guid track) =>
        Volatile.Read(ref graph)?.Transport.ReadPreparedCrossfadeOffset(deck, track);

    /// <inheritdoc />
    public Task<Outcome<DeckState>> PrepareFileAsync(DeckId deck, Guid track, string path, TimeSpan position, TransportStatus status,
        CancellationToken token) => UseAsync(output => output.PrepareFileAsync(deck, track, path, position, status, token), token);

    /// <inheritdoc />
    /// <remarks>2026-12-29: Reuse the system mixer for FR-PLAYQUEUE-001#ac-cd-album-mode.</remarks>
    public Task<Outcome<DeckState>> PrepareOpticalAsync(DeckId deck, Guid track, Stream stream, TimeSpan position,
        TransportStatus status, CancellationToken token) =>
        UseAsync(output => output.PrepareOpticalAsync(deck, track, stream, position, status, token), token);

    /// <inheritdoc />
    /// <remarks>2026-12-27: Forward the already-resolved Direct media and settings to the normal native deck for FR-PLAYBACKPROFILE-001#ac-loudness.</remarks>
    public Task<Outcome<DeckState>> PrepareFileWithPolicyAsync(DeckId deck, Guid track, string path, TimeSpan position,
        TransportStatus status, ResolvedNativePlaybackPolicy policy, CancellationToken token) =>
        UseAsync(output => output.PrepareFileWithPolicyAsync(deck, track, path, position, status, policy, token), token);

    /// <inheritdoc />
    /// <remarks>2026-12-27: Report the live MiniAudio stream without inferring app-stream bypass from the device name or route for FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
    public PlaybackOutputEndpoint? ReadOutputEndpoint()
    {
        lock (renderLane)
        {
            var active = graph;
            if (active?.Windows?.Read() is { } windows)
                return windows.Endpoint;
            if (active is not { Device.IsRunning: true, Device.Info: { } info } || info.Id == IntPtr.Zero)
                return null;
            return new(active.Engine.ActiveBackend.ToString(), info.Id.ToInt64().ToString("X", System.Globalization.CultureInfo.InvariantCulture),
                active.StreamId, info.Name, false);
        }
    }

    /// <inheritdoc />
    public Task<Outcome<DeckState>> ReadAsync(DeckId deck, Guid trackId, CancellationToken token) =>
        UseAsync(output => output.ReadAsync(deck, trackId, token), token);

    /// <inheritdoc />
    public Task<Outcome<DeckState>> SeekAsync(DeckId deck, Guid trackId, TimeSpan position, CancellationToken token) =>
        UseAsync(output => output.SeekAsync(deck, trackId, position, token), token);

    /// <inheritdoc />
    /// <remarks>2026-11-25: Expose FR-PLAYER-001#ac-modes telemetry without initializing the device for a read.</remarks>
    public PlaybackVisualizationFrame? ReadLatest(long afterSequence) =>
        Volatile.Read(ref graph)?.Visualization.ReadLatest(afterSequence);

    /// <inheritdoc />
    public Task<Outcome<bool>> ApplyMixAsync(PlaybackMixSettings settings, bool abandonAutomaticFade, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (token.IsCancellationRequested)
            return Task.FromResult<Outcome<bool>>(new Outcome<bool>.Cancelled());
        if (graph is { } active)
            return active.Transport.ApplyMixAsync(settings, abandonAutomaticFade, token);
        if (!settings.IsValid())
            return Task.FromResult<Outcome<bool>>(new Outcome<bool>.Invalid([new("invalid-audio-mix")]));
        initialMix = settings;
        return Task.FromResult<Outcome<bool>>(new Outcome<bool>.Success(true));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (renderLane)
        {
            if (disposed)
                return;
            disposed = true;
            routeMonitor?.Dispose();
            graph?.Dispose();
            graph = null;
        }
    }

    private Task<Outcome<DeckState>> UseAsync(Func<SoundFlowPlaybackTransport, Task<Outcome<DeckState>>> operation, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (token.IsCancellationRequested)
            return Task.FromResult<Outcome<DeckState>>(new Outcome<DeckState>.Cancelled());
        OutputGraph active;
        bool created;
        try
        {
            lock (renderLane)
            {
                created = graph is null;
                active = graph ??= CreateGraph();
            }
        }
        catch (Exception exception) when (exception is BackendException or MiniaudioException or DllNotFoundException or
            EntryPointNotFoundException or BadImageFormatException or InvalidOperationException)
        {
            return Task.FromResult<Outcome<DeckState>>(new Outcome<DeckState>.DependencyFailure("audio-output-unavailable", true));
        }
        if (created)
            OutputProcessingChanged?.Invoke();
        return operation(active.Transport);
    }

    /// <summary>Starts the desktop mixer and native device with the same floating-point PCM format.</summary>
    /// <remarks>2026-11-26: Preserve clean native playback and master gain for FR-PLAYER-001#ac-transport and ac-mix.</remarks>
    /// <remarks>2027-01-01: Give WASAPI an app-owned mixer for TEST-PLAYBACKPROFILE-001#ac-windows-selected-renderer-startup.</remarks>
    private OutputGraph CreateGraph()
    {
        var engine = (createEngine ?? SoundFlowDecks.CreateEngine)();
        AudioPlaybackDevice? device = null;
        SoundFlowDecks? decks = null;
        WindowsPlaybackRenderRoute? windows = null;
        Mixer? windowsMixer = null;
        try
        {
            var format = AudioFormat.DvdHq;
            Mixer mixer;
            if (OperatingSystem.IsWindows())
            {
                mixer = windowsMixer = new Mixer(engine, format, isMasterMixer: false);
                windows = CreateWindowsRoute(mixer, format);
            }
            else
            {
                device = OpenPlaybackDevice(engine);
                format = device.Format;
                mixer = device.MasterMixer;
            }
            decks = new SoundFlowDecks(engine, mixer, format, static () => { }, initialMix, analysis);
            var visualization = new SoundFlowVisualizationCapture(format);
            mixer.AddAnalyzer(visualization);
            var output = new OutputGraph(engine, decks, new(catalog, decks, analysis), visualization, windows, windowsMixer)
            {
                Device = device
            };
            if (windows is null)
                device!.Start();
            else
            {
                RefreshWindowsRoute(output);
                device = output.Device;
                if (device?.IsRunning != true && windows.Read() is null)
                    throw new InvalidOperationException("The default audio output could not be started.");
            }
            return output;
        }
        catch
        {
            try { windows?.Dispose(); }
            finally { Release(engine, device, decks, windowsMixer); }
            throw;
        }
    }

    /// <summary>Opens the legacy system device for non-Windows playback or Windows fallback.</summary>
    /// <remarks>2027-01-01: Defer Windows device opening for TEST-PLAYBACKPROFILE-001#ac-windows-selected-renderer-startup.</remarks>
    private AudioPlaybackDevice OpenPlaybackDevice(MiniAudioEngine engine) =>
        initializeDevice?.Invoke(engine) ?? engine.InitializePlaybackDevice(null, AudioFormat.DvdHq);

    /// <summary>Releases playback consumers before disposing the application mixer and its engine.</summary>
    private static void Release(AudioEngine engine, AudioPlaybackDevice? device, SoundFlowDecks? decks, Mixer? windowsMixer)
    {
        try { device?.Stop(); }
        finally
        {
            try { decks?.Dispose(); }
            finally
            {
                try { DisposeDevice(device, windowsMixer); }
                finally
                {
                    try { windowsMixer?.Dispose(); }
                    finally { engine.Dispose(); }
                }
            }
        }
    }

    /// <summary>Detaches the Windows mixer before the fallback device disposes its components.</summary>
    private static void DisposeDevice(AudioPlaybackDevice? device, Mixer? windowsMixer)
    {
        if (device is null)
            return;
        try
        {
            if (windowsMixer is not null)
                device.MasterMixer.RemoveComponent(windowsMixer);
        }
        finally { device.Dispose(); }
    }

    /// <summary>Owns the deck graph and renderers through the lifetime of one native player.</summary>
    /// <remarks>2026-12-27: Release consumers before their shared SoundFlow mixer for FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
    /// <remarks>2027-01-01: The Windows mixer survives renderer and fallback device changes for TEST-PLAYBACKPROFILE-001#ac-windows-selected-renderer-startup.</remarks>
    private sealed record OutputGraph(MiniAudioEngine Engine, SoundFlowDecks Decks, SoundFlowPlaybackTransport Transport,
        SoundFlowVisualizationCapture Visualization, WindowsPlaybackRenderRoute? Windows, Mixer? WindowsMixer) : IDisposable
    {
        /// <summary>Gets or sets the legacy playback device when one is open.</summary>
        internal AudioPlaybackDevice? Device { get; set; }
        internal Guid StreamId { get; set; } = Guid.NewGuid();

        /// <summary>Stops the fallback renderer and leaves the shared Windows mixer intact.</summary>
        internal void RetireWindowsFallback()
        {
            var previous = Device;
            Device = null;
            try { previous?.Stop(); }
            finally { DisposeDevice(previous, WindowsMixer); }
        }

        /// <inheritdoc />
        public void Dispose()
        {
            try { Windows?.Dispose(); }
            finally { Release(Engine, Device, Decks, WindowsMixer); }
        }
    }
}
