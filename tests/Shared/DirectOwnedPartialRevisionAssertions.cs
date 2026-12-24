using BeetsMan.Host.Contracts.V1;
using Xunit;

namespace BeetsMan.Testing;

// Bind both metadata and filesystem observations to the pre-conflict approved owners.
internal static class DirectOwnedPartialRevisionAssertions
{
    internal sealed record OwnedPrefix(NativeReplicaMediaFileKey File, string RelativePath, string StagePath, string OwnerPath,
        NativeReplicaMediaFileKey OwnerMarker, long CheckpointOffset, long FileLength, string CheckpointDigest, string FileDigest, bool Published);

    internal sealed record ReopenedConflict(OwnedPrefix Affected, OwnedPrefix Other, string OriginalApprovalDigest, string HeldApprovalDigest,
        long OriginalRevision, long HeldRevision, long Cursor, bool HasAcknowledgment, int NativeWrites);

    internal static void PreservesOwnedPrefixes(ReopenedConflict before, ReopenedConflict after, OwnedPrefix affected, OwnedPrefix other,
        string approval, long originalRevision)
    {
        Assert.Equal(affected, before.Affected);
        Assert.Equal(other, before.Other);
        Assert.Equal(affected, after.Affected);
        Assert.Equal(other, after.Other);
        Assert.Equal(approval, before.OriginalApprovalDigest);
        Assert.Equal(approval, after.OriginalApprovalDigest);
        Assert.Equal(approval, after.HeldApprovalDigest);
        Assert.Equal(originalRevision, before.OriginalRevision);
        Assert.Equal(originalRevision, after.OriginalRevision);
        Assert.Equal(originalRevision + 1, after.HeldRevision);
        Assert.True(before is { Cursor: 0, HasAcknowledgment: false, NativeWrites: 0 } &&
            after is { Cursor: 0, HasAcknowledgment: false, NativeWrites: 0 });
    }
}
