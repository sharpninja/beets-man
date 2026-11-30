using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.DirectPeerIncrementalAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Proves that the incremental transport observations detect replay, scope, and receipt errors.</summary>
/// <remarks>2026-11-29: Prove the TEST-PEERSYNC-001 assertions before binding the incremental LAN transport.</remarks>
public sealed class DirectPeerIncrementalMockTests
{
    [Fact]
    public void ReconnectResumesBothAuthoredStreams() => Verify(Observe());

    [Theory]
    [InlineData("received while disconnected")]
    [InlineData("upper sequence drifted")]
    [InlineData("skipped first operation")]
    [InlineData("lost durable receive cursor")]
    [InlineData("advanced without acknowledgment")]
    [InlineData("lost unacknowledged suffix")]
    [InlineData("did not repair acknowledgment")]
    [InlineData("replayed the wrong value")]
    [InlineData("reverse operation missing")]
    [InlineData("reverse received but not acknowledged")]
    [InlineData("reverse effect missing")]
    [InlineData("echoed into source outbox")]
    [InlineData("echoed into target outbox")]
    public void IncorrectIncrementalObservationFails(string defect)
    {
        var correct = Observe();
        var rejected = defect switch
        {
            "received while disconnected" => correct with { BeforeReconnect = 1 },
            "upper sequence drifted" => correct with { FirstPageUpper = 3 },
            "skipped first operation" => correct with { FirstPageSequence = 2 },
            "lost durable receive cursor" => correct with { ReceivedWithoutAcknowledgment = 0 },
            "advanced without acknowledgment" => correct with { SenderBeforeAcknowledgment = 1 },
            "lost unacknowledged suffix" => correct with { ResumedReceive = 1 },
            "did not repair acknowledgment" => correct with { SenderAfterAcknowledgment = 0 },
            "replayed the wrong value" => correct with { ResumedRating = 3 },
            "reverse operation missing" => correct with { ReverseReceived = 0 },
            "reverse received but not acknowledged" => correct with { ReverseAcknowledged = 0 },
            "reverse effect missing" => correct with { ReverseRating = 4 },
            "echoed into source outbox" => correct with { SourceAuthoredCount = 3 },
            "echoed into target outbox" => correct with { TargetAuthoredCount = 3 },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        Assert.ThrowsAny<XunitException>(() => Verify(rejected));
    }

    private static Observation Observe() => new(0, 2, 1, 1, 0, 2, 2, 4, 1, 1, 5, 2, 1);
}
