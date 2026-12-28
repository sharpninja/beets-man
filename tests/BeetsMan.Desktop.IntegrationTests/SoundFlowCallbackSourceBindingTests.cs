using BeetsMan.Desktop.Adapters.Playback;
using BeetsMan.Testing;
using SoundFlow.Components;
using SoundFlow.Enums;
using SoundFlow.Interfaces;
using SoundFlow.Metadata.Models;
using SoundFlow.Structs;
using Xunit;
using static BeetsMan.Testing.NativeAudioCallbackSourceAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Binds the callback source contract to the actual SoundFlow mixer and production sample provider.</summary>
/// <remarks>2026-12-27: Exercise TEST-PLAYBACKPROFILE-001#ac-callback-source-isolation with a controlled decoder and source stream.</remarks>
public sealed partial class SoundFlowCallbackSourceBindingTests
{
    /// <summary>Continues rendering during source starvation and consumes only the new buffer after a seek.</summary>
    [Fact]
    public async Task NativeAudioCallbackReadsPreparedSamplesOnly()
    {
        var token = TestContext.Current.CancellationToken;
        var occurrence = Guid.NewGuid();
        var format = AudioFormat.Dvd with { Format = SampleFormat.F32 };
        using var engine = SoundFlowDecks.CreateEngine();
        using var mixer = new Mixer(engine, format);
        using var source = new CallbackSourceStream();
        using var ready = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var decoder = new ControlledDecoder(source, format, ready, resume);
        var provider = new MixerAudioProvider(decoder, source, null, format);
        var observer = new ProviderObserver(provider, occurrence, decoder, source);
        using var player = new SoundPlayer(engine, format, observer);
        mixer.AddComponent(player);
        player.Play();

        try
        {
            Assert.True(ready.Wait(TimeSpan.FromSeconds(5), token));
            var render = Task.Run(() =>
            {
                var samples = new float[4];
                CallbackSourceStream.RunRender(() => mixer.Process(samples, format.Channels));
                CallbackSourceStream.RunRender(() => mixer.Process(samples, format.Channels));
            }, token);
            await render.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.Collection(observer.Calls,
                result => Verify("ready", occurrence, result),
                result => Verify("starved", occurrence, result));
            Assert.Equal(PlaybackState.Playing, player.State);
        }
        finally
        {
            resume.Set();
        }

        player.Pause();
        Assert.True(player.Seek(48));
        Assert.True(SpinWait.SpinUntil(() => provider.SourceCompleted, TimeSpan.FromSeconds(5)));
        observer.Calls.Clear();
        player.Play();
        var output = new float[4];
        CallbackSourceStream.RunRender(() => mixer.Process(output, format.Channels));
        CallbackSourceStream.RunRender(() => mixer.Process(output, format.Channels));
        Assert.Collection(observer.Calls.Take(3),
            result => Verify("seek", occurrence, result),
            result => Verify("last-block", occurrence, result),
            result => Verify("drained", occurrence, result));
        Assert.All(observer.Calls.Skip(3), result => Verify("drained", occurrence, result));
        Assert.Equal(PlaybackState.Stopped, player.State);
        Assert.Equal(1, observer.EndSignals);
        Assert.Equal(1, decoder.TotalSeeks);
    }

    /// <summary>Records real source reads and seeks on the thread executing the mixer.</summary>
    private sealed class CallbackSourceStream() : MemoryStream([1, 2, 3, 4])
    {
        [ThreadStatic] private static bool rendering;
        internal static bool IsRendering => rendering;
        internal int CallbackReads { get; private set; }
        internal int CallbackSeeks { get; private set; }

        /// <summary>Marks calls made on the mixer callback thread.</summary>
        internal static void RunRender(Action action)
        {
            rendering = true;
            try { action(); }
            finally { rendering = false; }
        }

        public override int Read(Span<byte> buffer)
        {
            if (rendering)
                CallbackReads++;
            return base.Read(buffer);
        }

