using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Defines the observable rating outcomes independently of a specific catalog or presentation.</summary>
/// <remarks>2026-11-27: Pin the direct and batch behavior for TEST-LIBRARY-005, FR-LIBRARY-003#ac-track-rating, and ac-rating-batch.</remarks>
internal static class TrackRatingAssertions
{
    internal static readonly Guid Track = new("d20b3f0f-37b9-42bc-b0bf-ba6d1c03bb2c");
    internal const long InitialRevision = 12;
    internal static readonly Guid[] Occurrences =
    [
        new("8f9fb63a-3a40-4fd3-bc7e-05d4e3fbc4c8"),
        new("9dfee005-8d35-4907-8a57-ec21bc7a8582"),
        new("972bf299-10e8-4143-a760-90ec050f54e3")
    ];

    /// <summary>Records the exact command and accepted or rejected projection.</summary>
    internal sealed record Edit(Guid TrackId, long ExpectedRevision, int? Requested, string? Rejection, int? VisibleRating, long TrackRevision);

    /// <summary>Records direct outcomes, durable state, and independent user and media state.</summary>
    internal sealed record Direct(Edit Set, Edit Keyboard, Edit Stale, Edit Invalid, Edit Clear, Edit Replay, Edit ReusedOperation,
        int? ReopenedRating, int?[] DuplicateOccurrenceRatings, Guid[] PlaylistOrder, Guid[] QueueOrder, bool FavoriteUnchanged,
        bool AudioUnchanged, Guid? PlayingOccurrence);

    /// <summary>Records the ordered review item and its original track precondition.</summary>
    internal sealed record Reviewed(Guid TrackId, long ExpectedRevision, int? Before, int? After);

    /// <summary>Records the effects seen by the origin and an independent catalog across batch decisions.</summary>
    internal sealed record Batch(bool Connected, int? Staged, int? ReopenedWhileStaged, Reviewed[] Review,
        int? PeerBeforeApproval, int? LocalAfterCancel, int? LocalAfterRevert, int? PeerAfterRevert, int? OriginAfterCommit,
        int? PeerAfterCommit, long? PeerRevisionStep, int? ReopenedAfterCommit, int? ReopenedAfterClear, bool BatchModeStaysOn, bool AudioUnchanged);

    /// <summary>Checks exact set, clear, optimistic concurrency, and replay behavior.</summary>
    internal static void VerifyDirect(Direct direct)
    {
        Assert.Equal(new Edit(Track, InitialRevision, 4, null, 4, 13), direct.Set);
        Assert.Equal(new Edit(Track, 13, 5, null, 5, 14), direct.Keyboard);
        Assert.Equal(new Edit(Track, 13, 3, "stale-track-rating", 5, 14), direct.Stale);
        Assert.Equal(new Edit(Track, 14, 6, "invalid-track-rating", 5, 14), direct.Invalid);
        Assert.Equal(new Edit(Track, 14, null, null, null, 15), direct.Clear);
        Assert.Equal(direct.Clear, direct.Replay);
        Assert.Equal(new Edit(Track, 14, 1, "operation-intent-mismatch", null, 15), direct.ReusedOperation);
        Assert.Null(direct.ReopenedRating);
        Assert.Equal([5, null, 5], direct.DuplicateOccurrenceRatings);
        Assert.Equal(Occurrences, direct.PlaylistOrder);
        Assert.Equal(Occurrences.Reverse(), direct.QueueOrder);
        Assert.Equal(Occurrences[2], direct.PlayingOccurrence);
        Assert.True(direct.FavoriteUnchanged);
        Assert.True(direct.AudioUnchanged);
    }

    /// <summary>Checks ordered staging, restart, isolation, revert, and approved publication.</summary>
    internal static void VerifyBatch(Batch batch)
    {
        Assert.Equal(4, batch.Staged);
        Assert.Equal(4, batch.ReopenedWhileStaged);
        Assert.Equal([new(Track, InitialRevision, 2, 3), new(Track, InitialRevision, 3, 4)], batch.Review);
        Assert.Equal(2, batch.LocalAfterRevert);
        Assert.Equal(4, batch.LocalAfterCancel);
        Assert.Equal(4, batch.OriginAfterCommit);
        Assert.Equal(4, batch.ReopenedAfterCommit);
        Assert.Null(batch.ReopenedAfterClear);
        if (batch.Connected)
        {
            Assert.Equal(2, batch.PeerBeforeApproval);
            Assert.Equal(2, batch.PeerAfterRevert);
            Assert.Equal(4, batch.PeerAfterCommit);
            Assert.Equal(1L, batch.PeerRevisionStep);
        }
        else
        {
            Assert.Null(batch.PeerBeforeApproval);
            Assert.Null(batch.PeerAfterRevert);
            Assert.Null(batch.PeerAfterCommit);
            Assert.Null(batch.PeerRevisionStep);
        }
        Assert.True(batch.BatchModeStaysOn);
        Assert.True(batch.AudioUnchanged);
    }
}
