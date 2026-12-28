using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SoundFlow.Components;
using SoundFlow.Structs;
using static BeetsMan.Desktop.Adapters.Playback.WindowsCoreAudio;

namespace BeetsMan.Desktop.Adapters.Playback;

/// <summary>Renders the existing floating-point SoundFlow mixer to one Windows shared audio client.</summary>
/// <remarks>2026-12-27: Set RAW before initializing the Beets Man stream and require native Start success for FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
/// <remarks>2026-12-27: Keep Core Audio initialization, render calls and releases on a single native thread for TR-PLAYBACKPROFILE-ARCH-001#ac-contract.</remarks>
[SupportedOSPlatform("windows")]
internal sealed class WasapiPlaybackRenderStream : IWindowsPlaybackRenderStream
{
    private readonly AutoResetEvent dataReady = new(false);
    private readonly AutoResetEvent control = new(false);
    private readonly AutoResetEvent settled = new(false);
    private readonly ManualResetEvent finished = new(false);
    private readonly ManualResetEvent ending = new(false);
    private readonly Thread worker;
    private bool initialized;
    private bool startRequested;
    private int running;

    /// <summary>Starts the thread that owns the complete native client lifetime.</summary>
    private WasapiPlaybackRenderStream(string endpoint, bool raw, Mixer mixer, AudioFormat format)
    {
        EndpointId = endpoint;
        Raw = raw;
        worker = new Thread(() => Run(mixer, format)) { IsBackground = true, Name = "Beets Man WASAPI" };
        worker.Start();
    }

    /// <inheritdoc />
    public string EndpointId { get; }
    /// <inheritdoc />
    public string DisplayName { get; private set; } = "Windows default playback device";
    /// <inheritdoc />
    public Guid StreamId { get; } = Guid.NewGuid();
    /// <inheritdoc />
    public bool Raw { get; }
    /// <inheritdoc />
    public bool IsRunning => Volatile.Read(ref running) != 0;

    /// <summary>Reads the current default Windows multimedia render endpoint ID.</summary>
    internal static string? DefaultEndpoint()
    {
        try { return WithDefault((_, endpointId) => endpointId); }
        catch (COMException) { return null; }
    }

    /// <summary>Prepares a silent client on the captured endpoint with the mixer PCM format.</summary>
    internal static WasapiPlaybackRenderStream? Open(string endpoint, bool raw, Mixer mixer, AudioFormat format)
    {
        var stream = new WasapiPlaybackRenderStream(endpoint, raw, mixer, format);
        if (WaitHandle.WaitAny([stream.settled, stream.finished]) == 0 && stream.initialized)
            return stream;
        stream.Dispose();
        return null;
    }

    /// <inheritdoc />
    public bool Start() => ChangeRunning(start: true);

    /// <inheritdoc />
    public void Stop() => ChangeRunning(start: false);

    /// <summary>Waits for the native owner to complete the requested transition or retire the client.</summary>
    private bool ChangeRunning(bool start)
    {
        if (IsRunning == start)
            return IsRunning;
        startRequested = start;
        control.Set();
        return WaitHandle.WaitAny([settled, finished]) == 0 && IsRunning;
    }

    /// <summary>Resolves the captured endpoint on the worker before activating it.</summary>
    /// <remarks>2026-12-28: Open the exact route identity instead of resolving the system default a second time for FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
    private void Run(Mixer mixer, AudioFormat format)
    {
        try
        {
            WithEndpoint(EndpointId, device => Run(device, mixer, format));
        }
        catch (Exception exception) when (exception is COMException or InvalidOperationException)
        {
            // The control lane observes the retired client and opens an eligible replacement.
        }
        finally
        {
            Volatile.Write(ref running, 0);
            finished.Set();
        }
    }

    /// <summary>Sets stream properties and owns the audio client and render service until playback ends.</summary>
    private void Run(IMMDevice device, Mixer mixer, AudioFormat format)
    {
        var clientId = typeof(IAudioClient2).GUID;
        Check(device.Activate(ref clientId, ClsCtxAll, IntPtr.Zero, out var audioClient));
        object? renderClient = null;
        try
        {
            var audio = (IAudioClient2)audioClient;
            var options = new ClientProperties { Size = Marshal.SizeOf<ClientProperties>(), Category = Media, Options = Raw ? RawOption : 0 };
            Check(audio.SetClientProperties(ref options));
            var pcm = WaveFormat.Float(format.SampleRate, checked((short)format.Channels));
            Check(audio.Initialize(Shared, EventCallback | AutoConvertPcm | DefaultSrcQuality, TimeSpan.TicksPerMillisecond * 40,
                0, ref pcm, IntPtr.Zero));
            Check(audio.GetBufferSize(out var frames));
            Check(audio.SetEventHandle(dataReady.SafeWaitHandle.DangerousGetHandle()));
            var renderId = typeof(IAudioRenderClient).GUID;
            Check(audio.GetService(ref renderId, out renderClient));
            DisplayName = ReadFriendlyName(device);
            initialized = true;
            settled.Set();
            try { RenderLoop(audio, (IAudioRenderClient)renderClient, frames, mixer, format.Channels); }
            finally { audio.Stop(); }
        }
        finally
        {
            Release(renderClient);
            Release(audioClient);
        }
    }

    /// <summary>Serializes native start, stop and sample delivery on the client owner thread.</summary>
    private void RenderLoop(IAudioClient2 audio, IAudioRenderClient render, int frames, Mixer mixer, int channels)
    {
        WaitHandle[] events = [ending, control, dataReady];
        var samples = new float[checked(frames * channels)];
        for (var signal = WaitHandle.WaitAny(events); signal != 0; signal = WaitHandle.WaitAny(events))
        {
            if (signal == 1)
            {
                if (startRequested)
                {
                    dataReady.Reset();
                    Check(render.GetBuffer(frames, out _));
                    Check(render.ReleaseBuffer(frames, Silent));
                    Check(audio.Start());
                    Volatile.Write(ref running, 1);
                }
                else
                {
                    Check(audio.Stop());
                    Check(audio.Reset());
                    Volatile.Write(ref running, 0);
                }
                settled.Set();
            }
            else if (IsRunning)
            {
                Check(audio.GetCurrentPadding(out var padded));
                var available = frames - padded;
                if (available > 0)
                    RenderSamples(render, available, mixer, channels, samples);
            }
        }
    }

    /// <summary>Renders the bounded mix into the device buffer without any source or preference I/O.</summary>
    private static void RenderSamples(IAudioRenderClient render, int frames, Mixer mixer, int channels, float[] samples)
    {
        Check(render.GetBuffer(frames, out var destination));
        var length = frames * channels;
        try
        {
            var block = samples.AsSpan(0, length);
            block.Clear();
            mixer.Process(block, channels);
            Marshal.Copy(samples, 0, destination, length);
        }
        catch
        {
            render.ReleaseBuffer(frames, Silent);
            throw;
        }
        Check(render.ReleaseBuffer(frames, 0));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        ending.Set();
        worker.Join();
        dataReady.Dispose();
        control.Dispose();
        settled.Dispose();
        finished.Dispose();
        ending.Dispose();
    }
}
