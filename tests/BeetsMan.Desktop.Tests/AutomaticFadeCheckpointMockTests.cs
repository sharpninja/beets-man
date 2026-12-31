using BeetsMan.Desktop.Application.Playback;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Proves the checkpoint retry assertions against independently scripted observations.</summary>
/// <remarks>2026-12-30: Verify TEST-PLAYBACKPROFILE-001#ac-crossfade-stop-checkpoint-retry-binding before changing transport.</remarks>
public sealed class AutomaticFadeCheckpointMockTests
{
    /// <summary>Rejects retries that restart stopped playback, lose occurrence identity, or repeat a start.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CheckpointRetryAssertionsDiscriminateStopAndAutomaticContinuation(bool explicitStop)
    {
        var queue = Enumerable.Range(0, 3).Select(_ => new QueueEntry(Guid.NewGuid(), Guid.NewGuid())).ToArray();
        var stopped = new AutomaticFadeAssertions.DelayedObservation(queue[1].EntryId, TransportStatus.Stopped, false,
            null, [queue[0].TrackId, queue[1].TrackId]);
        var continued = new AutomaticFadeAssertions.DelayedObservation(queue[2].EntryId, TransportStatus.Playing, false,
            null, [queue[0].TrackId, queue[1].TrackId, queue[2].TrackId]);
        var expected = explicitStop ? stopped : continued;
        var mock = new AutomaticFadeAssertions.CheckpointRetryObservation("checkpoint-unavailable", queue[0].EntryId,
            explicitStop ? stopped : null, expected, expected, expected.ActiveEntry);

        Verify(mock);
        Assert.ThrowsAny<XunitException>(() => Verify(mock with { FailedWriteCode = "unexpected" }));
        Assert.ThrowsAny<XunitException>(() => Verify(mock with { EntryAfterFailure = queue[1].EntryId }));
        Assert.ThrowsAny<XunitException>(() => Verify(mock with { Stop = explicitStop ? null : stopped }));
        Assert.ThrowsAny<XunitException>(() => Verify(mock with { FirstPoll = explicitStop ? continued : stopped }));
        Assert.ThrowsAny<XunitException>(() => Verify(mock with { SecondPoll = expected with { Starts = [.. expected.Starts, queue[2].TrackId] } }));
        Assert.ThrowsAny<XunitException>(() => Verify(mock with { SecondPoll = expected with { FadeActive = true } }));
        Assert.ThrowsAny<XunitException>(() => Verify(mock with { SecondPoll = expected with { Error = "playback-fade-incoming-failed" } }));
        Assert.ThrowsAny<XunitException>(() => Verify(mock with { FinalCheckpoint = queue[0].EntryId }));

        void Verify(AutomaticFadeAssertions.CheckpointRetryObservation receipt) =>
            AutomaticFadeAssertions.VerifyCheckpointRetry(receipt, queue, explicitStop);
    }
}
