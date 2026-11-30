using BeetsMan.Desktop.Application.Replication;
using Xunit;
using Xunit.Sdk;
using static BeetsMan.Desktop.Tests.PlaylistConflictResolutionAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Proves the playlist resolution checks with independently scripted results before binding LiteDB.</summary>
/// <remarks>2026-11-27: Exercise both recorded decisions and deliberate rejections for TEST-RECORDS-001 and FR-RECORDS-001#ac-offline.</remarks>
public sealed class PlaylistConflictResolutionMockTests
{
    /// <summary>Checks the same assertions for Keep host and Reapply local.</summary>
    [Theory]
    [InlineData(ReplicaResolution.KeepHost)]
    [InlineData(ReplicaResolution.ReapplyLocal)]
    public void OfflinePlaylistResolution_MatchesContract(ReplicaResolution choice) => Verify(choice, Script(choice));

    /// <summary>Ensures the contract rejects stale decisions, lost order, changed or premature writes, and unrelated changes.</summary>
    [Theory]
    [InlineData("stale overwrites")]
    [InlineData("duplicate lost")]
    [InlineData("wrong revision")]
    [InlineData("changed operation")]
    [InlineData("old save republishes")]
    [InlineData("keep host publishes")]
    [InlineData("other pending lost")]
    public void AssertionsRejectBrokenResolution(string defect)
    {
        var choice = defect == "keep host publishes" ? ReplicaResolution.KeepHost : ReplicaResolution.ReapplyLocal;
        var example = Script(choice);
        var broken = defect switch
        {
            "stale overwrites" => example with { StalePreservesConflict = false },
            "duplicate lost" => example with { LocalOrder = [Second, First] },
            "wrong revision" => example with { OutboundExpectedRevision = 6 },
            "changed operation" => example with { OutboundOperation = Guid.Empty },
            "old save republishes" => example with { OriginalSaveCannotRepublish = false },
            "keep host publishes" => example with { Publications = 1 },
            "other pending lost" => example with { UnrelatedEditPreserved = false },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        Assert.ThrowsAny<XunitException>(() => Verify(choice, broken));
    }

    private static Evidence Script(ReplicaResolution choice)
    {
        var receipt = new ReplicaConflictReceipt(Conflict, choice, null);
        return choice == ReplicaResolution.KeepHost
            ? new(Conflict, Playlist, Draft, 7, "Host set", "Local set", [First, Second], [Second, First, Repeat], "stale-replica-conflict",
                true, receipt, receipt with { }, "operation-intent-mismatch", true, 7, [First, Second], [Second, First, Repeat],
                null, null, 0, true, true)
            : new(Conflict, Playlist, Draft, 7, "Host set", "Local set", [First, Second], [Second, First, Repeat], "stale-replica-conflict",
                true, receipt, receipt with { }, "operation-intent-mismatch", true, 8, [Second, First, Repeat], [Second, First, Repeat],
                Resolution, 7, 1, true, true);
    }
}
