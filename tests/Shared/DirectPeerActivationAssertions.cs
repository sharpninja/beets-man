using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using Xunit;

namespace BeetsMan.Testing;

/// <summary>Defines the durable opt-in and startup behavior on the desktop CQRS routes.</summary>
/// <remarks>2026-11-29: Use these TEST-PEERSYNC-001 lifecycle checks in both the mock and desktop suites.</remarks>
internal static class DirectPeerActivationAssertions
{
    /// <summary>Captures results and key-vault attempts from the same three workspace activations.</summary>
    internal sealed record Observations(DirectPeerDiscoveryState Initial, Outcome<DirectPeerDiscoveryState> Stale,
        Outcome<DirectPeerDiscoveryState> EnableFailure, DirectPeerDiscoveryState Idle, DirectPeerDiscoveryState Retried,
        DirectPeerDiscoveryState Restarted, DirectPeerDiscoveryState Disabled, DirectPeerDiscoveryState ReopenedOff, bool[] KeyRequests);

    /// <summary>Checks saved intent, running state, compare-and-set, retry, and skipped key provisioning on disabled startup.</summary>
    internal static void Verify(Observations result)
    {
        VerifyState(result.Initial, false, false, 0);
        var stale = Assert.IsType<Outcome<DirectPeerDiscoveryState>.Conflict>(result.Stale);
        Assert.Equal("direct-peer-discovery-preference-changed", stale.Code);
        Assert.Equal(0, stale.ActualRevision);
        var failed = Assert.IsType<Outcome<DirectPeerDiscoveryState>.DependencyFailure>(result.EnableFailure);
        Assert.Equal("direct-peer-key-service-unavailable", failed.Code);
        Assert.True(failed.Retryable);
        VerifyState(result.Idle, true, false, 1);
        VerifyState(result.Retried, true, true, 1);
        VerifyState(result.Restarted, true, true, 1);
        VerifyState(result.Disabled, false, false, 2);
        VerifyState(result.ReopenedOff, false, false, 2);
        Assert.Equal(new[] { true, true, false }, result.KeyRequests);
    }

    private static void VerifyState(DirectPeerDiscoveryState state, bool enabled, bool running, long revision)
    {
        Assert.Equal(enabled, state.Enabled);
        Assert.Equal(running, state.IsRunning);
        Assert.Equal(revision, state.PreferenceRevision);
        if (!running)
            Assert.Empty(state.Candidates);
    }
}
