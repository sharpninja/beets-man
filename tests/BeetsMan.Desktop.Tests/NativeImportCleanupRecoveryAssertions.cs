using Xunit;

namespace BeetsMan.Testing;

/// <summary>Compares independently observed media, the committed receipt and exact retained cleanup entries.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag, TR-NATIVELIBRARY-ARCH-001#ac-contract, TEST-NATIVELIBRARY-001#ac-mock-then-bind, use case 20029.</remarks>
internal static class NativeImportCleanupRecoveryAssertions
{
    internal enum Case { ReplacementLostReply, ReplacementCleanupFailure, ReplacementForeignDestination, CopyLostReply, CopyForeignStage, MoveLostReply, LegacyCopyStage }

    internal sealed record Fingerprint(string Generation, string Sha256);

    internal sealed record Receipt(Guid Operation, Guid Review, Guid Approval, string Disposition, string Destination);

    internal sealed record State(Receipt Persisted, string NativeCatalog, long JournalRevision, int WorkerApplyCount,
        Fingerprint Authoritative, Fingerprint? Original, IReadOnlyDictionary<string, Fingerprint> Scratch);

    internal sealed record Observation(State Before, State AfterFirst, State AfterRetry, Receipt FirstReceipt, Receipt RetryReceipt,
        IReadOnlyDictionary<string, Fingerprint> ExpectedOwned);

    internal static void Verify(Case scenario, Observation result)
    {
        var before = result.Before;
        Assert.NotEqual(Guid.Empty, before.Persisted.Operation);
        Assert.NotEqual(Guid.Empty, before.Persisted.Review);
        Assert.NotEqual(Guid.Empty, before.Persisted.Approval);
        Assert.Equal(scenario is Case.ReplacementLostReply or Case.ReplacementCleanupFailure or Case.ReplacementForeignDestination
            ? "Replaced" : "Imported", before.Persisted.Disposition);
        Assert.Equal(before.Persisted, result.FirstReceipt);
        Assert.Equal(before.Persisted, result.RetryReceipt);
        Assert.True(before.WorkerApplyCount == 1 && result.AfterFirst.WorkerApplyCount == 1 && result.AfterRetry.WorkerApplyCount == 1,
            "cleanup replay does not repeat the stock beets mutation");
        foreach (var settled in new[] { result.AfterFirst, result.AfterRetry })
        {
            Assert.Equal(before.Persisted, settled.Persisted);
            Assert.Equal(before.JournalRevision, settled.JournalRevision);
            Assert.Equal(before.NativeCatalog, settled.NativeCatalog);
            Assert.True(before.Authoritative == settled.Authoritative, "cleanup preserves the authoritative audio generation and bytes");
            Assert.Equal(before.Original, settled.Original);
        }
        Assert.NotEmpty(result.ExpectedOwned);
        switch (scenario)
        {
            case Case.ReplacementCleanupFailure:
                VerifyScratch(before.Scratch, result.AfterFirst.Scratch, "failed cleanup keeps the complete owned recovery evidence");
                Assert.True(result.AfterRetry.Scratch.Count == 0, "a later replay cleans up after the transient failure");
                break;
            case Case.ReplacementForeignDestination:
                VerifyScratch(before.Scratch, result.AfterFirst.Scratch, "cleanup refuses to release an incumbent backup for a foreign destination generation");
                VerifyScratch(before.Scratch, result.AfterRetry.Scratch, "cleanup preserves the backup after a repeated foreign destination rejection");
                break;
            case Case.CopyForeignStage:
                var current = Assert.Single(before.Scratch);
                var owned = Assert.Single(result.ExpectedOwned);
                Assert.Equal(owned.Key, current.Key);
                Assert.Equal(owned.Value.Sha256, current.Value.Sha256);
                Assert.NotEqual(owned.Value.Generation, current.Value.Generation);
                VerifyScratch(before.Scratch, result.AfterFirst.Scratch, "a same-byte foreign scratch generation remains untouched");
                VerifyScratch(before.Scratch, result.AfterRetry.Scratch, "a repeated replay preserves the foreign scratch generation");
                break;
            case Case.LegacyCopyStage:
                VerifyScratch(before.Scratch, result.AfterFirst.Scratch, "an unproven legacy scratch file remains untouched");
                VerifyScratch(before.Scratch, result.AfterRetry.Scratch, "reopening cannot manufacture legacy scratch ownership");
                break;
            default:
                VerifyScratch(result.ExpectedOwned, before.Scratch, "the opened recovery has an exact attributable leftover");
                Assert.True(result.AfterFirst.Scratch.Count == 0, "a completed receipt replays exact owned cleanup after reopen");
                Assert.Empty(result.AfterRetry.Scratch);
                break;
        }
    }

    private static void VerifyScratch(IReadOnlyDictionary<string, Fingerprint> expected,
        IReadOnlyDictionary<string, Fingerprint> actual, string error) => Assert.True(expected.Count == actual.Count &&
            expected.All(entry => actual.TryGetValue(entry.Key, out var observed) && entry.Value == observed), error);
}
