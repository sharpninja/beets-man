using Xunit;

namespace BeetsMan.Testing;

/// <summary>Checks the backend input and durable effects of selected shared queue playback.</summary>
/// <remarks>2026-11-30: Bind FR-PLAYER-001#ac-transport, FR-RECORDS-001#ac-offline and TR-PEERSYNC-ARCH-001#ac-scoped-effects.</remarks>
internal static class DirectPeerSharedPlaybackAssertions
{
    internal sealed record Observation(string[] PreparedPaths, TimeSpan[] Positions, Guid[] SharedPlays, Guid[] PrivatePlays,
        Guid[] PeerPlays, Guid? CheckpointPlay, string? MissingMedia, int MissingMediaPrepares);

    /// <summary>Captures rejected scoped controls and any backend mutations they caused.</summary>
    /// <remarks>2026-11-30: Exercise the same-ID deck fence for TR-PEERSYNC-ARCH-001#ac-scoped-effects.</remarks>
    internal sealed record DeckObservation(string? Seek, string? ExplicitPlay, string? Pause, string? Stop, int PrivateDeckChanges);

    internal static void VerifyDeckFence(DeckObservation value)
    {
        Assert.Equal("deck-catalog-selection-changed", value.Seek);
        Assert.Equal("deck-catalog-selection-changed", value.ExplicitPlay);
        Assert.Equal("deck-catalog-selection-changed", value.Pause);
        Assert.Equal("deck-catalog-selection-changed", value.Stop);
        Assert.Equal(0, value.PrivateDeckChanges);
    }

    internal static void Verify(Observation value, string expectedPath, Guid startedPlay, Guid nextPlay)
    {
        Assert.Equal([expectedPath, expectedPath, expectedPath], value.PreparedPaths);
        Assert.Equal([TimeSpan.Zero, TimeSpan.FromSeconds(13), TimeSpan.Zero], value.Positions);
        Assert.NotEqual(startedPlay, nextPlay);
        Assert.Equal(new[] { startedPlay, nextPlay }.Order(), value.SharedPlays.Order());
        Assert.Equal(value.SharedPlays.Order(), value.PeerPlays.Order());
        Assert.Empty(value.PrivatePlays);
        Assert.Equal(nextPlay, value.CheckpointPlay);
        Assert.Equal("shared-media-unavailable", value.MissingMedia);
        Assert.Equal(0, value.MissingMediaPrepares);
    }
}
