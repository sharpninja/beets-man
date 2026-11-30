using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Defines the shared control exchange observations for two direct peer stores.</summary>
/// <remarks>2026-11-29: Pin the TEST-PEERSYNC-001 ceremony outcomes for FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
internal static class DirectPeerPairingAssertions
{
    /// <summary>Records review, approval, reconnect and revocation seen by the two peer applications.</summary>
    internal sealed record Observations(bool SameReview, bool PendingAfterFirstApproval, bool BothActiveAfterSecondApproval,
        bool WrongSenderRejected, bool AlteredTermsRejected, bool ReplayRetainsRevision, bool RevokedBothSides, bool LateApprovalRejected);

    /// <summary>Checks the agreed state must be observable at both ends before the ceremony succeeds.</summary>
    internal static void Verify(Observations observed)
    {
        Assert.True(observed.SameReview);
        Assert.True(observed.PendingAfterFirstApproval);
        Assert.True(observed.BothActiveAfterSecondApproval);
        Assert.True(observed.WrongSenderRejected);
        Assert.True(observed.AlteredTermsRejected);
        Assert.True(observed.ReplayRetainsRevision);
        Assert.True(observed.RevokedBothSides);
        Assert.True(observed.LateApprovalRejected);
    }
}
