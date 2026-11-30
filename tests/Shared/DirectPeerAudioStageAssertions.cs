using Xunit;

namespace BeetsMan.Testing;

/// <summary>Checks verified range staging and recovery independently of the storage implementation.</summary>
/// <remarks>2026-11-30: Bind TEST-PEERSYNC-001 to the byte and restart invariants for FR-PEERSYNC-001#ac-missing-audio.</remarks>
internal static class DirectPeerAudioStageAssertions
{
    internal sealed record Observation(byte[] RetainedPrefix, byte[] FinalBytes, long VerifiedBytes, string VerifiedDigest, bool Completed,
        bool BadOffsetRejected, bool BadChunkRejected, bool BadLengthRejected, bool BadPrefixRejected, bool BadFinalRejected);

    internal static readonly byte[] Expected = [11, 26, 45, 57, 69, 78, 91, 101];

    /// <summary>Captures the normal command result and its durable background transfer.</summary>
    /// <remarks>2026-11-30: Reuse the same admission assertions for TEST-PEERSYNC-001.</remarks>
    internal sealed record RequestObservation(Guid? InitialTransfer, Guid? ReplayedTransfer, Guid? AvailableTransfer, bool QueuedWhileOffline,
        bool ChangedIntentRejected, bool WrongVersionRejected, bool RootRequired, byte[] AvailableBytes);

    internal static void VerifyRequestAdmission(RequestObservation value, Guid operation)
    {
        Assert.Equal(operation, value.InitialTransfer);
        Assert.Equal(operation, value.ReplayedTransfer);
        Assert.Equal(operation, value.AvailableTransfer);
        Assert.True(value.QueuedWhileOffline);
        Assert.True(value.ChangedIntentRejected);
        Assert.True(value.WrongVersionRejected);
        Assert.True(value.RootRequired);
        Assert.Equal(Expected, value.AvailableBytes);
    }

    /// <summary>Captures the destination file, receipt, and recovery behavior observed during received-audio publication.</summary>
    /// <remarks>2026-11-30: Bind preservation and resumable publication to TEST-PEERSYNC-001.</remarks>
    internal sealed record PublicationObservation(byte[] PublishedBytes, byte[] ExistingDifferentBytes, bool MatchedExisting,
        bool IdenticalReceiptAfterReopen, bool ApprovedPathKept, bool EscapingPathRejected, bool UnverifiedFileRejected, bool RevokedWriteRejected);

    internal static void VerifyPublication(PublicationObservation value)
    {
        Assert.Equal(Expected, value.PublishedBytes);
        Assert.Equal(new byte[] { 77, 55, 33 }, value.ExistingDifferentBytes);
        Assert.True(value.MatchedExisting);
        Assert.True(value.IdenticalReceiptAfterReopen);
        Assert.True(value.ApprovedPathKept);
        Assert.True(value.EscapingPathRejected);
        Assert.True(value.UnverifiedFileRejected);
        Assert.True(value.RevokedWriteRejected);
    }

    /// <summary>Captures actual range exchange, reconnect effects and the scope fences of a pinned peer.</summary>
    /// <remarks>2026-11-30: Bind authenticated audio exchange to TEST-PEERSYNC-001.</remarks>
    internal sealed record WireObservation(long FirstCommit, long FinalCommit, byte[] FinalBytes, bool WrongVersionRejected,
        bool ChangedOfferRejected, bool WrongRangeDigestRejected, bool UnapprovedScopeRejected);

    internal static void VerifyWire(WireObservation value, byte[] expected)
    {
        Assert.Equal(32 * 1024, value.FirstCommit);
        Assert.Equal(expected.Length, value.FinalCommit);
        Assert.Equal(expected, value.FinalBytes);
        Assert.True(value.WrongVersionRejected);
        Assert.True(value.ChangedOfferRejected);
        Assert.True(value.WrongRangeDigestRejected);
        Assert.True(value.UnapprovedScopeRejected);
    }

    /// <summary>Captures transfer admission, restart and the revocation fence.</summary>
    /// <remarks>2026-11-30: Bind receiver journal effects to TEST-PEERSYNC-001.</remarks>
    internal sealed record JournalObservation(bool ExactReplay, bool ChangedOfferRejected, bool WrongRootRejected,
        long ReopenedOffset, string ReopenedDigest, bool RevokedAppendRejected, long RetainedBytes);

    internal static void VerifyJournal(JournalObservation value, string expectedPrefix)
    {
        Assert.True(value.ExactReplay);
        Assert.True(value.ChangedOfferRejected);
        Assert.True(value.WrongRootRejected);
        Assert.Equal(3, value.ReopenedOffset);
        Assert.Equal(expectedPrefix, value.ReopenedDigest);
        Assert.True(value.RevokedAppendRejected);
        Assert.Equal(3, value.RetainedBytes);
    }

    internal static void Verify(Observation value, string expectedDigest)
    {
        Assert.Equal(Expected[..3], value.RetainedPrefix);
        Assert.Equal(Expected, value.FinalBytes);
        Assert.Equal(Expected.Length, value.VerifiedBytes);
        Assert.Equal(expectedDigest, value.VerifiedDigest);
        Assert.True(value.Completed);
        Assert.True(value.BadOffsetRejected);
        Assert.True(value.BadChunkRejected);
        Assert.True(value.BadLengthRejected);
        Assert.True(value.BadPrefixRejected);
        Assert.True(value.BadFinalRejected);
    }
}