        public override long Seek(long offset, SeekOrigin loc)
        {
            if (rendering)
                CallbackSeeks++;
            return base.Seek(offset, loc);
        }
    }

    /// <summary>Offers distinct pre-seek and post-seek samples and lets the test stall the decoder deterministically.</summary>
    private sealed class ControlledDecoder(Stream stream, AudioFormat format, ManualResetEventSlim ready, ManualResetEventSlim resume) : ISoundDecoder
    {
        private int offset;
        public bool IsDisposed { get; private set; }
        public int Length => 54;
        public int Channels => format.Channels;
        public int SampleRate => format.SampleRate;
        public SampleFormat SampleFormat => SampleFormat.F32;
        public event EventHandler<EventArgs>? EndOfStreamReached;
        internal int CallbackDecodes { get; private set; }
        internal int TotalSeeks { get; private set; }

        public int Decode(Span<float> samples)
        {
            if (CallbackSourceStream.IsRendering)
                CallbackDecodes++;
            Span<byte> bytes = stackalloc byte[1];
            _ = stream.Read(bytes);
            ReadOnlySpan<float> values;
            switch (offset)
            {
                case 0: values = [0.125f, -0.125f, 0.25f, -0.25f]; break;
                case 48: values = [0.75f, -0.75f, 0.5f, -0.5f]; break;
                case 52: values = [0.0625f, -0.0625f]; break;
                default:
                    if (offset == 4)
                    {
                        ready.Set();
                        resume.Wait();
                    }
                    EndOfStreamReached?.Invoke(this, EventArgs.Empty);
                    return 0;
            }
            values.CopyTo(samples);
            offset += values.Length;
            return values.Length;
        }

        public bool Seek(int sampleOffset)
        {
            TotalSeeks++;
            stream.Seek(0, SeekOrigin.Begin);
            offset = sampleOffset;
            return true;
        }

        public void Dispose() => IsDisposed = true;
    }

    /// <summary>Captures the production provider's unscaled frames before SoundFlow applies the mixer's gains.</summary>
    private sealed class ProviderObserver : ISoundDataProvider
    {
        private readonly MixerAudioProvider provider;
        private readonly Guid occurrence;
        private readonly ControlledDecoder decoder;
        private readonly CallbackSourceStream source;

        internal ProviderObserver(MixerAudioProvider provider, Guid occurrence, ControlledDecoder decoder, CallbackSourceStream source)
        {
            this.provider = provider;
            this.occurrence = occurrence;
            this.decoder = decoder;
            this.source = source;
            provider.EndOfStreamReached += (_, _) => EndSignals++;
        }

        internal List<Observation> Calls { get; } = [];
        internal int EndSignals { get; private set; }
        public int Position => provider.Position;
        public int Length => provider.Length;
        public bool CanSeek => provider.CanSeek;
        public SampleFormat SampleFormat => provider.SampleFormat;
        public int SampleRate => provider.SampleRate;
        public bool IsDisposed => provider.IsDisposed;
        public SoundFormatInfo? FormatInfo => provider.FormatInfo;
        public event EventHandler<EventArgs>? EndOfStreamReached
        {
            add => provider.EndOfStreamReached += value;
            remove => provider.EndOfStreamReached -= value;
        }
        public event EventHandler<PositionChangedEventArgs>? PositionChanged
        {
            add => provider.PositionChanged += value;
            remove => provider.PositionChanged -= value;
        }

        public int ReadBytes(Span<float> output)
        {
            Assert.True(CallbackSourceStream.IsRendering);
            var count = provider.ReadBytes(output);
            var copied = new float[4];
            output[..Math.Min(count, copied.Length)].CopyTo(copied);
            Calls.Add(new(copied, count, Position, occurrence, EndSignals > 0, decoder.CallbackDecodes,
                source.CallbackReads, source.CallbackSeeks));
            return count;
        }

        public void Seek(int offset) => provider.Seek(offset);
        public void Dispose() => provider.Dispose();
    }
}
