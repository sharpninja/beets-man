using BeetsMan.Testing;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Proves the discovery lifecycle checks using isolated, scripted desktop observations.</summary>
/// <remarks>2026-11-29: Establish the TEST-PEERSYNC-001 multicast lifecycle mock gate.</remarks>
public sealed class DirectPeerLanMockTests
{
    /// <summary>Accepts reciprocal visibility with distinct equal-label peers and protected restart behavior.</summary>
    [Fact]
    public void LifecycleMatchesContract() => DirectPeerLanAssertions.Verify(Observe());

    /// <summary>Shows that losing any part of the lifecycle fails the assertion before transport implementation.</summary>
    [Theory]
    [InlineData("initial opt-in")]
    [InlineData("duplicate labels")]
    [InlineData("reciprocal visibility")]
    [InlineData("self observation")]
    [InlineData("goodbye")]
    [InlineData("stop")]
    [InlineData("restart identity")]
    [InlineData("restart observation")]
    public void LifecycleRejectsWrongObservations(string defect)
    {
        var expected = Observe();
        var invalid = defect switch
        {
            "initial opt-in" => expected with { OffInitially = false },
            "duplicate labels" => expected with { FromA = [expected.PeerB] },
            "reciprocal visibility" => expected with { FromB = [expected.PeerC] },
            "self observation" => expected with { FromB = [.. expected.FromB, expected.PeerB] },
            "goodbye" => expected with { AfterGoodbye = expected.FromA },
            "stop" => expected with { Stopped = false },
            "restart identity" => expected with { ReplacementB = expected.PeerB },
            "restart observation" => expected with { AfterRestart = expected.FromA },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        Assert.ThrowsAny<XunitException>(() => DirectPeerLanAssertions.Verify(invalid));
    }

    private static DirectPeerLanAssertions.Observations Observe()
    {
        Guid observer = new("10000000-0000-0000-0000-000000000001");
        Guid peerB = new("10000000-0000-0000-0000-000000000002");
        Guid peerC = new("10000000-0000-0000-0000-000000000003");
        Guid restarted = new("10000000-0000-0000-0000-000000000004");
        var snapshots = new Queue<Guid[]>([[peerB, peerC], [observer, peerC], [peerC], [peerC, restarted]]);
        return new(true, observer, peerB, peerC, snapshots.Dequeue(), snapshots.Dequeue(), snapshots.Dequeue(), true, restarted, snapshots.Dequeue());
    }
}
