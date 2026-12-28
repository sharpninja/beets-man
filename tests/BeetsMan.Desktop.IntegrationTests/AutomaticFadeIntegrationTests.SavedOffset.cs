using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Testing;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class PLAYERAcceptanceTests
{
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
        var clock = new AudioClock(TimeSpan.FromSeconds(120), new Dictionary<Guid, TimeSpan?>
        {
            [outgoing.TrackId] = actual.OutgoingCrossfadeOffset,
            [sibling.TrackId] = siblingPolicy.OutgoingCrossfadeOffset
        });
        using var fixture = await OpenAsync(deckClock: clock, outgoing: outgoing.TrackId, defaultFade: TimeSpan.FromSeconds(4));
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
        if (savedSeconds == 0)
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
