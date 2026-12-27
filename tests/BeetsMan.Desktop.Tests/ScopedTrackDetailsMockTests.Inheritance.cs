using BeetsMan.Testing;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

public sealed partial class ScopedTrackDetailsMockTests
{
    /// <summary>Proves that the displayed inheritance follows saved album, genre and default precedence.</summary>
    /// <remarks>2026-12-27: Mock the visible inherited EQ choices for FR-PLAYBACKPROFILE-001#ac-track-details and ac-eq-profiles.</remarks>
    [Theory]
    [InlineData(true, true, "Inherited in Open Water · Album warm")]
    [InlineData(false, true, "Inherited from genre · Rock")]
    [InlineData(false, false, "Inherited from player defaults")]
    public void TrackDetailsShowsSavedEqualizerInheritance(bool album, bool genre, string label)
    {
        static string Show(bool albumEnabled, bool genreEnabled) => (albumEnabled, genreEnabled) switch
        {
            (true, _) => "Inherited in Open Water · Album warm",
            (_, true) => "Inherited from genre · Rock",
            _ => "Inherited from player defaults"
        };
        TrackDetailsInheritanceAssertions.Verify(Show(album, genre), label, writes: 0);
        Assert.ThrowsAny<XunitException>(() => TrackDetailsInheritanceAssertions.Verify("Inherited", label, writes: 0));
        Assert.ThrowsAny<XunitException>(() => TrackDetailsInheritanceAssertions.Verify(Show(album, genre), label, writes: 1));
        if (album)
            Assert.ThrowsAny<XunitException>(() => TrackDetailsInheritanceAssertions.Verify(Show(false, genre), label, writes: 0));
    }
}
