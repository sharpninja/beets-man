using BeetsMan.Desktop.Application.PeerSync;
using Xunit;

namespace BeetsMan.Testing;

/// <summary>Checks the first discovery activation as observed through the published ViewModel state.</summary>
/// <remarks>2026-11-30: Verify TEST-PEERSYNC-001 for FR-PEERSYNC-001#ac-discovery and FR-DISPATCH-001#ac-wait-pointer.</remarks>
internal static class DirectPeerDiscoveryPresentationAssertions
{
    internal static DirectPeerIdentity Verify(DirectPeerState initial, DirectPeerState enabled, bool blocked, Guid expectedInstance)
    {
        Assert.Null(initial.LocalIdentity);
        Assert.False(initial.Discovery.IsRunning);
        Assert.True(enabled.Discovery.Enabled);
        Assert.True(enabled.Discovery.IsRunning);
        Assert.Equal(initial.Discovery.PreferenceRevision + 1, enabled.Discovery.PreferenceRevision);
        Assert.False(blocked);
        var identity = Assert.IsType<DirectPeerIdentity>(enabled.LocalIdentity);
        Assert.NotEqual(Guid.Empty, identity.InstanceId);
        Assert.Equal(expectedInstance, identity.InstanceId);
        return identity;
    }
}
