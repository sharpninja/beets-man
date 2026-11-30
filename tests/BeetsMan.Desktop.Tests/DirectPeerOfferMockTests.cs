using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Testing;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Exercises independent proposal and replay observations before the outgoing transport is bound.</summary>
/// <remarks>2026-11-29: Prove the TEST-PEERSYNC-001 assertions before creating application and persistence routes.</remarks>
public sealed class DirectPeerOfferMockTests
{
    /// <summary>Accepts a stable receipt from two peers and a replay of the same operation.</summary>
    [Fact]
    public void OfferAndRetryMatchContract() => DirectPeerOfferAssertions.Verify(Observe());

    /// <summary>Shows that digest changes, replays, stale choices, and unauthorized agreements are rejected.</summary>
    [Theory]
    [InlineData("new proposal")]
    [InlineData("changed terms")]
    [InlineData("wrong fingerprint")]
    [InlineData("retry extends expiry")]
    [InlineData("automatic approval")]
    [InlineData("operation reuse")]
    [InlineData("stale candidate")]
    [InlineData("duplicate remote")]
    [InlineData("agreement exists")]
    public void OfferAssertionsRejectWrongObservations(string defect)
    {
        var expected = Observe();
        var bad = defect switch
        {
            "new proposal" => expected with { Replayed = expected.Receipt with { ProposalId = Guid.Empty } },
            "changed terms" => expected with { Terms = expected.Terms with { LibraryId = Guid.Empty } },
            "wrong fingerprint" => expected with { Remote = expected.Receipt with { Fingerprint = new string('F', 64) } },
            "retry extends expiry" => expected with { Replayed = expected.Receipt with { ExpiresAtUtc = expected.Receipt.ExpiresAtUtc.AddMinutes(1) } },
            "automatic approval" => expected with { Receipt = expected.Receipt with { LocallyApproved = true } },
            "operation reuse" => expected with { Changed = new Outcome<DirectPeerProposalReview>.Success(expected.Receipt) },
            "stale candidate" => expected with { Stale = new Outcome<DirectPeerProposalReview>.Success(expected.Receipt) },
            "duplicate remote" => expected with { RemoteOffers = 2 },
            "agreement exists" => expected with { Agreements = 1 },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        Assert.ThrowsAny<XunitException>(() => DirectPeerOfferAssertions.Verify(bad));
    }

    private static DirectPeerOfferAssertions.Observations Observe()
    {
        Guid operation = new("241a7c6e-67cc-4283-829a-5760e4c9d18f");
        DirectPeerIdentity initiator = new(new("a1107538-084b-4fe5-a62e-ef702efe27d9"), new string('1', 64));
        DirectPeerIdentity responder = new(new("1f0ac36a-9abc-4622-8f97-aeaa897e8f3f"), new string('2', 64));
        DirectPeerTerms terms = new(new("6ab6e0a0-900b-46ca-aaa0-3154fb691234"), initiator.InstanceId, DirectPeerRecordKinds.Catalog,
            DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator, DirectPeerDirections.None);
        var fingerprint = new string('3', 64);
        DirectPeerProposalReview receipt = new(operation, 1, initiator, responder, terms, fingerprint, fingerprint,
            new(2026, 11, 30, 4, 35, 0, TimeSpan.Zero), DirectPeerProposalStatus.Pending, false, false);
        var script = new Queue<DirectPeerProposalReview>([receipt, receipt with { }, receipt with { }]);
        return new(operation, terms, script.Dequeue(), script.Dequeue(), script.Dequeue(),
            new Outcome<DirectPeerProposalReview>.Conflict("direct-peer-operation-reused", 1),
            new Outcome<DirectPeerProposalReview>.Conflict("direct-peer-candidate-changed", 2), 1, 1, 0);
    }
}
