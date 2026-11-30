using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Proves the pairing integration assertions before the TLS and LiteDB layers are composed.</summary>
/// <remarks>2026-11-29: Establish the mock-first TEST-PEERSYNC-001 pairing exchange evidence.</remarks>
public sealed class DirectPeerPairingMockTests
{
    /// <summary>Reads the complete two-peer agreement and revocation script.</summary>
    [Fact]
    public void PairingOverControl_MatchesContract() => DirectPeerPairingAssertions.Verify(Observe());

    /// <summary>Demonstrates that independently wrong receipts fail the corresponding assertions.</summary>
    [Theory]
    [InlineData("different reviews")]
    [InlineData("one-sided activates")]
    [InlineData("second approval lost")]
    [InlineData("sender substitution")]
    [InlineData("term substitution")]
    [InlineData("replay advances revision")]
    [InlineData("revoke stays local")]
    [InlineData("late approval restores access")]
    public void PairingAssertionsRejectInvalidObservations(string defect)
    {
        var expected = Observe();
        var changed = defect switch
        {
            "different reviews" => expected with { SameReview = false },
            "one-sided activates" => expected with { PendingAfterFirstApproval = false },
            "second approval lost" => expected with { BothActiveAfterSecondApproval = false },
            "sender substitution" => expected with { WrongSenderRejected = false },
            "term substitution" => expected with { AlteredTermsRejected = false },
            "replay advances revision" => expected with { ReplayRetainsRevision = false },
            "revoke stays local" => expected with { RevokedBothSides = false },
            "late approval restores access" => expected with { LateApprovalRejected = false },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        Assert.ThrowsAny<XunitException>(() => DirectPeerPairingAssertions.Verify(changed));
    }

    private static DirectPeerPairingAssertions.Observations Observe()
    {
        var replies = new Queue<(string Step, string Initiator, string Responder)>(new[]
        {
            ("review", "terms:19", "terms:19"), ("approve once", "pending:2", "pending:2"), ("approve both", "active:3", "active:3"),
            ("wrong signer", "invalid-proof", "active:3"), ("altered terms", "active:3", "invalid-proof"),
            ("reconnect and replay", "active:3", "active:3"), ("revoke", "revoked:4", "revoked:4"), ("late approve", "agreement-revoked", "revoked:4")
        });

        bool ObserveBoth(string step, string initiator, string responder) => replies.Dequeue() == (step, initiator, responder);

        return new(ObserveBoth("review", "terms:19", "terms:19"), ObserveBoth("approve once", "pending:2", "pending:2"),
            ObserveBoth("approve both", "active:3", "active:3"), ObserveBoth("wrong signer", "invalid-proof", "active:3"),
            ObserveBoth("altered terms", "active:3", "invalid-proof"), ObserveBoth("reconnect and replay", "active:3", "active:3"),
            ObserveBoth("revoke", "revoked:4", "revoked:4"), ObserveBoth("late approve", "agreement-revoked", "revoked:4"));
    }
}
