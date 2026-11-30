using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Defines the direct peer identity behavior shared by the mock and persistence tests.</summary>
/// <remarks>2026-11-29: Pin restart and key-loss observations for FR-PEERSYNC-001#ac-mutual-agreement and TEST-PEERSYNC-001.</remarks>
internal static class DirectPeerIdentityAssertions
{
    /// <summary>Records first provisioning, reopen, and fail-closed key handling.</summary>
    internal sealed record Observations(bool FirstKeyPersisted, bool SameIdentityAfterReopen, bool MissingKeyFailsClosed,
        bool ChangedKeyFailsClosed, bool KeepsSavedPin, bool MissingOrChangedNeverCreatesKey);

    /// <summary>Requires stable identity and rejects any key substitution without a new agreement.</summary>
    internal static void Verify(Observations observed)
    {
        Assert.True(observed.FirstKeyPersisted);
        Assert.True(observed.SameIdentityAfterReopen);
        Assert.True(observed.MissingKeyFailsClosed);
        Assert.True(observed.ChangedKeyFailsClosed);
        Assert.True(observed.KeepsSavedPin);
        Assert.True(observed.MissingOrChangedNeverCreatesKey);
    }
}
