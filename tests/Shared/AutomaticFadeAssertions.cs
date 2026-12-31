using BeetsMan.Desktop.Application.Playback;
using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Checks the observable two-deck fade trajectory and its interruption rules.</summary>
/// <remarks>2026-11-25: Verify FR-PLAYER-001#ac-fade through explicit audio-clock observations.</remarks>
internal static class AutomaticFadeAssertions
{
    /// <summary>Identifies the active occurrence, transport state and starts after a late clock poll.</summary>
    /// <remarks>2026-12-30: Distinguish natural completion from premature failure for FR-PLAYBACKPROFILE-001#ac-crossfade-offset.</remarks>
    internal sealed record DelayedObservation(Guid? ActiveEntry, TransportStatus Status, bool FadeActive, string? Error, Guid[] Starts);

    /// <summary>Checks exact occurrence ownership and rejects replays and silent failures.</summary>
    /// <remarks>2026-12-30: Share the late-poll assertions between the mock and real scheduler for TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    internal static void VerifyDelayed(DelayedObservation actual, Guid expectedEntry, string? expectedError, Guid[] expectedStarts)
    {
        Assert.Equal(expectedEntry, actual.ActiveEntry);
        Assert.Equal(TransportStatus.Playing, actual.Status);
        Assert.False(actual.FadeActive);
        Assert.Equal(expectedError, actual.Error);
        Assert.Equal(expectedStarts, actual.Starts);
    }

    /// <summary>Records the effects of repairing the final fade checkpoint with or without explicit Stop.</summary>
    /// <remarks>2026-12-30: Witness exact ownership and transport for TEST-PLAYBACKPROFILE-001#ac-crossfade-stop-checkpoint-retry-binding.</remarks>
    internal sealed record CheckpointRetryObservation(string FailedWriteCode, Guid? EntryAfterFailure, DelayedObservation? Stop,
        DelayedObservation FirstPoll, DelayedObservation SecondPoll, Guid? FinalCheckpoint);

    /// <summary>Checks the rejected checkpoint, optional Stop, and exact ownership observed on both subsequent polls.</summary>
    /// <remarks>2026-12-30: Share mock and dispatcher assertions for FR-PLAYER-001#ac-stop-after-fade-checkpoint-retry.</remarks>
    internal static void VerifyCheckpointRetry(CheckpointRetryObservation report, QueueEntry[] queue, bool explicitStop)
    {
        Assert.Equal("checkpoint-unavailable", report.FailedWriteCode);
        Assert.Equal(queue[0].EntryId, report.EntryAfterFailure);
        var expected = explicitStop ? queue[1] : queue[2];
        var starts = explicitStop ? queue[..2].Select(entry => entry.TrackId).ToArray() : queue.Select(entry => entry.TrackId).ToArray();
        var status = explicitStop ? TransportStatus.Stopped : TransportStatus.Playing;
        if (explicitStop)
            VerifyPoll(Assert.IsType<DelayedObservation>(report.Stop));
        else
            Assert.Null(report.Stop);
        VerifyPoll(report.FirstPoll);
        VerifyPoll(report.SecondPoll);
        Assert.Equal(expected.EntryId, report.FinalCheckpoint);

        void VerifyPoll(DelayedObservation actual)
        {
            Assert.Equal(expected.EntryId, actual.ActiveEntry);
            Assert.Equal(status, actual.Status);
            Assert.False(actual.FadeActive);
            Assert.Null(actual.Error);
            Assert.Equal(starts, actual.Starts);
        }
    }

    internal sealed record Observation(bool DidNotStartEarly, bool IncomingReadyBeforeBlend, double Midpoint, bool PausedBoth,
        bool PromotedExactOccurrence, bool SoughtAndStoppedIncoming, bool SkippedAndStoppedIncoming, bool ManualTookOver,
        bool IncomingFailurePreservedOutgoing, bool ClampedToRemaining);

    internal static void Verify(Observation actual)
    {
        Assert.True(actual.DidNotStartEarly);
        Assert.True(actual.IncomingReadyBeforeBlend);
        Assert.Equal(0.5, actual.Midpoint, 3);
        Assert.True(actual.PausedBoth);
        Assert.True(actual.PromotedExactOccurrence);
        Assert.True(actual.SoughtAndStoppedIncoming);
        Assert.True(actual.SkippedAndStoppedIncoming);
        Assert.True(actual.ManualTookOver);
        Assert.True(actual.IncomingFailurePreservedOutgoing);
        Assert.True(actual.ClampedToRemaining);
    }
}
