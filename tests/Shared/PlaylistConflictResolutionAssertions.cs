using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Replication;
using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Checks the recorded playlist conflict, exact ordered intent, and independent host and local outcomes.</summary>
/// <remarks>2026-11-27: Cover the existing STB09 and STB19 recovery choices for TEST-RECORDS-001/002 and FR-RECORDS-001#ac-offline.</remarks>
internal static class PlaylistConflictResolutionAssertions
{
    internal static readonly Guid Playlist = new("300dbff8-fc07-48c3-a37d-1ccd0e270e1e");
    internal static readonly Guid Conflict = new("b644c7aa-6f00-4bda-9ed4-395351e83a0c");
    internal static readonly Guid Resolution = new("6027bc08-f04a-4fc5-a1e9-5dfd9ef94ce4");
    internal static readonly Guid Draft = new("4c858cbe-3000-46fa-a0bd-48d4f5352c3a");
    internal static readonly Guid Harbor = new("f5cd0380-f4fb-478b-bf2e-10cf2f28ec64");
    internal static readonly Guid Night = new("b2822dfc-ae4c-4cf7-87f4-3e77d045eb1e");
    internal static readonly PlaylistEntry First = new(new("fd311ca4-d05b-41ee-ab09-11d1578c08c7"), Harbor);
    internal static readonly PlaylistEntry Second = new(new("0686136d-13fe-4ace-a680-e1eeee4a4b78"), Night);
    internal static readonly PlaylistEntry Repeat = new(new("de586cd1-2e31-4da8-8f3c-3b8b0aefefcb"), Harbor);

    /// <summary>Records the live observations at the same stages for both resolution paths.</summary>
    internal sealed record Evidence(Guid ConflictId, Guid PlaylistId, Guid DraftId, long HostRevision, string HostTitle, string LocalTitle,
        ImmutableArray<PlaylistEntry> HostOrder, ImmutableArray<PlaylistEntry> LocalOrder, string StaleCode, bool StalePreservesConflict,
        ReplicaConflictReceipt Decision, ReplicaConflictReceipt Replay, string ChangedReplayCode, bool OriginalSaveCannotRepublish,
        long FinalHostRevision, ImmutableArray<PlaylistEntry> FinalHostOrder, ImmutableArray<PlaylistEntry> FinalPrivateOrder,
        Guid? OutboundOperation, long? OutboundExpectedRevision, int Publications, bool ConflictSettled, bool UnrelatedEditPreserved);

    /// <summary>Verifies the shown comparison and the published or retained result, including repeated track occurrences.</summary>
    internal static void Verify(ReplicaResolution resolution, Evidence evidence)
    {
        Assert.Equal((Conflict, Playlist, Draft, 7L, "Host set", "Local set"),
            (evidence.ConflictId, evidence.PlaylistId, evidence.DraftId, evidence.HostRevision, evidence.HostTitle, evidence.LocalTitle));
        Assert.Equal([First, Second], evidence.HostOrder);
        Assert.Equal([Second, First, Repeat], evidence.LocalOrder);
        Assert.Equal("stale-replica-conflict", evidence.StaleCode);
        Assert.True(evidence.StalePreservesConflict);
        Assert.Equal(Conflict, evidence.Decision.ConflictId);
        Assert.Equal(resolution, evidence.Decision.Resolution);
        Assert.Equal(evidence.Decision, evidence.Replay);
        Assert.Equal("operation-intent-mismatch", evidence.ChangedReplayCode);
        Assert.True(evidence.OriginalSaveCannotRepublish);
        Assert.True(evidence.ConflictSettled);
        Assert.True(evidence.UnrelatedEditPreserved);
        Assert.Equal([Second, First, Repeat], evidence.FinalPrivateOrder);
        if (resolution == ReplicaResolution.KeepHost)
        {
            Assert.Equal(7, evidence.FinalHostRevision);
            Assert.Equal([First, Second], evidence.FinalHostOrder);
            Assert.Null(evidence.OutboundOperation);
            Assert.Null(evidence.OutboundExpectedRevision);
            Assert.Equal(0, evidence.Publications);
        }
        else
        {
            Assert.Equal(8, evidence.FinalHostRevision);
            Assert.Equal([Second, First, Repeat], evidence.FinalHostOrder);
            Assert.Equal(Resolution, evidence.OutboundOperation);
            Assert.Equal(7, evidence.OutboundExpectedRevision);
            Assert.Equal(1, evidence.Publications);
        }
    }
}
