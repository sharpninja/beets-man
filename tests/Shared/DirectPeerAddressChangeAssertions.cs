using Xunit;

namespace BeetsMan.Testing;

/// <summary>Verifies that a discovery address replacement invalidates the old route without granting library access.</summary>
/// <remarks>2026-12-06: Asserts the same-identity replacement required by FR-LIBRARYREPLICA-001#ac-direct-discovery.</remarks>
internal static class DirectPeerAddressChangeAssertions
{
    internal sealed record Route(Guid CandidateId, string DisplayName, string Address, long Revision);

    internal sealed record AddressChange(Route Previous, Route Replacement, Route DuplicateBefore, Route DuplicateAfter,
        Guid[] CandidateIds, string? PreviousSelectionFailure, long? CurrentRevision, int ActiveAgreements);

    /// <summary>Checks the actual route revision, stale selection and unrelated candidate against pinned expectations.</summary>
    /// <param name="observed">The independently observed discovery and agreement state.</param>
    /// <param name="original">The pinned initial route for the changing candidate.</param>
    /// <param name="duplicate">The pinned independent candidate with the same display name.</param>
    /// <param name="replacementAddress">The expected advertised destination after replacement.</param>
    internal static void Verify(AddressChange observed, Route original, Route duplicate, string replacementAddress)
    {
        Assert.Equal(original, observed.Previous);
        Assert.Equal(original.CandidateId, observed.Replacement.CandidateId);
        Assert.Equal(original.DisplayName, observed.Replacement.DisplayName);
        Assert.True(observed.Replacement.Address == replacementAddress, "replacement address was observed");
        Assert.True(observed.Replacement.Revision > original.Revision, "replacement revision advanced");
        Assert.True(observed.PreviousSelectionFailure == "direct-peer-candidate-changed" &&
            observed.CurrentRevision == observed.Replacement.Revision, "old selection was rejected at the replacement revision");
        Assert.True(observed.DuplicateBefore == duplicate && observed.DuplicateAfter == duplicate &&
            observed.CandidateIds.Order().SequenceEqual(new[] { original.CandidateId, duplicate.CandidateId }.Order()), "duplicate-name peer was retained");
        Assert.True(observed.ActiveAgreements == 0, "observation granted no agreement");
    }
}
