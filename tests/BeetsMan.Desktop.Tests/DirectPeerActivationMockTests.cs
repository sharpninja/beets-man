using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Testing;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Proves the opt-in assertions on independent CQRS outcomes before binding the normal desktop.</summary>
/// <remarks>2026-11-29: Establish the TEST-PEERSYNC-001 desktop activation mock gate.</remarks>
public sealed class DirectPeerActivationMockTests
{
    /// <summary>Accepts the scripted lifecycle with one recoverable key-vault error.</summary>
    [Fact]
    public void OptInLifecycleMatchesContract() => DirectPeerActivationAssertions.Verify(Observe());

    /// <summary>Rejects each state drift and premature key request.</summary>
    [Theory]
    [InlineData("auto start")]
    [InlineData("stale mutation")]
    [InlineData("untyped failure")]
    [InlineData("discard opt in")]
    [InlineData("retry bumps revision")]
    [InlineData("restart idle")]
    [InlineData("keep socket on disable")]
    [InlineData("forget opt out")]
    [InlineData("provision twice on restart")]
    public void OptInLifecycleRejectsWrongObservations(string defect)
    {
        var expected = Observe();
        var invalid = defect switch
        {
            "auto start" => expected with { Initial = expected.Initial with { IsRunning = true } },
            "stale mutation" => expected with { Stale = new Outcome<DirectPeerDiscoveryState>.Success(expected.Retried) },
            "untyped failure" => expected with { EnableFailure = new Outcome<DirectPeerDiscoveryState>.DependencyFailure("unknown", false) },
            "discard opt in" => expected with { Idle = expected.Initial },
            "retry bumps revision" => expected with { Retried = expected.Retried with { PreferenceRevision = 2 } },
            "restart idle" => expected with { Restarted = expected.Idle },
            "keep socket on disable" => expected with { Disabled = expected.Disabled with { IsRunning = true } },
            "forget opt out" => expected with { ReopenedOff = expected.Restarted },
            "provision twice on restart" => expected with { KeyRequests = [true, true, true] },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        Assert.ThrowsAny<XunitException>(() => DirectPeerActivationAssertions.Verify(invalid));
    }

    private static DirectPeerActivationAssertions.Observations Observe()
    {
        var outcomes = new Queue<DirectPeerDiscoveryState>([
            new(false, false, 0, 0, []), new(true, false, 1, 0, []), new(true, true, 1, 1, []),
            new(true, true, 1, 1, []), new(false, false, 2, 2, []), new(false, false, 2, 0, [])]);
        return new(outcomes.Dequeue(), new Outcome<DirectPeerDiscoveryState>.Conflict("direct-peer-discovery-preference-changed", 0),
            new Outcome<DirectPeerDiscoveryState>.DependencyFailure("direct-peer-key-service-unavailable", true),
            outcomes.Dequeue(), outcomes.Dequeue(), outcomes.Dequeue(), outcomes.Dequeue(), outcomes.Dequeue(), [true, true, false]);
    }
}
