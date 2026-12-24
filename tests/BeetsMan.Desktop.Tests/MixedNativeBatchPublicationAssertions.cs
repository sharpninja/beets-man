using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Separates persisted approval, ordinary-owner visibility, and native peer eligibility.</summary>
/// <remarks>2026-12-13: FR-LIBRARY-002#ac-batch-commit, FR-NATIVELIBRARY-001#ac-import-retag,
/// and TR-NATIVELIBRARY-ARCH-001#ac-contract preserve one exact mixed approval through ownership and retries.</remarks>
internal static class MixedNativeBatchPublicationAssertions
{
    internal const string EarlyOrdinary = "ordinary owner must remain untouched until every active native source is verified";
    internal const string EarlyNative = "native peer positions must remain absent while the batch is held";
    internal const string LostSeal = "reopened pending work must retain the exact approval and ordered child operations";
    internal const string ReplayedChild = "recovery must not apply an already verified native source again";
    internal const string WrongScope = "changed authority must not authorize a different operation or owner";
    internal const string DuplicatePublication = "retry must retain exactly one ordinary and one native publication";
    internal const string UnverifiedReadback = "the approval must wait for the exact owner receipt and not just an apply call";
    internal const string PrematureRevert = "revert must not ungate entered work with possible native or ordinary effects";

    internal sealed record PrivateRevertObservation(Guid? Operation, Guid? Review, Guid[] Children, bool Entered,
        bool Reverted, int OwnerCalls, int Published, int NativeEffects);

    /// <summary>Checks the retained preflight approval and the resulting purely local Revert.</summary>
    /// <remarks>2026-12-15: FR-LIBRARY-002#ac-batch-revert and TR-NATIVELIBRARY-ARCH-001#ac-contract distinguish a private seal from entered work.</remarks>
    internal static void VerifyPrivateRevert(PrivateRevertObservation before, PrivateRevertObservation after,
        Guid operation, Guid review, Guid[] children)
    {
        Assert.True(before.Operation == operation && before.Review == review && before.Children.SequenceEqual(children) &&
            !before.Entered && !before.Reverted, "exact private approval");
        Assert.True(after.Reverted && after.Operation is null && after.Review is null && after.Children.Length == 0 &&
            !after.Entered, "private rows cleared");
        Assert.True(before.OwnerCalls == 0 && after.OwnerCalls == 0, "local only");
        Assert.True(before.Published == 0 && after.Published == 0 && before.NativeEffects == 0 && after.NativeEffects == 0,
            "no published effect");
    }

    internal sealed record ColdDirectBatchState(string Scope, Guid Batch, Guid? Commit, Guid? Review, Guid[] Children,
        string ReceiptDigest, string NativeReviewState, string? PrivateCopy, bool Entered);

    internal sealed record ColdDirectBatchObservation(string Outcome, ColdDirectBatchState Direct, ColdDirectBatchState Ordinary,
        string StockDigest, string AudioDigest, string PublicationDigest, int OwnerCalls, bool StockBlocked);

    /// <summary>Checks the exact enrolled Direct batch, unrelated ordinary state and all local or publication effects.</summary>
    /// <remarks>2026-12-15: FR-LIBRARYREPLICA-001#ac-local-review and TEST-NATIVELIBRARY-001#ac-mock-then-bind share the same cold-dispatch oracle.</remarks>
    internal static void VerifyColdDirectRevert(ColdDirectBatchObservation before, ColdDirectBatchObservation after,
        string exactScope, Guid batch, Guid commit, Guid review, Guid[] children, string expected, bool entered)
    {
        Assert.True(before.Direct.Scope == exactScope && before.Direct.Batch == batch && before.Direct.Commit == commit &&
            before.Direct.Review == review && before.Direct.Children.SequenceEqual(children) && before.Direct.Entered == entered &&
            before.Direct.PrivateCopy is not null && before.Direct.NativeReviewState == "Staged", "exact enrolled Direct approval");
        Assert.True(before.Ordinary.Scope != exactScope && before.Ordinary.Batch != batch && before.Ordinary.Children.Length > 0 &&
            before.Ordinary.PrivateCopy is not null && SameBatch(before.Ordinary, after.Ordinary), "ordinary batch untouched");
        Assert.True(before.StockBlocked && after.StockBlocked, "independent stock read stays blocked");
        Assert.True(expected == after.Outcome, "exact routed outcome");
        Assert.True(before.StockDigest == after.StockDigest && before.AudioDigest == after.AudioDigest &&
            before.PublicationDigest == after.PublicationDigest && before.OwnerCalls == 0 && after.OwnerCalls == 0, "no external effects");
        if (expected == "reverted")
            Assert.True(after.Direct.Scope == exactScope && after.Direct.Batch != batch && after.Direct.Commit is null &&
                after.Direct.Review is null && after.Direct.Children.Length == 0 && !after.Direct.Entered &&
                after.Direct.PrivateCopy is null && after.Direct.ReceiptDigest == before.Direct.ReceiptDigest &&
                after.Direct.NativeReviewState == "Cancelled", "only Direct private state cleared");
        else
            Assert.True(SameBatch(before.Direct, after.Direct), "fenced Direct batch untouched");
    }

