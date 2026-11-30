using Xunit;

namespace BeetsMan.Testing;

/// <summary>Checks initial pagination, interrupted recovery, and durable acknowledgments from both LAN peers.</summary>
/// <remarks>2026-11-29: Reuse TEST-PEERSYNC-001 incremental assertions for FR-PEERSYNC-001#ac-committed-records.</remarks>
internal static class DirectPeerIncrementalAssertions
{
    /// <summary>Records the receiver's verified checkpoints and the source's exact acknowledgment boundary.</summary>
    internal sealed record Observation(long BeforeReconnect, long FirstPageUpper, long FirstPageSequence, long ReceivedWithoutAcknowledgment,
        long SenderBeforeAcknowledgment, long ResumedReceive, long SenderAfterAcknowledgment, int? ResumedRating,
        long ReverseReceived, long ReverseAcknowledged, int? ReverseRating, int SourceAuthoredCount, int TargetAuthoredCount);

    /// <summary>Checks that both directional streams converge independently and received versions never enter the local outbox.</summary>
    internal static void Verify(Observation actual)
    {
        Assert.Equal(0, actual.BeforeReconnect);
        Assert.Equal(2, actual.FirstPageUpper);
        Assert.Equal(1, actual.FirstPageSequence);
        Assert.Equal(1, actual.ReceivedWithoutAcknowledgment);
        Assert.Equal(0, actual.SenderBeforeAcknowledgment);
        Assert.Equal(2, actual.ResumedReceive);
        Assert.Equal(2, actual.SenderAfterAcknowledgment);
        Assert.Equal(4, actual.ResumedRating);
        Assert.Equal(1, actual.ReverseReceived);
        Assert.Equal(1, actual.ReverseAcknowledged);
        Assert.Equal(5, actual.ReverseRating);
        Assert.Equal(2, actual.SourceAuthoredCount);
        Assert.Equal(1, actual.TargetAuthoredCount);
    }
}
