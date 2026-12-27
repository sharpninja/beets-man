using Xunit;

namespace BeetsMan.Testing;

/// <summary>Checks the saved EQ fallback displayed in Track Details without changing the assignment.</summary>
/// <remarks>2026-12-27: Bind FR-PLAYBACKPROFILE-001#ac-track-details and ac-eq-profiles to the album, genre and player fallbacks.</remarks>
internal static class TrackDetailsInheritanceAssertions
{
    /// <summary>Verifies the saved fallback label and the absence of a write caused by displaying it.</summary>
    internal static void Verify(string label, string expectedLabel, int writes)
    {
        Assert.Equal(expectedLabel, label);
        Assert.Equal(0, writes);
    }
}
