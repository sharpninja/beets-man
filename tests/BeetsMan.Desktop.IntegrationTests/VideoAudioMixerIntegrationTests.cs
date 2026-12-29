using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Adapters.Playback;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Extensions;
using BeetsMan.Desktop.Application.Playback;
using LiteDB;
using SoundFlow.Components;
using SoundFlow.Enums;
using SoundFlow.Structs;
using Xunit;
using PlaybackState = BeetsMan.Desktop.Application.Playback.PlaybackState;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Observes the real local mixer at the embedded audio ownership boundary.</summary>
/// <remarks>2026-12-29: Bind retained audio and occurrence behavior for FR-MUSICVIDEO-001#ac-single-source-fallback.</remarks>
public sealed class VideoAudioMixerIntegrationTests
{
    /// <summary>Proves the mixer is silent at browser start and stop, and resumes only the originally playing deck.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task VideoHandoffRetainsOccurrenceAndRealMixerAudio(bool initiallyPlaying, bool blocked)
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-video-mixer-");
        try
        {
            var session = Guid.NewGuid();
            var library = Guid.NewGuid();
            var track = Guid.NewGuid();
            var other = Guid.NewGuid();
            var database = Path.Combine(root.FullName, "video-mixer.db");
            using (LiteDbDesktopPlaylistStore.Open(database, true)) { }
            using (var seed = new LiteDatabase(database))
            {
                var catalog = seed.GetCollection<BsonDocument>("catalog_tracks");
                foreach (var recording in new[] { track, other })
                {
                    var relative = $"{recording:N}.wav";
                    SoundFlowSeekIntegrationTests.WriteWave(Path.Combine(root.FullName, relative), frequency: 440, seconds: 6);
                    catalog.Insert(new BsonDocument { ["_id"] = recording, ["LibraryId"] = library, ["RelativePath"] = relative, ["Title"] = relative });
                }
            }

            using var store = LiteDbDesktopPlaylistStore.Open(database, false);
            using var engine = SoundFlowDecks.CreateEngine();
            var format = AudioFormat.Dvd with { Format = SampleFormat.F32 };
            using var mixer = new Mixer(engine, format);
            using var decks = new SoundFlowDecks(engine, mixer, format, static () => { });
            var transport = new SoundFlowPlaybackTransport(new(store, library, root.FullName, () => true), decks);
            var handlers = new PlaybackSessionHandlers(new(session, 0, new(0, [], false),
                PlaybackCapabilities.Transport | PlaybackCapabilities.Seek, TransportStatus.Stopped), DeckId.A, transport, store);
            var dispatcher = handlers.Register(new()).Build();
            var context = new RequestContext(Guid.NewGuid(), null);
            await SendAsync(new EnqueueTracks(session, [track, other], EnqueueMode.PlayNow));
            Assert.True(await ObserveSignalAsync());
            var before = await SendAsync(new Seek(session, track, TimeSpan.FromSeconds(2)));
            if (!initiallyPlaying)
                before = await SendAsync(new Transport(session, TransportAction.Pause));
            var saved = await ReadCheckpointAsync();
            var scope = new VideoLookupSubject(session, before.ActiveQueueEntryId,
                new(library, Guid.NewGuid(), track), "Synthetic fixture", null);
            var embedded = new VideoWitness(() => Assert.All(Render(), sample => Assert.Equal(0f, sample)), blocked);

            var acquired = await handlers.BeginVideoAudioAsync(scope, before.Revision, embedded, () => true, token);
            if (blocked)
                Assert.Equal("video-autoplay-blocked", Assert.IsType<Outcome<PlaybackState>.DependencyFailure>(acquired).Code);
            else
            {
                var during = Success(acquired);
                Assert.Equal(TransportStatus.Paused, during.Status);
                Assert.Equal(before.Position, during.Position);
                Assert.Equal(before.ActiveQueueEntryId, during.ActiveQueueEntryId);
                Assert.All(Render(), sample => Assert.Equal(0f, sample));
                await handlers.EndVideoAudioAsync(session, Guid.NewGuid(), token);
                Assert.Equal(0, embedded.Stops);
                await handlers.EndVideoAudioAsync(session, embedded.AttemptId, token);
            }
            await handlers.EndVideoAudioAsync(session, embedded.AttemptId, token);
            var restored = Success(await dispatcher.QueryAsync(new GetPlaybackState(session), context, token));
            Assert.Equal(1, embedded.Starts);
            Assert.Equal(1, embedded.Stops);
            Assert.Equal(before.Status, restored.Status);
            Assert.Equal(before.ActiveQueueEntryId, restored.ActiveQueueEntryId);
            Assert.Equal(track, restored.ActiveTrackId);
            Assert.Equal(before.Position, restored.Position);
            Assert.Equal(before.Queue, restored.Queue);
            if (initiallyPlaying)
                Assert.True(await ObserveSignalAsync());
            else
            {
                Assert.Equal(before.Revision, restored.Revision);
                Assert.All(Render(), sample => Assert.Equal(0f, sample));
            }
            var persisted = await ReadCheckpointAsync();
            Assert.Equal(saved.CheckpointRevision, persisted.CheckpointRevision);
            Assert.Equal(saved.ActiveEntryId, persisted.ActiveEntryId);
            Assert.Equal(saved.Position, persisted.Position);
            Assert.Equal(saved.WasPlaying, persisted.WasPlaying);
            Assert.Equal(saved.Queue.ToArray(), persisted.Queue.ToArray());

            float[] Render()
            {
                var samples = new float[480 * format.Channels];
                mixer.Process(samples, format.Channels);
                return samples;
            }

            async Task<bool> ObserveSignalAsync()
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                do
                {
                    if (Render().Any(sample => Math.Abs(sample) > 0.01f))
                        return true;
                    await Task.Delay(20, token);
                } while (clock.Elapsed < TimeSpan.FromSeconds(3));
                return false;
            }

            async Task<PlaybackState> SendAsync(ICommand<PlaybackState> command) =>
                Success(await dispatcher.SendAsync(command, new(context, Guid.NewGuid()), token));

            async Task<PlaybackCheckpoint> ReadCheckpointAsync() => Assert.IsType<PlaybackCheckpoint>(
                Assert.IsType<Outcome<PlaybackCheckpoint?>.Success>(await store.ReadCheckpointAsync(session, token)).Value);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    /// <summary>Reads the verified playback snapshot from the production dispatcher.</summary>
    private static PlaybackState Success(Outcome<PlaybackState> outcome) =>
        Assert.IsType<Outcome<PlaybackState>.Success>(outcome).Value;

    /// <summary>Observes the real mixer at each simulated embed acknowledgement.</summary>
    private sealed class VideoWitness(Action assertSilent, bool blocked) : IEmbeddedVideoAudio
    {
        /// <inheritdoc />
        public Guid AttemptId { get; } = Guid.NewGuid();

        internal int Starts { get; private set; }
        internal int Stops { get; private set; }

        /// <inheritdoc />
        public Task<Outcome<bool>> StartAsync(CancellationToken token)
        {
            assertSilent();
            Starts++;
            return Task.FromResult<Outcome<bool>>(blocked
                ? new Outcome<bool>.DependencyFailure("video-autoplay-blocked", false)
                : new Outcome<bool>.Success(true));
        }

        /// <inheritdoc />
        public Task<Outcome<bool>> StopAsync(CancellationToken token)
        {
            assertSilent();
            Stops++;
            return Task.FromResult<Outcome<bool>>(new Outcome<bool>.Success(true));
        }
    }
}
