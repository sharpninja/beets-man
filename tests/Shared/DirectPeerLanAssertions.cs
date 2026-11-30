using Xunit;

namespace BeetsMan.Testing;

/// <summary>Defines the observations required for the opt-in multicast discovery lifecycle.</summary>
/// <remarks>2026-11-29: Use the same TEST-PEERSYNC-001 lifecycle assertions on fixtures and native multicast.</remarks>
internal static class DirectPeerLanAssertions
{
    /// <summary>Describes visible selections and their local lifecycle snapshots.</summary>
    internal sealed record Observations(bool OffInitially, Guid PeerA, Guid PeerB, Guid PeerC, Guid[] FromA, Guid[] FromB, Guid[] AfterGoodbye,
        bool Stopped, Guid ReplacementB, Guid[] AfterRestart);

    /// <summary>Requires reciprocal discovery, independent duplicate labels and a new observation after restart.</summary>
    internal static void Verify(Observations result)
    {
        Assert.True(result.OffInitially);
        Assert.NotEqual(Guid.Empty, result.PeerB);
        Assert.NotEqual(Guid.Empty, result.PeerC);
        Assert.NotEqual(result.PeerB, result.PeerC);
        Assert.Equal(new[] { result.PeerB, result.PeerC }.Order(), result.FromA.Order());
        Assert.Equal(new[] { result.PeerA, result.PeerC }.Order(), result.FromB.Order());
        Assert.Equal([result.PeerC], result.AfterGoodbye);
        Assert.True(result.Stopped);
        Assert.NotEqual(Guid.Empty, result.ReplacementB);
        Assert.NotEqual(result.PeerB, result.ReplacementB);
        Assert.Equal(new[] { result.PeerC, result.ReplacementB }.Order(), result.AfterRestart.Order());
    }
}