    private static bool SameBatch(ColdDirectBatchState left, ColdDirectBatchState right) =>
        left with { Children = right.Children } == right && left.Children.SequenceEqual(right.Children);

    /// <summary>Checks the exact retained mixed approval and committed surfaces after a stop before the ordinary owner.</summary>
    internal static void VerifyHeldBeforeOrdinary(MixedBatchObservation observed, MixedBatchIdentity identity, string issue,
        Guid[] verifiedSources)
    {
        VerifyOwnedHold(observed, identity);
        Assert.Equal(issue, observed.Outcome);
        Assert.Equal(verifiedSources, observed.VerifiedSources);
        Assert.True(observed.OrdinaryAttempts.Length == 0 && observed.OrdinaryCatalog.Length == 0 &&
            observed.OrdinaryFeed.Length == 0 && observed.OrdinaryReceipt is null, EarlyOrdinary);
        VerifyHeldNative(observed);
    }

    /// <summary>Checks an unavailable or unacknowledged ordinary result after all active native readbacks are verified.</summary>
    internal static void VerifyAwaitingOrdinary(MixedBatchObservation observed, MixedBatchIdentity identity,
        string issue, string owner, bool receivedByOwner)
    {
        VerifyOwnedHold(observed, identity);
        Assert.Equal(issue, observed.Outcome);
        Assert.True(observed.VerifiedSources.SequenceEqual(identity.NativeSources), UnverifiedReadback);
        Assert.True(observed.OrdinaryAttempts.SequenceEqual([new MixedBatchOwnerCall(owner, identity.Operation, identity.Review,
            identity.Version, identity.OrdinaryChild)]), WrongScope);
        Assert.Equal(receivedByOwner ? [identity.OrdinaryChild] : [], observed.OrdinaryCatalog);
        Assert.Equal(receivedByOwner ? [identity.OrdinaryChild] : [], observed.OrdinaryFeed);
        Assert.Equal(receivedByOwner ? identity.Operation : null, observed.OrdinaryReceipt);
        VerifyHeldNative(observed);
    }

    /// <summary>Checks exact one-time public effects, ordered native release, and unchanged replayed result.</summary>
    internal static void VerifyCompleted(MixedBatchObservation observed, MixedBatchIdentity identity, string owner, int attempts)
    {
        Assert.Equal("committed", observed.Outcome);
        Assert.Null(observed.Seal);
        Assert.Empty(observed.PendingChildren);
        Assert.Equal(identity.Operation, observed.BatchReceipt);
        Assert.True(observed.OrdinaryAttempts.SequenceEqual(Enumerable.Repeat(
            new MixedBatchOwnerCall(owner, identity.Operation, identity.Review, identity.Version, identity.OrdinaryChild), attempts)), WrongScope);
        Assert.True(observed.AppliedSources.SequenceEqual(identity.NativeSources), ReplayedChild);
        Assert.True(observed.VerifiedSources.SequenceEqual(identity.NativeSources), UnverifiedReadback);
        Assert.True(observed.OrdinaryCatalog.SequenceEqual([identity.OrdinaryChild]) &&
            observed.OrdinaryFeed.SequenceEqual([identity.OrdinaryChild]) &&
            observed.OrdinaryReceipt == identity.Operation &&
            observed.NativeFeed.SequenceEqual(identity.NativeSources), DuplicatePublication);
        Assert.True(observed.Events.IndexOf("all-native-verified") >= 0 &&
            observed.Events.IndexOf("all-native-verified") < observed.Events.IndexOf("ordinary-owner-entered") &&
            observed.Events.IndexOf("ordinary-owner-entered") < observed.Events.IndexOf("native-delivery-released"), EarlyOrdinary);
    }

