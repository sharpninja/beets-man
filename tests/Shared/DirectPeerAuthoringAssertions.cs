using Xunit;

namespace BeetsMan.Testing;

/// <summary>Checks committed playlist and listener records through the authored direct peer stream.</summary>
/// <remarks>2026-11-29: Share TEST-PEERSYNC-001 assertions for FR-PEERSYNC-001#ac-committed-records and FR-LIBRARY-002 private batching.</remarks>
internal static class DirectPeerAuthoringAssertions
{
    internal sealed record Observations(Guid TrackId, Guid[] ExpectedOccurrences, Guid[] ReceivedOccurrences, Guid[] ReceivedTracks,
        bool StagedPlaylistVisible, bool RevertedPlaylistVisible, bool StagedFavoriteVisible, bool CommittedFavoriteVisible,
        bool FavoriteRemovalVisible, bool LocalPlayPending, bool SamePlayOnReplay, int ReceivedPlays, Guid ReceivedPlayId, Guid ExpectedPlayId,
        bool SamePlaylistReceipt, bool PrivateDraftVisible, bool OwnLibraryPreserved);

    internal static void Verify(Observations actual)
    {
        Assert.Equal(2, actual.ExpectedOccurrences.Length);
        Assert.Equal(2, actual.ExpectedOccurrences.Distinct().Count());
        Assert.Equal(actual.ExpectedOccurrences, actual.ReceivedOccurrences);
        Assert.Equal(new[] { actual.TrackId, actual.TrackId }, actual.ReceivedTracks);
        Assert.False(actual.StagedPlaylistVisible);
        Assert.False(actual.RevertedPlaylistVisible);
        Assert.False(actual.StagedFavoriteVisible);
        Assert.True(actual.CommittedFavoriteVisible);
        Assert.False(actual.FavoriteRemovalVisible);
        Assert.False(actual.LocalPlayPending);
        Assert.True(actual.SamePlayOnReplay);
        Assert.Equal(1, actual.ReceivedPlays);
        Assert.Equal(actual.ExpectedPlayId, actual.ReceivedPlayId);
        Assert.True(actual.SamePlaylistReceipt);
        Assert.False(actual.PrivateDraftVisible);
        Assert.True(actual.OwnLibraryPreserved);
    }
}
