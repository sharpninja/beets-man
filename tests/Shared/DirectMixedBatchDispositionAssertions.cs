using Xunit;

namespace BeetsMan.Testing;

/// <summary>Checks the approved native batch and its private effects independently of the app publisher.</summary>
/// <remarks>2026-12-06: FR-LIBRARYREPLICA-001#ac-durable-reconciliation preserves the owning conflict and gates publication on the whole review.</remarks>
internal static class DirectMixedBatchDispositionAssertions
{
    internal sealed record HeldEffect(Guid Library, Guid Agreement, Guid Origin, Guid BatchOperation, Guid NativeOperation,
        Guid Entity, string ApprovalDigest, string Code, long ObservedRevision, string ObservedTitle);

    internal sealed record Observation(bool FirstRetryable, bool ReplaySucceeded, bool ReplayRetryable, bool SealAfterFirst,
        bool SealAfterReplay, int FirstWrites, int SecondWrites, int SecondAttemptsOnReplay, long NativeFeedAfterFirst,
        int PlaylistFeedAfterFirst, long NativeFeedAfterReplay, int PlaylistFeedAfterReplay, string CurrentSecondTitle,
        HeldEffect? BeforeReopen, HeldEffect? AfterReopen);

    internal sealed record StockOwner(string FirstTitle, string SecondTitle, string UnchangedFilesDigest);

    internal sealed record StockSeal(Guid Catalog, Guid Batch, long BatchRevision, Guid Review, string TermsDigest, long ApprovalRevision,
        Guid Operation, Guid FirstChild, Guid SecondChild, string FirstApprovalDigest, string SecondApprovalDigest, string Playlist);

    internal sealed record StockObservation(StockOwner AfterFailure, StockOwner BeforeReplay, StockOwner AfterReplay,
        StockSeal BeforeSeal, StockSeal ReopenedSeal, StockSeal AfterSeal, bool FirstProofBeforeReplay, bool FirstProofAfterReplay,
        bool CompetingProof, bool PrematureDelivery, bool TerminalOutboxUnchanged);

    /// <summary>Requires a single accepted first effect, then a durable hold or exact replay of the remaining batch.</summary>
    /// <remarks>2026-12-06: Do not treat a later child's independently advanced owner like a temporarily missing result.</remarks>
    internal static void Verify(Observation actual, HeldEffect expected, bool temporary)
    {
        Assert.True(actual.SealAfterFirst);
        Assert.Equal(1, actual.FirstWrites);
        Assert.Equal((0L, 0), (actual.NativeFeedAfterFirst, actual.PlaylistFeedAfterFirst));
        Assert.Equal(temporary, actual.FirstRetryable);
        Assert.Equal(temporary, actual.ReplaySucceeded);
        Assert.False(actual.ReplayRetryable);
        Assert.Equal(!temporary, actual.SealAfterReplay);
        if (temporary)
        {
            Assert.Null(actual.BeforeReopen);
            Assert.Null(actual.AfterReopen);
            Assert.Equal((1, 1, 2L, 1, "Second approved"), (actual.SecondWrites, actual.SecondAttemptsOnReplay,
                actual.NativeFeedAfterReplay, actual.PlaylistFeedAfterReplay, actual.CurrentSecondTitle));
            return;
        }

        Assert.Equal(expected, actual.BeforeReopen);
        Assert.Equal(expected, actual.AfterReopen);
        Assert.Equal((0, 0, 0L, 0, "Independent newer owner"), (actual.SecondWrites, actual.SecondAttemptsOnReplay,
            actual.NativeFeedAfterReplay, actual.PlaylistFeedAfterReplay, actual.CurrentSecondTitle));
    }

    /// <summary>Checks independent stock owner reads and the exact sealed approval before and after a restart.</summary>
    /// <remarks>2026-12-12: FR-LIBRARYREPLICA-001#ac-durable-reconciliation and TEST-LIBRARYREPLICA-001#ac-mock-then-bind require both physical records, retained bytes and unpublished outbox.</remarks>
    internal static void VerifyStock(StockObservation actual, StockOwner original, StockSeal seal, bool temporary)
    {
        var held = original with { FirstTitle = "First approved", SecondTitle = temporary ? original.SecondTitle : "Independent newer owner" };
        Assert.Equal(held, actual.AfterFailure);
        Assert.Equal(held, actual.BeforeReplay);
        Assert.Equal(temporary ? held with { SecondTitle = "Second approved" } : held, actual.AfterReplay);
        Assert.Equal(seal, actual.BeforeSeal);
        Assert.Equal(seal, actual.ReopenedSeal);
        Assert.Equal(seal, actual.AfterSeal);
        Assert.True(actual.FirstProofBeforeReplay);
        Assert.True(actual.FirstProofAfterReplay);
        Assert.Equal(!temporary, actual.CompetingProof);
        Assert.False(actual.PrematureDelivery);
        if (!temporary)
            Assert.True(actual.TerminalOutboxUnchanged);
    }
}
