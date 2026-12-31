using BeetsMan.Desktop.Application.Playback;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Proves that the fade assertions reject incorrect timing, unsafe transitions and invalid ownership.</summary>
/// <remarks>2026-11-25: Exercise independent negative controls before implementing FR-PLAYER-001#ac-fade.</remarks>
public sealed class AutomaticFadeMockTests
{
    /// <summary>Fences delayed natural completion, premature stop and duplicate starts in the scheduler witness.</summary>
    /// <remarks>2026-12-30: Run correct and incorrect transport observations before binding TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DelayedSuccessorAssertionsRejectDroppedOccurrencesAndReplays(bool naturalEnd)
    {
        var outgoingEntry = Guid.NewGuid();
        var followingEntry = Guid.NewGuid();
        var outgoingTrack = Guid.NewGuid();
        var shortTrack = Guid.NewGuid();
        var followingTrack = Guid.NewGuid();
        var active = naturalEnd ? followingEntry : outgoingEntry;
        var error = naturalEnd ? null : "playback-fade-incoming-failed";
        Guid[] starts = naturalEnd ? [outgoingTrack, shortTrack, followingTrack] : [outgoingTrack, shortTrack];
        var expected = new AutomaticFadeAssertions.DelayedObservation(active, TransportStatus.Playing, false, error, starts);
        Verify(expected);
        Assert.ThrowsAny<XunitException>(() => Verify(expected with { ActiveEntry = naturalEnd ? outgoingEntry : followingEntry }));
        Assert.ThrowsAny<XunitException>(() => Verify(expected with { Starts = [.. starts, shortTrack] }));
        Assert.ThrowsAny<XunitException>(() => Verify(expected with { Status = TransportStatus.Stopped }));
        Assert.ThrowsAny<XunitException>(() => Verify(expected with { FadeActive = true }));
        Assert.ThrowsAny<XunitException>(() => Verify(expected with { Error = naturalEnd ? "playback-fade-incoming-failed" : null }));

        void Verify(AutomaticFadeAssertions.DelayedObservation observation) =>
            AutomaticFadeAssertions.VerifyDelayed(observation, active, error, starts);
    }

    [Fact]
    public void FadeAssertionsRejectWrongAudioClockTrajectories()
    {
        var fixture = new AutomaticFadeAssertions.Observation(true, true, 0.5, true, true, true, true, true, true, true);
        AutomaticFadeAssertions.Verify(fixture);
        AutomaticFadeAssertions.Observation[] wrong =
        [
            fixture with { DidNotStartEarly = false }, fixture with { IncomingReadyBeforeBlend = false }, fixture with { Midpoint = 0.75 },
            fixture with { PausedBoth = false }, fixture with { PromotedExactOccurrence = false }, fixture with { SoughtAndStoppedIncoming = false },
            fixture with { SkippedAndStoppedIncoming = false }, fixture with { ManualTookOver = false },
            fixture with { IncomingFailurePreservedOutgoing = false }, fixture with { ClampedToRemaining = false }
        ];
        Assert.All(wrong, observation => Assert.ThrowsAny<XunitException>(() => AutomaticFadeAssertions.Verify(observation)));
    }
}