    /// <summary>Checks an authorized revert before an effect was entered and verifies its lack of public effects.</summary>
    internal static void VerifyUnenteredRevert(MixedBatchObservation observed)
    {
        Assert.Equal("reverted", observed.Outcome);
        Assert.Null(observed.Seal);
        Assert.Empty(observed.PendingChildren);
        Assert.Empty(observed.AppliedSources);
        Assert.Empty(observed.VerifiedSources);
        Assert.Empty(observed.OrdinaryAttempts);
        Assert.Empty(observed.Withdrawals);
        Assert.Empty(observed.OrdinaryCatalog);
        Assert.Empty(observed.OrdinaryFeed);
        Assert.Null(observed.OrdinaryReceipt);
        VerifyHeldNative(observed);
    }

    /// <summary>Checks retry admission keeps the original authorization and expects an entered commit to remain non-revertible.</summary>
    internal static void VerifyDeniedTransition(MixedBatchObservation before, MixedBatchObservation after, string code)
    {
        Assert.Equal(code, after.Outcome);
        Assert.True(before.Withdrawals.SequenceEqual(after.Withdrawals), PrematureRevert);
        Assert.True(Equals(before.Seal, after.Seal) && before.PendingChildren.SequenceEqual(after.PendingChildren) &&
            before.BatchReceipt == after.BatchReceipt, code == "library-batch-commit-in-progress" ? PrematureRevert : LostSeal);
        Assert.True(before.OrdinaryAttempts.SequenceEqual(after.OrdinaryAttempts) &&
            before.AppliedSources.SequenceEqual(after.AppliedSources) && before.VerifiedSources.SequenceEqual(after.VerifiedSources) &&
            before.OrdinaryCatalog.SequenceEqual(after.OrdinaryCatalog) && before.OrdinaryFeed.SequenceEqual(after.OrdinaryFeed) &&
            before.OrdinaryReceipt == after.OrdinaryReceipt && before.NativeFeed.SequenceEqual(after.NativeFeed), WrongScope);
    }

    private static void VerifyOwnedHold(MixedBatchObservation observed, MixedBatchIdentity identity) =>
        Assert.True(Equals(identity, observed.Seal) &&
            observed.PendingChildren.SequenceEqual([identity.OrdinaryChild, identity.NativeChild]), LostSeal);

    private static void VerifyHeldNative(MixedBatchObservation observed) =>
        Assert.True(observed.NativeFeed.Length == 0 && observed.BatchReceipt is null, EarlyNative);
}

/// <summary>Identifies independently approved rows, sources, and the exact batch approval.</summary>
internal sealed record MixedBatchIdentity(Guid Library, Guid Origin, Guid? Agreement, Guid Operation, Guid Review, long Version,
    Guid OrdinaryChild, Guid NativeChild, Guid[] NativeSources);

/// <summary>Identifies each actual ordinary owner call, including failed transport attempts.</summary>
internal sealed record MixedBatchOwnerCall(string Owner, Guid Operation, Guid Review, long Version, Guid Child);

/// <summary>Captures observations from independently readable commit, catalog, ordinary feed, and native release owners.</summary>
internal sealed record MixedBatchObservation(string Outcome, MixedBatchIdentity? Seal, Guid[] PendingChildren, Guid[] AppliedSources,
    Guid[] VerifiedSources, MixedBatchOwnerCall[] OrdinaryAttempts, Guid[] OrdinaryCatalog, Guid[] OrdinaryFeed,
    Guid? OrdinaryReceipt, Guid[] NativeFeed, Guid? BatchReceipt, List<string> Events, MixedBatchOwnerCall[] Withdrawals);
