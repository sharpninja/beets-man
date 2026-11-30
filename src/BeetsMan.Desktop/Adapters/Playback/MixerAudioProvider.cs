using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SoundFlow.Enums;
using SoundFlow.Interfaces;
using SoundFlow.Metadata.Models;
using SoundFlow.Structs;

namespace BeetsMan.Desktop.Adapters.Playback;

/// <summary>Converts a floating-point decoder stream into the mixer clock and channel layout.</summary>
/// <remarks>2026-11-26: Preserve source duration, pitch, channel placement and audible gain for FR-PLAYER-001#ac-transport and ac-mix.</remarks>
internal sealed class MixerAudioProvider : ISoundDataProvider
{
    private readonly object gate = new();
    private readonly ISoundDecoder decoder;
    private readonly Stream stream;
    private readonly int channels;
    private readonly ISampleProvider decodedChannels;
    private ISampleProvider output;
    private bool ended;

    /// <summary>Owns the decoder and stream and preserves independently detected file duration when available.</summary>
    internal MixerAudioProvider(ISoundDecoder decoder, Stream stream, SoundFormatInfo? metadata, AudioFormat mixer)
    {
        if (decoder.Channels <= 0 || decoder.SampleRate <= 0)
            throw new InvalidDataException("The decoder did not supply a usable audio format.");
        this.decoder = decoder;
        this.stream = stream;
        channels = mixer.Channels;
        SampleRate = mixer.SampleRate;
        FormatInfo = metadata;
        var decoderSeconds = (double)decoder.Length / decoder.Channels / decoder.SampleRate;
        var seconds = Math.Max(0, Math.Max(decoderSeconds, metadata?.Duration.TotalSeconds ?? 0));
        Length = (int)Math.Min(Math.Round(seconds * SampleRate), int.MaxValue / channels) * channels;
        var input = new DecoderSamples(decoder);
        decodedChannels = decoder.Channels == channels
            ? input
            : new ChannelMixerSampleProvider(input, ChannelGains(decoder.Channels, channels));
        output = CreateOutput();
    }

    /// <inheritdoc />
    public int Position { get; private set; }
    /// <inheritdoc />
    public int Length { get; }
    /// <inheritdoc />
    public bool CanSeek => stream.CanSeek;
    /// <inheritdoc />
    public SampleFormat SampleFormat => SampleFormat.F32;
    /// <inheritdoc />
    public int SampleRate { get; }
    /// <inheritdoc />
    public bool IsDisposed { get; private set; }
    /// <inheritdoc />
    public SoundFormatInfo? FormatInfo { get; }
    /// <inheritdoc />
    public event EventHandler<EventArgs>? EndOfStreamReached;
    /// <inheritdoc />
    public event EventHandler<PositionChangedEventArgs>? PositionChanged;

    /// <summary>Reads whole mixer frames and signals the end only after resampled samples have drained.</summary>
    public int ReadBytes(Span<float> buffer)
    {
        lock (gate)
        {
            if (IsDisposed || ended || buffer.Length < channels)
                return 0;
            var count = output.Read(buffer[..(buffer.Length / channels * channels)]);
            if (count == 0)
            {
                ended = true;
                EndOfStreamReached?.Invoke(this, EventArgs.Empty);
            }
            else
            {
                Position += count;
                PositionChanged?.Invoke(this, new PositionChangedEventArgs(Position));
            }
            return count;
        }
    }

    /// <summary>Maps the mixer-frame offset to the decoder clock and discards resampler history after a seek.</summary>
    public void Seek(int sampleOffset)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            ArgumentOutOfRangeException.ThrowIfNegative(sampleOffset);
            var sourceFrame = (long)(sampleOffset / channels) * decoder.SampleRate / SampleRate;
            if (!decoder.Seek(checked((int)(sourceFrame * decoder.Channels))))
                throw new IOException("The audio decoder could not seek to the requested time.");
            output = CreateOutput();
            ended = false;
            Position = sampleOffset;
            PositionChanged?.Invoke(this, new PositionChangedEventArgs(Position));
        }
    }

    /// <summary>Releases the source after any outstanding mixer read finishes.</summary>
    public void Dispose()
    {
        lock (gate)
        {
            if (IsDisposed)
                return;
            IsDisposed = true;
            try { decoder.Dispose(); }
            finally { stream.Dispose(); }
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
