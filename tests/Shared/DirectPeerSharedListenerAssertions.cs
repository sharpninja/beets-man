using Xunit;

namespace BeetsMan.Testing;

/// <summary>Checks shared listener records, mixed batch publication and receiving catalog isolation.</summary>
/// <remarks>2026-11-30: Bind listener effects and replay to FR-PEERSYNC-001#ac-committed-records and TEST-PEERSYNC-001.</remarks>
internal static class DirectPeerSharedListenerAssertions
{
    internal sealed record Observations(bool StagedLocally, bool PublishedBeforeApproval, bool FavoriteAfterRevert, bool ApprovedFavorite,
        int? ApprovedRating, bool RemovedFavorite, bool PrivateFavorite, int? PrivateRating, int PrivatePlays, int SharedPlays,
        bool ExactSharedPlay, bool DuplicateReturnedOriginal, bool FavoriteReceiptReplayed, string? AlteredPlayFailure, string? StaleFavoriteFailure);

    internal static void Verify(Observations input)
    {
        Assert.True(input.StagedLocally);
        Assert.False(input.PublishedBeforeApproval);
        Assert.False(input.FavoriteAfterRevert);
        Assert.True(input.ApprovedFavorite);
        Assert.Equal(3, input.ApprovedRating);
        Assert.False(input.RemovedFavorite);
        Assert.True(input.PrivateFavorite);
        Assert.Equal(5, input.PrivateRating);
        Assert.Equal(1, input.PrivatePlays);
        Assert.Equal(1, input.SharedPlays);
        Assert.True(input.ExactSharedPlay);
        Assert.True(input.DuplicateReturnedOriginal);
        Assert.True(input.FavoriteReceiptReplayed);
        Assert.Equal("play-identity-mismatch", input.AlteredPlayFailure);
        Assert.Equal("stale-local-favorite", input.StaleFavoriteFailure);
    }
}
