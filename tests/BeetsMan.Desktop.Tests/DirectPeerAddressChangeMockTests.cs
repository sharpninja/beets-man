using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.DirectPeerAddressChangeAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Proves the same-identity discovery replacement assertions against independent scripted observations.</summary>
/// <remarks>2026-12-06: FR-LIBRARYREPLICA-001#ac-direct-discovery preserves a separate unapproved candidate.</remarks>
public sealed class DirectPeerAddressChangeMockTests
{
    private static readonly Route Original = new(new("ddda6c46-711a-4a9e-b868-2d1a8dbe583d"), "Listening Room", "192.0.2.18", 2);
    private static readonly Route Duplicate = new(new("692d08bb-4ac7-4d28-9291-cb55a73c91af"), "Listening Room", "192.0.2.21", 3);
    private const string ReplacementAddress = "192.0.2.23";

    /// <summary>Checks correct observations and the specific assertion rejected by each deliberate control.</summary>
    /// <param name="fault">The observation field the mock alters.</param>
    /// <param name="rejectedAssertion">The required rejection, or null for the positive fixture.</param>
    [Theory]
    [InlineData("none", null)]
    [InlineData("keeps old address", "replacement address was observed")]
    [InlineData("keeps old revision", "replacement revision advanced")]
    [InlineData("opens old selection", "old selection was rejected at the replacement revision")]
    [InlineData("loses duplicate", "duplicate-name peer was retained")]
    [InlineData("grants early", "observation granted no agreement")]
    public void SameIdentityAddressChangeRejectsStaleCandidate(string fault, string? rejectedAssertion)
    {
        var observation = new AddressChange(Original, Original with { Address = ReplacementAddress, Revision = 4 }, Duplicate, Duplicate,
            [Original.CandidateId, Duplicate.CandidateId], "direct-peer-candidate-changed", 4, 0);
        observation = fault switch
        {
            "keeps old address" => observation with { Replacement = observation.Replacement with { Address = Original.Address } },
            "keeps old revision" => observation with { Replacement = observation.Replacement with { Revision = Original.Revision } },
            "opens old selection" => observation with { PreviousSelectionFailure = null },
            "loses duplicate" => observation with { CandidateIds = [Original.CandidateId] },
            "grants early" => observation with { ActiveAgreements = 1 },
            _ => observation
        };

        if (rejectedAssertion is null)
        {
            Verify(observation, Original, Duplicate, ReplacementAddress);
            return;
        }

        var error = Assert.ThrowsAny<XunitException>(() => Verify(observation, Original, Duplicate, ReplacementAddress));
        Assert.Contains(rejectedAssertion, error.Message, StringComparison.Ordinal);
    }
}
