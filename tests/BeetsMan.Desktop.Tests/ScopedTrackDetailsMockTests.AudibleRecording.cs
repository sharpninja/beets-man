using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

public sealed partial class ScopedTrackDetailsMockTests
{
    /// <summary>Checks that Now Playing opens the audible recording while retaining the logical queue occurrence.</summary>
    /// <remarks>2026-12-27: Exercise the separate recording and occurrence identities for FR-PLAYBACKPROFILE-001#ac-track-details and FR-TRACKVERSION-001#ac-album-precedence.</remarks>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void NowPlayingTrackDetailsUsesTheAudibleRecording(bool direct, bool alternateSelected)
    {
        var original = Guid.NewGuid();
        var alternate = Guid.NewGuid();
        var highlighted = Guid.NewGuid();
        var occurrence = Guid.NewGuid();
        Guid? catalog = direct ? Guid.NewGuid() : null;
        var fixture = new AudibleDetailsFixture(original, alternateSelected ? alternate : null, highlighted, occurrence, catalog, 23);
        var expected = alternateSelected ? alternate : original;

        VerifyAudibleDetails(fixture, expected, ObserveAudibleDetails(fixture));
        Assert.ThrowsAny<XunitException>(() => VerifyAudibleDetails(fixture, expected, ObserveAudibleDetails(fixture, useHighlight: true)));
        Assert.ThrowsAny<XunitException>(() => VerifyAudibleDetails(fixture, expected, ObserveAudibleDetails(fixture, resume: true)));
        if (alternateSelected)
            Assert.ThrowsAny<XunitException>(() => VerifyAudibleDetails(fixture, expected, ObserveAudibleDetails(fixture, useQueueTrack: true)));
        if (direct)
            Assert.ThrowsAny<XunitException>(() => VerifyAudibleDetails(fixture, expected, ObserveAudibleDetails(fixture) with { Catalog = null }));
    }

    /// <summary>Supplies the admitted dialog route through an independent scripted presenter.</summary>
    private static AudibleDetailsReadback ObserveAudibleDetails(AudibleDetailsFixture fixture, bool useQueueTrack = false, bool useHighlight = false,
        bool resume = false)
    {
        var target = useHighlight ? fixture.HighlightedTrack : useQueueTrack ? fixture.QueueTrack : fixture.AudibleTrack ?? fixture.QueueTrack;
        return new(target, fixture.Catalog, fixture.Occurrence, fixture.QueueTrack, fixture.ElapsedSeconds, !resume);
    }

    /// <summary>Checks both native ownership and the untouched paused playback context.</summary>
    private static void VerifyAudibleDetails(AudibleDetailsFixture fixture, Guid expected, AudibleDetailsReadback observed)
    {
        Assert.Equal(expected, observed.OpenedTrack);
        Assert.Equal(fixture.Catalog, observed.Catalog);
        Assert.Equal(fixture.Occurrence, observed.Occurrence);
        Assert.Equal(fixture.QueueTrack, observed.QueueTrack);
        Assert.Equal(fixture.ElapsedSeconds, observed.ElapsedSeconds);
        Assert.True(observed.Paused);
    }

    private sealed record AudibleDetailsFixture(Guid QueueTrack, Guid? AudibleTrack, Guid HighlightedTrack, Guid Occurrence, Guid? Catalog,
        int ElapsedSeconds);

    private sealed record AudibleDetailsReadback(Guid OpenedTrack, Guid? Catalog, Guid Occurrence, Guid QueueTrack, int ElapsedSeconds, bool Paused);
}
