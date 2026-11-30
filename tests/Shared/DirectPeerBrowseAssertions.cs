using BeetsMan.Desktop.Application.Library;
using Xunit;

namespace BeetsMan.Testing;

/// <summary>Checks the regular Library query against an explicitly selected shared catalog.</summary>
/// <remarks>2026-11-30: Bind TEST-PEERSYNC-001 to familiar browse behavior, cursor isolation and private edits.</remarks>
internal static class DirectPeerBrowseAssertions
{
    internal sealed record Observation(string SharedTitle, string PrivateTitle, string? Artist, string? Album, string? Genre,
        int? Year, int? SharedRating, int? StagedRating, int? PrivateRating, int? RevertedRating, Guid[] PlaylistOccurrences,
        string[] GroupedTitles, int PageSize, string? FollowingTitle, string? StalePageCode, string? PrivateCursorCode,
        string? WrongBindingCode, TrackAvailability SharedAvailability, TrackAvailability PrivateAvailability, bool RetainedAfterRevoke);

    internal static void Verify(Observation observed, Guid firstOccurrence, Guid secondOccurrence)
    {
        Assert.Equal("Amber Shared", observed.SharedTitle);
        Assert.Equal("Private copy", observed.PrivateTitle);
        Assert.Equal("Shared Artist", observed.Artist);
        Assert.Equal("Shared Album", observed.Album);
        Assert.Equal("Folk", observed.Genre);
        Assert.Equal(2024, observed.Year);
        Assert.Equal(1, observed.SharedRating);
        Assert.Equal(4, observed.StagedRating);
        Assert.Equal(5, observed.PrivateRating);
        Assert.Equal(1, observed.RevertedRating);
        Assert.Equal(new[] { firstOccurrence, secondOccurrence }, observed.PlaylistOccurrences);
        Assert.Equal(new[] { "Zebra Shared", "Amber Shared" }, observed.GroupedTitles);
        Assert.Equal(100, observed.PageSize);
        Assert.Equal("Shared page 100", observed.FollowingTitle);
        Assert.Equal("stale-catalog-cursor", observed.StalePageCode);
        Assert.Equal("invalid-catalog-cursor", observed.PrivateCursorCode);
        Assert.Equal("direct-peer-catalog-unavailable", observed.WrongBindingCode);
        Assert.Equal(TrackAvailability.Unavailable, observed.SharedAvailability);
        Assert.Equal(TrackAvailability.Downloaded, observed.PrivateAvailability);
        Assert.True(observed.RetainedAfterRevoke);
    }
}
