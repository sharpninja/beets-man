using Xunit;

namespace BeetsMan.Testing;

/// <summary>Checks ordered playlist edits and durable replay in the selected receiving catalog.</summary>
/// <remarks>2026-11-30: Bind TEST-PEERSYNC-001 to private drafts, reviewed commits and isolated playlist identities.</remarks>
internal static class DirectPeerSharedPlaylistAssertions
{
    internal sealed record Observations(Guid[] OriginalOccurrences, Guid[] ReceivedOccurrences, Guid[] PrivateOccurrences,
        string? RemoteBeforeSave, string? RemoteWhileStaged, string? RemoteAfterRevert, string? RemoteAfterCommit,
        string? RemoteAfterSave, string? PrivateName, bool PrivateDraftIsolated, bool ExactSaveReplay, int RecoveredSaves,
        string? StaleSave, bool BothStagesBoundToOneVersion);

    internal static void Verify(Observations actual)
    {
        Assert.Equal(2, actual.OriginalOccurrences.Length);
        Assert.Equal(2, actual.OriginalOccurrences.Distinct().Count());
        Assert.Equal(actual.OriginalOccurrences.Reverse(), actual.ReceivedOccurrences);
        Assert.Equal(actual.OriginalOccurrences, actual.PrivateOccurrences);
        Assert.Equal("Shared baseline", actual.RemoteBeforeSave);
        Assert.Equal("Shared baseline", actual.RemoteWhileStaged);
        Assert.Equal("Shared baseline", actual.RemoteAfterRevert);
        Assert.Equal("Approved playlist", actual.RemoteAfterCommit);
        Assert.Equal("Updated playlist", actual.RemoteAfterSave);
        Assert.Equal("Private playlist", actual.PrivateName);
        Assert.True(actual.PrivateDraftIsolated);
        Assert.True(actual.ExactSaveReplay);
        Assert.Equal(1, actual.RecoveredSaves);
        Assert.Equal("stale-saved-playlist", actual.StaleSave);
        Assert.True(actual.BothStagesBoundToOneVersion);
    }
}
