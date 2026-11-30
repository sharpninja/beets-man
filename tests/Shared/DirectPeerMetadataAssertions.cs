using Xunit;

namespace BeetsMan.Testing;

/// <summary>Checks metadata editing through the selected catalog, including its approval boundary.</summary>
/// <remarks>2026-11-30: Bind TEST-PEERSYNC-001 to ordinary tag reads, writes and reviewed replication.</remarks>
internal static class DirectPeerMetadataAssertions
{
    internal sealed record Observation(string InitialTitle, string LocalStaged, string RemoteWhileStaged, string Reverted,
        string FinalTitle, string FinalArtist, string FinalAlbum, string FinalAlbumArtist, string FinalYear, bool ClearedGenre,
        int? MixedBatchRating, string PrivateTitle, bool OriginalMediaKept, bool AcceptedReceiptReplays, bool JobPublished,
        string? StaleCode, string? ChangedReplayCode, string? RevokedCode, bool CompatibleArtistConverged);

    internal static void Verify(Observation actual)
    {
        Assert.Equal("Shared original", actual.InitialTitle);
        Assert.Equal("Draft title", actual.LocalStaged);
        Assert.Equal("Shared original", actual.RemoteWhileStaged);
        Assert.Equal("Shared original", actual.Reverted);
        Assert.Equal("Approved title", actual.FinalTitle);
        Assert.Equal("New artist", actual.FinalArtist);
        Assert.Equal("Reviewed album", actual.FinalAlbum);
        Assert.Equal("Reviewed album artist", actual.FinalAlbumArtist);
        Assert.Equal("2025", actual.FinalYear);
        Assert.True(actual.ClearedGenre);
        Assert.Equal(4, actual.MixedBatchRating);
        Assert.Equal("Private title", actual.PrivateTitle);
        Assert.True(actual.OriginalMediaKept);
        Assert.True(actual.AcceptedReceiptReplays);
        Assert.True(actual.JobPublished);
        Assert.Equal("stale-track-tags", actual.StaleCode);
        Assert.Equal("operation-intent-mismatch", actual.ChangedReplayCode);
        Assert.Equal("direct-peer-catalog-read-only", actual.RevokedCode);
        Assert.True(actual.CompatibleArtistConverged);
    }
}
