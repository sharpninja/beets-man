using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Adapters.Playback;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using LiteDB;
using SoundFlow.Components;
using SoundFlow.Enums;
using SoundFlow.Interfaces;
using SoundFlow.Structs;
using Xunit;
using static BeetsMan.Testing.NativeAudioCallbackSourceAssertions;
using QueuePlaybackState = BeetsMan.Desktop.Application.Playback.PlaybackState;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class SoundFlowCallbackSourceBindingTests
{
    /// <summary>Observes the real playback session while its SoundFlow deck starves, seeks, drains, and advances.</summary>
    /// <remarks>2026-12-28: Bind queue continuity and position to TEST-PLAYBACKPROFILE-001#ac-callback-source-isolation.</remarks>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task NativeAudioCallbackKeepsTheQueueUntilDrain()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-callback-queue-");
        try
        {
            var trackIds = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
            var library = Guid.NewGuid();
            var database = Path.Combine(root.FullName, "callback.db");
            using (LiteDbDesktopPlaylistStore.Open(database, true)) { }
            using (var setup = new LiteDatabase(database))
            {
                var catalog = setup.GetCollection<BsonDocument>("catalog_tracks");
                foreach (var id in trackIds)
                {
                    var relative = $"{id:N}.wav";
                    SoundFlowSeekIntegrationTests.WriteWave(Path.Combine(root.FullName, relative));
                    catalog.Insert(new BsonDocument { ["_id"] = id, ["LibraryId"] = library, ["RelativePath"] = relative, ["Title"] = relative });
                }
            }

            using var store = LiteDbDesktopPlaylistStore.Open(database, false);
            using var engine = SoundFlowDecks.CreateEngine();
            using var ready = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            var codec = new ControlledCodec(ready, resume);
            engine.RegisterCodecFactory(codec);
            var format = AudioFormat.Dvd with { Format = SampleFormat.F32 };
            using var mixer = new Mixer(engine, format);
            using var decks = new SoundFlowDecks(engine, mixer, format, () => { });
            var transport = new SoundFlowPlaybackTransport(new(store, library, root.FullName, () => true), decks);
            var session = Guid.NewGuid();
            var request = new RequestContext(Guid.NewGuid(), null);
            var initial = new QueuePlaybackState(session, 0, new(0, [], false),
                PlaybackCapabilities.Transport | PlaybackCapabilities.Seek, TransportStatus.Stopped);
            var dispatcher = new PlaybackSessionHandlers(initial, DeckId.A, transport, store).Register(new()).Build();
            Guid[] queue;
            MixerAudioProvider source;

            try
            {
                var started = await SendAsync(new EnqueueTracks(session, [.. trackIds], EnqueueMode.PlayNow));
                Assert.Equal(trackIds, started.Queue.Entries.Select(entry => entry.TrackId).ToArray());
                queue = started.Queue.Entries.Select(entry => entry.EntryId).ToArray();
                source = Assert.IsType<MixerAudioProvider>(Assert.Single(mixer.Components.OfType<SoundPlayer>()).DataProvider);
                Assert.True(ready.Wait(TimeSpan.FromSeconds(5), token));
                Assert.Contains(await RenderAsync(), sample => Math.Abs(sample) > 0.01f);
                Check(await SendAsync(new AdvancePlayback(session)), 0, 4);
                Assert.All(await RenderAsync(), sample => Assert.Equal(0f, sample));
                Check(await SendAsync(new AdvancePlayback(session)), 0, 4);
                Assert.False(source.SourceCompleted);
                Assert.Single(codec.Decoders);
            }
            finally
            {
                resume.Set();
            }

            _ = await SendAsync(new Seek(session, trackIds[0], SampleTime(48)));
            Assert.True(SpinWait.SpinUntil(() => source.SourceCompleted, TimeSpan.FromSeconds(5)));
            Assert.Contains(await RenderAsync(), sample => Math.Abs(sample) > 0.3f);
            Check(await SendAsync(new AdvancePlayback(session)), 0, 52);
            Assert.Contains(await RenderAsync(format.Channels), sample => Math.Abs(sample) > 0.01f);
            Check(await SendAsync(new AdvancePlayback(session)), 0, 54);
            Assert.Single(codec.Decoders);
            Assert.All(await RenderAsync(), sample => Assert.Equal(0f, sample));
            Check(await SendAsync(new AdvancePlayback(session)), 1, 0);
            var after = await SendAsync(new AdvancePlayback(session));
            Check(after, 1, 0);
            var persisted = Assert.IsType<Outcome<PlaybackCheckpoint?>.Success>(await store.ReadCheckpointAsync(session, token)).Value;
            Assert.Equal(queue[1], persisted?.ActiveEntryId);
            Assert.Equal(2, codec.Decoders.Count);
            Assert.Equal(1, codec.Decoders[0].TotalSeeks);
            Assert.All(codec.Decoders, decoder => Assert.Equal(0, decoder.CallbackDecodes));

            TimeSpan SampleTime(int samples) => TimeSpan.FromSeconds((double)samples / format.Channels / format.SampleRate);

            void Check(QueuePlaybackState state, int active, int samples) =>
                VerifyQueue(new(state.ActiveQueueEntryId, state.Queue.Entries.Select(entry => entry.EntryId).ToArray(),
                    state.Position, state.Status == TransportStatus.Playing), queue, active, SampleTime(samples));

            async Task<float[]> RenderAsync(int sampleCount = 4) => await Task.Run(() =>
            {
                var samples = new float[sampleCount];
                CallbackSourceStream.RunRender(() => mixer.Process(samples, format.Channels));
                return samples;
            }, token).WaitAsync(TimeSpan.FromSeconds(5), token);

            async Task<QueuePlaybackState> SendAsync(ICommand<QueuePlaybackState> command) =>
                Assert.IsType<Outcome<QueuePlaybackState>.Success>(await dispatcher.SendAsync(command, new(request, Guid.NewGuid()), token)).Value;
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    /// <summary>Installs the same controlled source through SoundFlow's existing codec registration seam.</summary>
    /// <remarks>2026-12-28: Drive the real deck and queue for TEST-PLAYBACKPROFILE-001#ac-callback-source-isolation.</remarks>
    private sealed class ControlledCodec(ManualResetEventSlim ready, ManualResetEventSlim resume) : ICodecFactory
    {
        internal List<ControlledDecoder> Decoders { get; } = [];

        /// <inheritdoc />
        public string FactoryId => "controlled-callback-wave";

        /// <inheritdoc />
        public IReadOnlyCollection<string> SupportedFormatIds { get; } = ["wav"];

        /// <inheritdoc />
        public int Priority => 100;

        /// <inheritdoc />
        public ISoundDecoder CreateDecoder(Stream stream, string formatId, AudioFormat format)
        {
            var decoder = new ControlledDecoder(stream, format, ready, resume);
            Decoders.Add(decoder);
            return decoder;
        }

        /// <inheritdoc />
        public ISoundDecoder? TryCreateDecoder(Stream stream, out AudioFormat detectedFormat, AudioFormat? hintFormat = null)
        {
            detectedFormat = default;
            return null;
        }

        /// <inheritdoc />
        public ISoundEncoder? CreateEncoder(Stream stream, string formatId, AudioFormat format) => null;
    }
}
