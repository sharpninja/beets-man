using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.DirectPeerSharedPlaylistAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Verifies shared playlist assertion boundaries before wiring normal playlist commands.</summary>
/// <remarks>2026-11-30: Exercise TEST-PEERSYNC-001 with independent accepted and incorrect observations.</remarks>
public sealed class DirectPeerSharedPlaylistMockTests
{
    [Fact]
    public void SelectedPlaylistKeepsOrderedOccurrencesAndPrivateDrafts() => Verify(Observe());

    [Theory]
    [InlineData("collapsed repeated track")]
    [InlineData("lost order")]
    [InlineData("edited private order")]
    [InlineData("published draft")]
    [InlineData("published staged change")]
    [InlineData("published reverted change")]
    [InlineData("lost approved change")]
    [InlineData("lost direct save")]
    [InlineData("renamed private playlist")]
    [InlineData("shared private draft key")]
    [InlineData("changed save receipt")]
    [InlineData("missing interrupted save")]
    [InlineData("accepted stale version")]
    [InlineData("split one reviewed playlist")]
    public void RejectsIncorrectSharedPlaylistObservation(string defect)
    {
        var normal = Observe();
        var invalid = defect switch
        {
            "collapsed repeated track" => normal with { ReceivedOccurrences = [normal.OriginalOccurrences[0]] },
            "lost order" => normal with { ReceivedOccurrences = normal.OriginalOccurrences },
            "edited private order" => normal with { PrivateOccurrences = normal.ReceivedOccurrences },
            "published draft" => normal with { RemoteBeforeSave = "Draft" },
            "published staged change" => normal with { RemoteWhileStaged = "Staged" },
            "published reverted change" => normal with { RemoteAfterRevert = "Reverted" },
            "lost approved change" => normal with { RemoteAfterCommit = null },
            "lost direct save" => normal with { RemoteAfterSave = "Approved playlist" },
            "renamed private playlist" => normal with { PrivateName = "Updated playlist" },
            "shared private draft key" => normal with { PrivateDraftIsolated = false },
            "changed save receipt" => normal with { ExactSaveReplay = false },
            "missing interrupted save" => normal with { RecoveredSaves = 0 },
            "accepted stale version" => normal with { StaleSave = null },
            "split one reviewed playlist" => normal with { BothStagesBoundToOneVersion = false },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        Assert.ThrowsAny<XunitException>(() => Verify(invalid));
    }

    private static Observations Observe()
    {
        Guid[] entries = [new("8b68261e-317e-44fb-8def-95aaf42f5ff3"), new("b475ab4d-76dc-4e4e-ad6a-94c8c5100aa4")];
        return new(entries, [entries[1], entries[0]], entries, "Shared baseline", "Shared baseline", "Shared baseline",
            "Approved playlist", "Updated playlist", "Private playlist", true, true, 1, "stale-saved-playlist", true);
    }
}
