using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Tests;
using BeetsMan.Testing;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class PLAYERAcceptanceTests
{
    /// <summary>Advances past a short incoming track even when the first poll after the blend window sees its natural end.</summary>
    /// <remarks>2026-12-30: Bind the 120s saved offset and 12s successor for FR-PLAYBACKPROFILE-001#ac-crossfade-offset and TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SavedShortSuccessorSurvivesDelayedPlaybackPoll(bool naturalEnd)
    {
        var track = Guid.NewGuid();
        var clock = new AudioClock(TimeSpan.FromSeconds(120), new Dictionary<Guid, TimeSpan?>
        {
            [track] = TimeSpan.FromSeconds(120)
        }, TimeSpan.FromSeconds(12));
        using var fixture = await OpenAsync(deckClock: clock, outgoing: track, defaultFade: TimeSpan.FromSeconds(4));
        var queue = fixture.Started.Queue.Entries;
        Assert.True((await fixture.Tick()).Output!.FadeActive);
        clock.SetPosition(DeckId.A, 12.4);
        clock.ObserveStop(DeckId.B, naturalEnd ? 12 : 11);

        var result = await fixture.Tick();
        Verify(result);
        Verify(await fixture.Tick());
        var checkpoint = Value(await fixture.Store.ReadCheckpointAsync(fixture.Session, Token));
        Assert.Equal(naturalEnd ? queue[2].EntryId : queue[0].EntryId, checkpoint!.ActiveEntryId);

        void Verify(PlaybackState observed) => AutomaticFadeAssertions.VerifyDelayed(
            new(observed.ActiveQueueEntryId, observed.Status, observed.Output!.FadeActive, observed.Output.FadeErrorCode,
                clock.StartedTracks.ToArray()),
            naturalEnd ? queue[2].EntryId : queue[0].EntryId,
            naturalEnd ? null : "playback-fade-incoming-failed",
            naturalEnd ? [queue[0].TrackId, queue[1].TrackId, queue[2].TrackId] : [queue[0].TrackId, queue[1].TrackId]);
    }

    /// <summary>Measures the actual fade schedule using the persisted outgoing recording option.</summary>
    /// <remarks>2026-12-27: Bind the Task 5 boundary for FR-PLAYBACKPROFILE-001#ac-crossfade-offset and TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    [Theory]
    [InlineData(8, 112)]
    [InlineData(10, 110)]
    [InlineData(120, 0)]
    [InlineData(0, 120)]
    [InlineData(null, 116)]
    public async Task SavedOutgoingOffsetControlsThePlaybackScheduler(int? savedSeconds, int expectedStartSeconds)
    {
        var outgoing = NativeAudioPolicyScenario.Quiet;
        var sibling = NativeAudioPolicyScenario.Loud;
        var path = Path.Combine(folder.FullName, "fade-offset-policy.db");
        using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: true))
        {
            INativePlaybackPolicyStore options = store;
            _ = Value(await options.SaveTrackAsync(new(outgoing.LibraryId, outgoing.TrackId, 0,
                CrossfadeOffsetTicks: TimeSpan.FromSeconds(8).Ticks), Token));
            _ = Value(await options.SaveTrackAsync(new(sibling.LibraryId, sibling.TrackId, 0,
                CrossfadeOffsetTicks: TimeSpan.FromSeconds(12).Ticks), Token));
            var current = Value(await options.ReadTrackAsync(outgoing.LibraryId, outgoing.TrackId, Token));
            _ = Value(await options.SaveTrackAsync(current with
            {
                CrossfadeOffsetTicks = savedSeconds is { } value ? TimeSpan.FromSeconds(value).Ticks : null
            }, Token));
        }

        using var reopened = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false);
        var resolver = new NativePlaybackPolicyResolver(reopened);
        var actual = Value(await resolver.ResolveAsync(new(outgoing.LibraryId, outgoing.TrackId, outgoing.AlbumId, []), Token));
        var siblingPolicy = Value(await resolver.ResolveAsync(new(sibling.LibraryId, sibling.TrackId, sibling.AlbumId, []), Token));
        Assert.Equal(TimeSpan.FromSeconds(12), siblingPolicy.OutgoingCrossfadeOffset);
        await VerifyOffsetScheduleAsync(outgoing.TrackId, new Dictionary<Guid, TimeSpan?>
        {
            [outgoing.TrackId] = actual.OutgoingCrossfadeOffset,
            [sibling.TrackId] = siblingPolicy.OutgoingCrossfadeOffset
        }, expectedStartSeconds);
    }

    /// <summary>Verifies the persisted outgoing policy against the real playback transition and queued successor.</summary>
    /// <remarks>2026-12-28: Use the same scheduler assertions after a rejected Track Details edit for TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    /// <remarks>2026-12-30: Observe the exact successor and retain its playback before its earlier end.</remarks>
    internal async Task VerifyOffsetScheduleAsync(Guid outgoing, Dictionary<Guid, TimeSpan?> offsets, int expectedStartSeconds,
        TimeSpan? successorDuration = null)
    {
        var duration = TimeSpan.FromSeconds(120);
        var clock = new AudioClock(duration, offsets, successorDuration);
        using var fixture = await OpenAsync(deckClock: clock, outgoing: outgoing, defaultFade: TimeSpan.FromSeconds(4));
        var expected = TimeSpan.FromSeconds(expectedStartSeconds);
        if (expected > TimeSpan.Zero)
        {
            clock.SetPosition(DeckId.A, expected - TimeSpan.FromTicks(1));
            var early = await fixture.Tick();
            Assert.False(early.Output!.FadeActive);
            Assert.False(clock.HasDeck(DeckId.B));
        }

        clock.SetPosition(DeckId.A, expected);
        var started = await fixture.Tick();
        if (offsets[outgoing] == TimeSpan.Zero)
        {
            Assert.False(started.Output!.FadeActive);
            Assert.Equal(fixture.Started.Queue.Entries[1].EntryId, started.ActiveQueueEntryId);
            Assert.Equal(TransportStatus.Stopped, clock.Status(DeckId.A));
            Assert.Equal(TransportStatus.Playing, clock.Status(DeckId.B));
            Assert.Equal(TimeSpan.Zero, started.Position);
            return;
        }
        Assert.True(started.Output!.FadeActive);
        Assert.Equal(expected, started.Position);
        Assert.Equal(fixture.Started.Queue.Entries[0].EntryId, started.ActiveQueueEntryId);
        Assert.Equal(fixture.Started.Queue.Entries[1].TrackId,
            Assert.Single(started.Decks, deck => deck.DeckId == DeckId.B && deck.Status == TransportStatus.Playing).TrackId);
        var handoff = successorDuration is { } shortTrack ? shortTrack - TimeSpan.FromMilliseconds(1) : duration - expected;
        clock.SetPosition(DeckId.A, expected + handoff);
        clock.SetPosition(DeckId.B, handoff);
        var finished = await fixture.Tick();
        Assert.Equal(fixture.Started.Queue.Entries[1].EntryId, finished.ActiveQueueEntryId);
        Assert.Equal(fixture.Started.Queue.Entries[1].TrackId, finished.ActiveTrackId);
        Assert.False(finished.Output!.FadeActive);
        Assert.Equal(TransportStatus.Playing, clock.Status(DeckId.B));
    }

    /// <summary>Checks that the existing default duration can still disable automatic blending.</summary>
    /// <remarks>2026-12-27: Retain FR-PLAYER-001#ac-fade behavior when no explicit per-track offset owns the transition.</remarks>
    [Fact]
    public async Task DefaultZeroFadeDurationWaitsForTheOutgoingDeckToStop()
    {
        using var fixture = await OpenAsync(defaultFade: TimeSpan.Zero);
        fixture.Audio.SetPosition(DeckId.A, 10);

        var atEnd = await fixture.Tick();

        Assert.False(atEnd.Output!.FadeActive);
        Assert.Equal(fixture.Started.ActiveQueueEntryId, atEnd.ActiveQueueEntryId);
        Assert.False(fixture.Audio.HasDeck(DeckId.B));
    }
}
