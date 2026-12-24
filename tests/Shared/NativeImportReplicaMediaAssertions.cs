using BeetsMan.Host.Contracts.V1;
using BeetsMan.Desktop.Application.Library;
using Xunit;

namespace BeetsMan.Testing;

/// <summary>Checks the source-approved media generation separately from native metadata receipts.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag and FR-LIBRARYREPLICA-001#ac-native-pending-track, ac-durable-reconciliation match the authorized stable Item and bytes.</remarks>
internal static class NativeImportReplicaMediaAssertions
{
    /// <summary>Identifies the exact file and prior generation, if this import replaced an owned file.</summary>
    internal sealed record Media(string Path, long Length, string Hash, string? PreviousHash);

    /// <summary>Captures one independently read owner effect and its recipient-facing media facts.</summary>
    internal sealed record Effect(Guid StableItem, Guid Operation, string ApprovalDigest, NativeEntityKind Kind, Media? Published);

    /// <summary>Captures the observable availability, attributable current proof and any untouched predecessor.</summary>
    internal sealed record Receipt(TrackAvailability Availability, bool ScopedReceipt, string? VerifiedPath,
        long? VerifiedLength, string? VerifiedHash, string? ResidentPredecessor);

    /// <summary>Verifies all ordered children, including absent media on Albums and catalog-only retagging.</summary>
    internal static void Verify(IReadOnlyList<Effect> expected, IReadOnlyList<Effect> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        Assert.Equal(expected, actual);
        Assert.Equal(actual.Count, actual.Select(effect => effect.Operation).Distinct().Count());
    }

    /// <summary>Requires scoped proof only for playable bytes and preserves a private competing generation.</summary>
    internal static void VerifyReceipt(TrackAvailability expected, Receipt actual, string expectedHash, string expectedPath, long expectedLength)
    {
        Assert.Equal(expected, actual.Availability);
        if (expected == TrackAvailability.Downloaded)
        {
            Assert.True(actual.ScopedReceipt);
            Assert.Equal((expectedPath, expectedLength, expectedHash), (actual.VerifiedPath, actual.VerifiedLength, actual.VerifiedHash));
            return;
        }
        Assert.False(actual.ScopedReceipt);
        Assert.Null(actual.VerifiedPath);
        Assert.Null(actual.VerifiedLength);
        Assert.Null(actual.VerifiedHash);
        if (expected == TrackAvailability.Unavailable)
            Assert.NotNull(actual.ResidentPredecessor);
    }

    /// <summary>Checks that one superseded file counts exactly once and reflects its current receipt.</summary>
    internal static void VerifyProgress(int expectedAvailable, int expectedTotal, int? available, int? total)
    {
        Assert.Equal(expectedAvailable, available);
        Assert.Equal(expectedTotal, total);
    }

    /// <summary>Uses Registered availability only for a selected enrolled owner.</summary>
    internal static void VerifyRegisteredSelection(bool enrolled, TrackAvailability? registeredAvailability) =>
        Assert.Equal(enrolled, registeredAvailability.HasValue);
}
