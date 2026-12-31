using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SoundFlow.Enums;
using SoundFlow.Interfaces;
using SoundFlow.Metadata.Models;
using SoundFlow.Structs;

namespace BeetsMan.Desktop.Adapters.Playback;

/// <summary>Prepares floating-point frames in the mixer format before the render callback reads them.</summary>
/// <remarks>2026-11-26: Preserve source duration, pitch, channel placement and audible gain for FR-PLAYER-001#ac-transport and ac-mix.</remarks>
/// <remarks>2026-12-27: Keep decoder and source operations off the callback for TEST-PLAYBACKPROFILE-001#ac-callback-source-isolation.</remarks>
internal sealed class MixerAudioProvider : ISoundDataProvider
{
    private readonly Lock sourceGate = new();
    private readonly CancellationTokenSource stopping = new();
    private readonly ISoundDecoder decoder;
    private readonly Stream stream;
    private readonly int channels;
    private readonly int capacity;
    private readonly int blockSize;
    private readonly ISampleProvider decodedChannels;
    private readonly Task producer;
    private ISampleProvider output;
    private SampleWindow window;
    private int disposed;

    /// <summary>Owns the decoder and stream and preserves independently detected file duration when available.</summary>
    internal MixerAudioProvider(ISoundDecoder decoder, Stream stream, SoundFormatInfo? metadata, AudioFormat mixer)
    {
        if (decoder.Channels <= 0 || decoder.SampleRate <= 0)
            throw new InvalidDataException("The decoder did not supply a usable audio format.");
        this.decoder = decoder;
        this.stream = stream;
        channels = mixer.Channels;
        SampleRate = mixer.SampleRate;
        CanSeek = stream.CanSeek;
        blockSize = Math.Max(SampleRate / 20, 1) * channels;
        capacity = checked(40 * blockSize);
        FormatInfo = metadata;
        var decoderSeconds = (double)decoder.Length / decoder.Channels / decoder.SampleRate;
        var seconds = Math.Max(0, Math.Max(decoderSeconds, metadata?.Duration.TotalSeconds ?? 0));
        Length = (int)Math.Min(Math.Round(seconds * SampleRate), int.MaxValue / channels) * channels;
        var input = new DecoderSamples(decoder);
        decodedChannels = decoder.Channels == channels
            ? input
            : new ChannelMixerSampleProvider(input, ChannelGains(decoder.Channels, channels));
        output = CreateOutput();
        window = new(capacity, 0);
        try
        {
            Prime(window);
            producer = Task.Run(ProduceAsync);
        }
        catch
        {
            stopping.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public int Position => Volatile.Read(ref window).Position;
    /// <inheritdoc />
    public int Length { get; }
    /// <inheritdoc />
    public bool CanSeek { get; }
    /// <inheritdoc />
    public SampleFormat SampleFormat => SampleFormat.F32;
    /// <inheritdoc />
    public int SampleRate { get; }
    /// <inheritdoc />
    public bool IsDisposed => Volatile.Read(ref disposed) != 0;
    /// <inheritdoc />
    public SoundFormatInfo? FormatInfo { get; }
    /// <inheritdoc />
    public event EventHandler<EventArgs>? EndOfStreamReached;
    /// <inheritdoc />
    public event EventHandler<PositionChangedEventArgs>? PositionChanged;

    /// <summary>Reads prepared frames without waiting for the source. Underrun silence does not advance source position.</summary>
    public int ReadBytes(Span<float> buffer)
    {
        if (IsDisposed || buffer.Length < channels)
            return 0;

        var frames = buffer[..(buffer.Length / channels * channels)];
        var current = Volatile.Read(ref window);
        var completed = current.Completed;
        var count = current.Take(frames);
        if (!ReferenceEquals(current, Volatile.Read(ref window)))
        {
            frames.Clear();
            return frames.Length;
        }

        if (count > 0)
            PositionChanged?.Invoke(this, new PositionChangedEventArgs(current.Position));
        else if (completed && !current.Failed && current.TrySignalEnd())
            EndOfStreamReached?.Invoke(this, EventArgs.Empty);

        if (completed || count == frames.Length)
            return count;
        frames[count..].Clear();
        return frames.Length;
    }

    /// <summary>Seeks on the control path and publishes a new source buffer only after it is prepared.</summary>
    public void Seek(int sampleOffset)
    {
        lock (sourceGate)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            ArgumentOutOfRangeException.ThrowIfNegative(sampleOffset);
            var sourceFrame = (long)(sampleOffset / channels) * decoder.SampleRate / SampleRate;
            try
            {
                if (!decoder.Seek(checked((int)(sourceFrame * decoder.Channels))))
                    throw new IOException("The audio decoder could not seek to the requested time.");
                output = CreateOutput();
                var next = new SampleWindow(capacity, sampleOffset / channels * channels);
                Prime(next);
                Volatile.Write(ref window, next);
            }
            catch
            {
                window.Complete(failed: true);
                throw;
            }
        }
        PositionChanged?.Invoke(this, new PositionChangedEventArgs(Position));
    }

    /// <summary>Stops the source worker and releases the decoder and stream off the render path.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        stopping.Cancel();
        try { producer.GetAwaiter().GetResult(); }
        finally
        {
            lock (sourceGate)
            {
                stopping.Dispose();
                try { decoder.Dispose(); }
                finally { stream.Dispose(); }
            }
        }
    }

    /// <summary>Reports a decoder failure separately from natural end of stream.</summary>
    internal bool SourceFailed => Volatile.Read(ref window).Failed;

