using Xunit;

namespace BeetsMan.Testing;

/// <summary>Observes rejection of an Album playback request after its captured native catalog changes.</summary>
/// <remarks>2026-12-29: Verify the scoped lookup boundary for FR-PLAYQUEUE-001#ac-check-persistence and FR-TRACKVERSION-001#ac-album-precedence.</remarks>
internal static class NativeAlbumPlaybackAssertions
{
    /// <summary>Requires rejection before accessing another catalog or starting audio.</summary>
    /// <remarks>2026-12-29: Preserve the captured Album owner for TEST-PLAYQUEUE-001#ac-mock-then-bind.</remarks>
    internal static void VerifyStaleOwner(string code, int recordingLookups, int audioStarts)
    {
        Assert.Equal("album-playback-owner-changed", code);
        Assert.Equal(0, recordingLookups);
        Assert.Equal(0, audioStarts);
    }
}
