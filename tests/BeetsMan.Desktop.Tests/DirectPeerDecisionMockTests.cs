using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Testing;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Exercises decision and revocation assertions independently of the production adapters.</summary>
/// <remarks>2026-11-29: Establish the TEST-PEERSYNC-001 mock gate before implementing CQRS control and delivery.</remarks>
public sealed class DirectPeerDecisionMockTests
{
    /// <summary>Accepts the independent lifecycle observations for mutual approval and offline revocation.</summary>
    [Fact]
    public void DecisionsMatchContract() => DirectPeerDecisionAssertions.Verify(Observe());

    /// <summary>Rejects each incorrect judgment, replay, or delivery observation.</summary>
    [Theory]
    [InlineData("wrong comparison")]
    [InlineData("stale accepted")]
    [InlineData("unilateral authority")]
    [InlineData("different repeat")]
    [InlineData("operation changed")]
    [InlineData("second pending")]
    [InlineData("changed remote permissions")]
    [InlineData("offline declared delivered")]
    [InlineData("kept active")]
    [InlineData("revision mismatch")]
    [InlineData("never delivered")]
    [InlineData("refusal ignored")]
    public void DecisionAssertionsRejectWrongObservations(string defect)
    {
        var expected = Observe();
        var invalid = defect switch
        {
            "wrong comparison" => expected with { WrongFingerprint = new Outcome<DirectPeerProposalDecision>.Success(expected.First) },
            "stale accepted" => expected with { Stale = new Outcome<DirectPeerProposalDecision>.Success(expected.First) },
            "unilateral authority" => expected with { First = expected.First with { AgreementId = expected.Id } },
            "different repeat" => expected with { Replayed = expected.Second },
            "operation changed" => expected with { Changed = new Outcome<DirectPeerProposalDecision>.Success(expected.First) },
            "second pending" => expected with { Second = expected.First },
            "changed remote permissions" => expected with { RemoteActive = expected.RemoteActive with { Terms = expected.RemoteActive.Terms with { AudioDirections = DirectPeerDirections.ResponderToInitiator } } },
            "offline declared delivered" => expected with { OfflineRevoke = expected.ObservedRevoke },
            "kept active" => expected with { LocalRevoked = expected.LocalActive },
            "revision mismatch" => expected with { RemoteRevoked = expected.RemoteRevoked with { Revision = 5 } },
            "never delivered" => expected with { ObservedRevoke = expected.OfflineRevoke },
            "refusal ignored" => expected with { ApproveRefusal = new Outcome<DirectPeerProposalDecision>.Success(expected.Second) },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        Assert.ThrowsAny<XunitException>(() => DirectPeerDecisionAssertions.Verify(invalid));
    }

    private static DirectPeerDecisionAssertions.Observations Observe()
    {
        var id = new Guid("2068dd60-e574-4cb5-a382-848db6758ddd");
        DirectPeerIdentity initiator = new(new("592ae459-9cb9-4a49-9774-464446a2cf21"), new string('1', 64));
        DirectPeerIdentity responder = new(new("fdc15506-a7cd-4159-84b5-60a23651ef59"), new string('2', 64));
        DirectPeerTerms terms = new(new("a7d73a5e-3142-4b24-9298-78fedd5d84c5"), initiator.InstanceId, DirectPeerRecordKinds.Catalog,
            DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator, DirectPeerDirections.None);
        var fingerprint = new string('3', 64);
        DirectPeerProposalReview review = new(id, 2, initiator, responder, terms, fingerprint, fingerprint,
            new(2026, 11, 30, 4, 38, 0, TimeSpan.Zero), DirectPeerProposalStatus.Pending, true, false);
        DirectPeerProposalDecision pending = new(review, null);
        DirectPeerProposalDecision accepted = new(review with { Revision = 3, Status = DirectPeerProposalStatus.Accepted, RemotelyApproved = true }, id);
        DirectPeerAgreementProjection active = new(id, responder, terms, 3, false, null, null, 0, null, null, [], 0);
        DirectPeerRevocationReceipt withdrawal = new(id, 4, true);
        return new(id, new Outcome<DirectPeerProposalDecision>.Invalid([new("direct-peer-fingerprint-mismatch")]),
            new Outcome<DirectPeerProposalDecision>.Conflict("direct-peer-proposal-changed", 1), pending, pending with { },
            new Outcome<DirectPeerProposalDecision>.Conflict("direct-peer-operation-reused", 2), accepted, active, active with { Peer = initiator },
            withdrawal, active with { IsRevoked = true, Revision = 4 }, active with { IsRevoked = true, Revision = 4, Peer = initiator },
            withdrawal with { AwaitingPeerObservation = false }, review with { Status = DirectPeerProposalStatus.Refused, LocallyApproved = false },
            new Outcome<DirectPeerProposalDecision>.Invalid([new("direct-peer-proposal-refused")]));
    }
}
