using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Extensions;
using BeetsMan.Desktop.Application.Playback;
using Xunit;
using static BeetsMan.Desktop.Tests.PlaybackTransportAssertions;

namespace BeetsMan.Desktop.Tests;

public sealed partial class PLAYERAcceptanceTests
{
    /// <summary>Verifies that a replacement cannot resume the local deck or accept a retired embed callback.</summary>
    /// <remarks>2026-12-29: Bind TEST-MUSICVIDEO-001#ac-silence-during-video-replacement to the production audio owner.</remarks>
    /// <remarks>2026-12-29: Distinguish provider embedding restrictions from blocked autoplay for FR-MUSICVIDEO-001#ac-video-choice.</remarks>
    [Theory]
    [InlineData(null)]
    [InlineData("video-embed-unavailable")]
    [InlineData("video-embed-blocked")]
    [InlineData("video-autoplay-blocked")]
    public async Task VideoReplacementKeepsLocalAudioPaused(string? blockCode)
    {
        var deck = new TransportTarget();
        var handlers = new PlaybackSessionHandlers(new(Session, 0, new(0, [], false),
            PlaybackCapabilities.Transport, TransportStatus.Stopped), DeckId.A, deck, new Checkpoints());
        var dispatcher = handlers.Register(new RequestDispatcher.Builder()).Build();
        var before = await Send(dispatcher, new EnqueueTracks(Session, [FirstTrack, SecondTrack], EnqueueMode.PlayNow));
        var subject = new VideoLookupSubject(Session, before.ActiveQueueEntryId,
            new(Guid.NewGuid(), Guid.NewGuid(), FirstTrack), "First recording", null);
        var effects = new List<string>();
        var original = new ReplaceableAttempt("original", effects, () =>
            Assert.Equal(TransportStatus.Paused, deck.Calls.Last().Status));
        var replacement = new ReplaceableAttempt("replacement", effects, () =>
        {
            Assert.False(original.Audible);
            Assert.Equal(TransportStatus.Paused, deck.Calls.Last().Status);
        }) { BlockCode = blockCode };
        var held = StateOf(await handlers.BeginVideoAudioAsync(subject, before.Revision, original, () => true, Token));
        var result = await handlers.ReplaceVideoAudioAsync(subject, held.Revision, original.AttemptId, replacement, () => true, Token);
        if (blockCode is not null)
        {
            Assert.Equal(blockCode, Assert.IsType<Outcome<PlaybackState>.DependencyFailure>(result).Code);
            Assert.True(original.Audible);
            Assert.False(replacement.Audible);
            Assert.Equal(["original:start", "original:suspend", "replacement:start", "replacement:stop", "original:resume"], effects);
        }
        else
        {
            var replaced = StateOf(result);
            Assert.Equal(held, replaced);
            Assert.False(original.Audible);
            Assert.True(replacement.Audible);
            Assert.Equal(["original:start", "original:suspend", "replacement:start", "original:stop"], effects);
        }
        Assert.Equal(2, deck.Calls.Count);
        var active = blockCode is not null ? original : replacement;
        var retired = blockCode is not null ? replacement : original;
        await handlers.EndVideoAudioAsync(Session, retired.AttemptId, Token);
        Assert.True(active.Audible);
        Assert.Equal(2, deck.Calls.Count);
        var restored = StateOf(await handlers.EndVideoAudioAsync(Session, active.AttemptId, Token));
        Assert.False(active.Audible);
        Assert.Equal(before.ActiveQueueEntryId, restored.ActiveQueueEntryId);
        Assert.Equal(before.Position, restored.Position);
        Assert.Equal(TransportStatus.Playing, restored.Status);
        Assert.Equal(3, deck.Calls.Count);
    }

