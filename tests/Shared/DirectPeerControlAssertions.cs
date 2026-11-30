using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Defines transport observations common to scripted and TLS-bound peer control tests.</summary>
/// <remarks>2026-11-29: Pin control-only framing and peer identity checks for TEST-PEERSYNC-001 and FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
internal static class DirectPeerControlAssertions
{
    /// <summary>Records observations across the pairing, pinned reconnect and rejected-frame fixtures.</summary>
    internal sealed record Observations(bool BothKeysObserved, bool ExactHello, bool ExactProposal, bool PinsAccepted,
        bool WrongServerPinRejected, bool WrongClientPinRejected, bool UnknownKindRejected, bool OversizedFrameRejected);

    /// <summary>Requires the identity and frame checks before the control exchange can satisfy the fixture.</summary>
    internal static void Verify(Observations observed)
    {
        Assert.True(observed.BothKeysObserved);
        Assert.True(observed.ExactHello);
        Assert.True(observed.ExactProposal);
        Assert.True(observed.PinsAccepted);
        Assert.True(observed.WrongServerPinRejected);
        Assert.True(observed.WrongClientPinRejected);
        Assert.True(observed.UnknownKindRejected);
        Assert.True(observed.OversizedFrameRejected);
    }
}
