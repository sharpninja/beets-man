using BeetsMan.Desktop.Application.PeerSync;
using Xunit;

namespace BeetsMan.Testing;

/// <summary>Verifies the staged and published catalog observations against the approved baseline contract.</summary>
/// <remarks>2026-11-29: Share the mock and LiteDB checks for TEST-PEERSYNC-001 and FR-PEERSYNC-001#ac-library-baseline.</remarks>
internal static class DirectPeerBaselineAssertions
{
    internal static readonly Guid Library = new("92fe0f6b-99f4-4ef2-8bd3-4d6b49642da1");
    internal static readonly Guid ExistingCatalog = new("c87b023e-c97c-4786-afec-2b3e65740c57");
    internal static readonly Guid SeparateCatalog = new("53ad3a7e-ef1f-4d28-a61e-c6771f35ddd9");
    internal static readonly Guid Snapshot = new("9bdbd3cb-f841-412f-adf8-55efdcfdc797");
    internal static readonly Guid TrackOne = new("59df0fac-a58e-4412-b56f-f8e7eb11a8b6");
    internal static readonly Guid TrackTwo = new("b45eb5e3-0491-45df-810a-654d9225f0e5");
    internal const long HighWater = 27;

    /// <summary>Describes persisted state, checkpoint visibility, and the available rows in two catalogs.</summary>
    internal sealed record State(Guid? BoundCatalog, Guid? SnapshotId, int VerifiedRows, DirectPeerSyncStage Stage,
        long? SourceCheckpoint, long? LocalCheckpoint, Guid[] VisibleTracks, Guid[] OtherTracks);

    /// <summary>Captures separate observations before and after each durable storage boundary.</summary>
    internal sealed record Sequence(State Partial, State Reopened, State AfterInvalid, State Verified, State ReopenedBeforeActivation,
        State Activated, State Replayed, Guid AdmittedJob, Guid ReplayedJob);

    /// <summary>Captures typed rejections for unsafe destinations, malformed pages, expired authority, and changed replay.</summary>
    internal sealed record Rejections(string PendingAuthority, string NonemptyDestination, string ChangedOperation, string Gap,
        string WrongKey, string ChangedManifest, string ChangedRow, string BadFinalDigest, string RevokedActivation);

    /// <summary>Asserts that only a complete, verified baseline may publish its own library and both starting cursors.</summary>
    internal static void Verify(Sequence sequence, bool separate)
    {
        var prior = separate ? new[] { TrackOne } : [];
        var staged = new State(null, Snapshot, 1, DirectPeerSyncStage.StagingBaseline, null, null, [], prior);
        var verified = staged with { VerifiedRows = 2, Stage = DirectPeerSyncStage.VerifiedBaseline };
        var published = verified with { BoundCatalog = separate ? SeparateCatalog : ExistingCatalog, Stage = DirectPeerSyncStage.Incremental,
            SourceCheckpoint = HighWater, LocalCheckpoint = 0, VisibleTracks = [TrackOne, TrackTwo] };

        VerifyState(staged, sequence.Partial);
        VerifyState(staged, sequence.Reopened);
        VerifyState(staged, sequence.AfterInvalid);
        VerifyState(verified, sequence.Verified);
        VerifyState(verified, sequence.ReopenedBeforeActivation);
        VerifyState(published, sequence.Activated);
        VerifyState(published, sequence.Replayed);
        Assert.NotEqual(Guid.Empty, sequence.AdmittedJob);
        Assert.Equal(sequence.AdmittedJob, sequence.ReplayedJob);
    }

    /// <summary>Requires rejections to identify their exact cause at the application boundary.</summary>
    internal static void Verify(Rejections errors)
    {
        Assert.Equal("direct-peer-baseline-authority-unavailable", errors.PendingAuthority);
        Assert.Equal("direct-peer-baseline-destination-unavailable", errors.NonemptyDestination);
        Assert.Equal("direct-peer-operation-reused", errors.ChangedOperation);
        Assert.Equal("direct-peer-baseline-offset-mismatch", errors.Gap);
        Assert.Equal("direct-peer-baseline-authority-unavailable", errors.WrongKey);
        Assert.Equal("direct-peer-baseline-snapshot-mismatch", errors.ChangedManifest);
        Assert.Equal("direct-peer-baseline-row-mismatch", errors.ChangedRow);
        Assert.Equal("direct-peer-baseline-digest-mismatch", errors.BadFinalDigest);
        Assert.Equal("direct-peer-baseline-authority-unavailable", errors.RevokedActivation);
    }

    private static void VerifyState(State expected, State actual)
    {
        Assert.Equal(expected.BoundCatalog, actual.BoundCatalog);
        Assert.Equal(expected.SnapshotId, actual.SnapshotId);
        Assert.Equal(expected.VerifiedRows, actual.VerifiedRows);
        Assert.Equal(expected.Stage, actual.Stage);
        Assert.Equal(expected.SourceCheckpoint, actual.SourceCheckpoint);
        Assert.Equal(expected.LocalCheckpoint, actual.LocalCheckpoint);
        Assert.Equal(expected.VisibleTracks, actual.VisibleTracks);
        Assert.Equal(expected.OtherTracks, actual.OtherTracks);
    }
}