    /// <summary>Verifies that the exact local occurrence pauses before the embed starts and resumes only after it stops.</summary>
    /// <remarks>2026-12-29: Bind the audio authority and stale-result assertions for TEST-MUSICVIDEO-001#ac-mock-then-bind.</remarks>
    [Theory]
    [InlineData("end")]
    [InlineData("next")]
    [InlineData("retired")]
    [InlineData("autoplay-blocked")]
    [InlineData("unconfirmed-stop")]
    public async Task VideoHandoffSerializesLocalAndEmbeddedAudio(string ending)
    {
        var checkpoints = new Checkpoints();
        var deck = new TransportTarget();
        var initial = new PlaybackState(Session, 0, new(0, [], false), PlaybackCapabilities.Transport | PlaybackCapabilities.Seek,
            TransportStatus.Stopped);
        var owner = new PlaybackSessionHandlers(initial, DeckId.A, deck, checkpoints);
        var dispatcher = owner.Register(new RequestDispatcher.Builder()).Build();
        await Send(dispatcher, new EnqueueTracks(Session, [FirstTrack, SecondTrack], EnqueueMode.PlayNow));
        var playing = await Send(dispatcher, new Seek(Session, FirstTrack, TimeSpan.FromSeconds(24)));
        var checkpoint = checkpoints.Value;
        var subject = new VideoLookupSubject(Session, playing.ActiveQueueEntryId,
            new(Guid.NewGuid(), Guid.NewGuid(), FirstTrack), "First recording", null);
        var current = true;
        var player = new AudioAttempt(() => Assert.Equal(TransportStatus.Paused, deck.Calls.Last().Status))
        {
            BlockStart = ending == "autoplay-blocked",
            BlockStop = ending == "unconfirmed-stop"
        };

        var stale = await owner.BeginVideoAudioAsync(subject with { EntryId = Guid.NewGuid() }, playing.Revision, player, () => current, Token);
        Assert.IsType<Outcome<PlaybackState>.Conflict>(stale);
        Assert.Equal(0, player.Starts);

        var acquired = await owner.BeginVideoAudioAsync(subject, playing.Revision, player, () => current, Token);
        Assert.Equal(1, player.Starts);
        Assert.Same(checkpoint, checkpoints.Value);
        if (player.BlockStart)
        {
            Assert.IsType<Outcome<PlaybackState>.DependencyFailure>(acquired);
        }
        else
        {
            var paused = StateOf(acquired);
            Assert.Equal(playing.ActiveQueueEntryId, paused.ActiveQueueEntryId);
            Assert.Equal(playing.Position, paused.Position);
            Assert.Equal(TransportStatus.Paused, paused.Status);
            await owner.EndVideoAudioAsync(Session, Guid.NewGuid(), Token);
            Assert.Equal(0, player.Stops);

            switch (ending)
            {
                case "next":
                    var skipped = await Send(dispatcher, new Transport(Session, TransportAction.Next));
                    Assert.Equal(SecondTrack, skipped.ActiveTrackId);
                    Assert.Equal(SecondTrack, deck.Calls.Last().Track);
                    Assert.Equal(3, deck.Calls.Count);
                    Assert.Equal(1, player.Stops);
                    return;
                case "retired":
                    current = false;
                    await Send(dispatcher, new AdvancePlayback(Session));
                    break;
                case "unconfirmed-stop":
                    var failed = await dispatcher.SendAsync(new Transport(Session, TransportAction.Next), new(context, Guid.NewGuid()), Token);
                    Assert.IsType<Outcome<PlaybackState>.DependencyFailure>(failed);
                    Assert.Equal(TransportStatus.Paused, deck.Calls.Last().Status);
                    player.BlockStop = false;
                    StateOf(await owner.EndVideoAudioAsync(Session, player.AttemptId, Token));
                    break;
                default:
                    StateOf(await owner.EndVideoAudioAsync(Session, player.AttemptId, Token));
                    break;
            }
        }

        var resumed = StateOf(await dispatcher.QueryAsync(new GetPlaybackState(Session), context, Token));
        Assert.Equal(TransportStatus.Playing, resumed.Status);
        Assert.Equal(playing.ActiveQueueEntryId, resumed.ActiveQueueEntryId);
        Assert.Equal(playing.Position, resumed.Position);
        Assert.Same(checkpoint, checkpoints.Value);
        Assert.Equal(ending == "unconfirmed-stop" ? 2 : 1, player.Stops);
    }

    /// <summary>Supplies an independent embedded player acknowledgement for the production audio lane.</summary>
    private sealed class AudioAttempt(Action checkLocalPaused) : IEmbeddedVideoAudio
    {
        public Guid AttemptId { get; } = Guid.NewGuid();
        public int Starts { get; private set; }
        public int Stops { get; private set; }
        public bool BlockStart { get; init; }
        public bool BlockStop { get; set; }

        public Task<Outcome<bool>> StartAsync(CancellationToken token)
        {
            checkLocalPaused();
            Starts++;
            return Task.FromResult<Outcome<bool>>(BlockStart ? new Outcome<bool>.DependencyFailure("video-autoplay-blocked", false) :
                new Outcome<bool>.Success(true));
        }

        public Task<Outcome<bool>> StopAsync(CancellationToken token)
        {
            checkLocalPaused();
            Stops++;
            return Task.FromResult<Outcome<bool>>(BlockStop ? new Outcome<bool>.DependencyFailure("video-stop-unconfirmed", true) :
                new Outcome<bool>.Success(true));
        }
    }

    /// <summary>Records explicit silence and release acknowledgements for one attached native player.</summary>
    private sealed class ReplaceableAttempt(string name, List<string> effects, Action onStart) : ISuspendableEmbeddedVideoAudio
    {
        public Guid AttemptId { get; } = Guid.NewGuid();
        /// <summary>Supplies the provider or browser failure reason for the next attachment attempt.</summary>
        /// <remarks>2026-12-29: Model separate embed and autoplay denials for FR-MUSICVIDEO-001#ac-video-choice.</remarks>
        public string? BlockCode { get; init; }
        public bool Audible { get; private set; }

        public Task<Outcome<bool>> StartAsync(CancellationToken token)
        {
            effects.Add(name + ":start");
            onStart();
            Audible = BlockCode is null;
            return Task.FromResult<Outcome<bool>>(BlockCode is not null ? new Outcome<bool>.DependencyFailure(BlockCode, true) :
                new Outcome<bool>.Success(true));
        }

        public Task<Outcome<bool>> StopAsync(CancellationToken token) => Acknowledge("stop", false);
        public Task<Outcome<bool>> SuspendAsync(CancellationToken token) => Acknowledge("suspend", false);
        public Task<Outcome<bool>> ResumeAsync(CancellationToken token) => Acknowledge("resume", true);

        private Task<Outcome<bool>> Acknowledge(string effect, bool audible)
        {
            effects.Add(name + ":" + effect);
            Audible = audible;
            return Task.FromResult<Outcome<bool>>(new Outcome<bool>.Success(true));
        }
    }
}