    /// <summary>Reports whether the producer has finished the current source generation.</summary>
    internal bool SourceCompleted => Volatile.Read(ref window).Completed;

    /// <summary>Indicates that the render path has consumed the completed source.</summary>
    /// <remarks>2026-12-30: Distinguish media exhaustion from queued decoded frames for FR-PLAYBACKPROFILE-001#ac-crossfade-offset.</remarks>
    internal bool SourceDrained => Volatile.Read(ref window).Drained;

    /// <summary>Refills prepared frames without involving the callback in decoding or source synchronization.</summary>
    private async Task ProduceAsync()
    {
        var token = stopping.Token;
        while (!token.IsCancellationRequested)
        {
            var refill = false;
            lock (sourceGate)
            {
                var current = window;
                if (!IsDisposed && !current.Completed && current.Space >= blockSize)
                {
                    try { refill = Fill(current) > 0; }
                    catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or NotSupportedException)
                    {
                        current.Complete(failed: true);
                    }
                }
            }
            if (!refill)
            {
                try { await Task.Delay(SourceCompleted ? 50 : 10, token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            }
        }
    }

    /// <summary>Primes up to a quarter second of source frames before exposing the generation to the mixer.</summary>
    /// <remarks>2026-12-27: Preserve AAC seek warmup and ready-state audio for TEST-PLAYBACKPROFILE-001#ac-callback-source-isolation.</remarks>
    private void Prime(SampleWindow current)
    {
        for (var block = 0; block < 5; block++)
        {
            if (Fill(current) < blockSize)
                break;
        }
    }

    /// <summary>Produces a whole-frame block and publishes it after decoding and resampling finish.</summary>
    private int Fill(SampleWindow current)
    {
        var input = current.Prepare(blockSize);
        var count = output.Read(input);
        if (count == 0)
        {
            current.Complete(failed: false);
            return 0;
        }
        if (count < 0 || count > input.Length || count % channels != 0)
            throw new IOException("The decoder returned an invalid mixer frame count.");
        current.Publish(count);
        return count;
    }

    /// <summary>Exchanges prepared samples between the single source producer and the single render consumer.</summary>
    private sealed class SampleWindow(int capacity, int start)
    {
        private readonly float[] samples = new float[capacity];
        private long written;
        private long consumed;
        private int completion;
        private int signaled;

        internal int Position => (int)Math.Min(start + Volatile.Read(ref consumed), int.MaxValue);
        internal int Space => capacity - (int)(written - Volatile.Read(ref consumed));
        internal bool Completed => Volatile.Read(ref completion) != 0;
        internal bool Failed => Volatile.Read(ref completion) == 2;
        /// <summary>Checks producer completion and the render position in this buffer generation.</summary>
        /// <remarks>2026-12-30: Keep EOF evidence tied to the prepared seek position for FR-PLAYBACKPROFILE-001#ac-crossfade-offset.</remarks>
        internal bool Drained => Volatile.Read(ref completion) == 1 && Volatile.Read(ref written) == Volatile.Read(ref consumed);
        internal void Complete(bool failed) => Volatile.Write(ref completion, failed ? 2 : 1);
        internal bool TrySignalEnd() => Interlocked.Exchange(ref signaled, 1) == 0;

        internal Span<float> Prepare(int count)
        {
            var index = (int)(written % capacity);
            return samples.AsSpan(index, Math.Min(count, capacity - index));
        }

        internal void Publish(int count) => Volatile.Write(ref written, written + count);

        internal int Take(Span<float> output)
        {
            var count = (int)Math.Min(output.Length, Volatile.Read(ref written) - consumed);
            var index = (int)(consumed % capacity);
            var first = Math.Min(count, capacity - index);
            samples.AsSpan(index, first).CopyTo(output);
            samples.AsSpan(0, count - first).CopyTo(output[first..]);
            Volatile.Write(ref consumed, consumed + count);
            return count;
        }
    }

    /// <summary>Uses a streaming, filtered resampler only when the decoder rate differs.</summary>
    private ISampleProvider CreateOutput() => decodedChannels.WaveFormat.SampleRate == SampleRate
        ? decodedChannels
        : new WdlResamplingSampleProvider(decodedChannels, SampleRate);

    /// <summary>Retains left and right placement, copies mono, and folds extra channels at bounded gain.</summary>
    private static float[,] ChannelGains(int inputs, int outputs)
    {
        if (inputs == 1 && outputs == 2)
            return ChannelMixMatrix.MonoToStereo;
        if (inputs == 2 && outputs == 1)
            return ChannelMixMatrix.StereoToMono;

        var gains = new float[inputs, outputs];
        if (inputs < outputs)
        {
            for (var channel = 0; channel < inputs; channel++)
                gains[channel, channel] = 1;
        }
        else
        {
            var extra = inputs - outputs;
            var direct = outputs == 1 ? 0f : 0.5f;
            var shared = (1f - direct) / (outputs == 1 ? inputs : extra);
            for (var outputChannel = 0; outputChannel < outputs; outputChannel++)
            {
                gains[outputChannel, outputChannel] = outputs == 1 ? shared : direct;
                for (var extraChannel = outputs; extraChannel < inputs; extraChannel++)
                    gains[extraChannel, outputChannel] = shared;
            }
        }
        return gains;
    }

    /// <summary>Exposes the source decoder's interleaved float samples and actual format.</summary>
    private sealed class DecoderSamples(ISoundDecoder decoder) : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(decoder.SampleRate, decoder.Channels);
        public int Read(Span<float> buffer) => buffer.IsEmpty ? 0 : decoder.Decode(buffer);
    }
}
