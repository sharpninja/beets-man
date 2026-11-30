using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Proves the peer channel assertions discriminate scripted transport outcomes.</summary>
/// <remarks>2026-11-29: Validate the TEST-PEERSYNC-001 control transport fixture before production TLS binding.</remarks>
public sealed class DirectPeerControlMockTests
{
    /// <summary>Exercises the independently pinned successful and rejected channel observations.</summary>
    [Fact]
    public void ControlChannel_MatchesContract() => DirectPeerControlAssertions.Verify(Observe());

    /// <summary>Rejects incorrect results at each consent transport boundary.</summary>
    [Theory]
    [InlineData("no client identity")]
    [InlineData("lost hello")]
    [InlineData("changed proposal")]
    [InlineData("matching pins fail")]
    [InlineData("accepts another server key")]
    [InlineData("accepts another client key")]
    [InlineData("accepts data before agreement")]
    [InlineData("allocates oversized frame")]
    public void ControlAssertionsRejectInvalidObservations(string defect)
    {
        var valid = Observe();
        var invalid = defect switch
        {
            "no client identity" => valid with { BothKeysObserved = false },
            "lost hello" => valid with { ExactHello = false },
            "changed proposal" => valid with { ExactProposal = false },
            "matching pins fail" => valid with { PinsAccepted = false },
            "accepts another server key" => valid with { WrongServerPinRejected = false },
            "accepts another client key" => valid with { WrongClientPinRejected = false },
            "accepts data before agreement" => valid with { UnknownKindRejected = false },
            "allocates oversized frame" => valid with { OversizedFrameRejected = false },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        Assert.ThrowsAny<XunitException>(() => DirectPeerControlAssertions.Verify(invalid));
    }

    private static DirectPeerControlAssertions.Observations Observe()
    {
        var script = new Queue<(string Request, string Reply)>(new[]
        {
            ("pair", "server-key/client-key"), ("hello", "nonce-1"), ("proposal", "term-digest-1"), ("reconnect", "connected"),
            ("wrong-server-key", "identity-rejected"), ("wrong-client-key", "identity-rejected"),
            ("pre-agreement-data", "control-only"), ("oversize", "frame-rejected")
        });

        string Receive(string request)
        {
            var reply = script.Dequeue();
            Assert.Equal(request, reply.Request);
            return reply.Reply;
        }

        return new(string.Equals("server-key/client-key", Receive("pair"), StringComparison.Ordinal),
            string.Equals("nonce-1", Receive("hello"), StringComparison.Ordinal), string.Equals("term-digest-1", Receive("proposal"), StringComparison.Ordinal),
            string.Equals("connected", Receive("reconnect"), StringComparison.Ordinal), string.Equals("identity-rejected", Receive("wrong-server-key"), StringComparison.Ordinal),
            string.Equals("identity-rejected", Receive("wrong-client-key"), StringComparison.Ordinal), string.Equals("control-only", Receive("pre-agreement-data"), StringComparison.Ordinal),
            string.Equals("frame-rejected", Receive("oversize"), StringComparison.Ordinal));
    }
}
