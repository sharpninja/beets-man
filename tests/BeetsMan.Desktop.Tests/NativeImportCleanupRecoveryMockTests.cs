using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.NativeImportCleanupRecoveryAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Proves the exact witnessed cleanup behaviors against an independent test-owned journal and media owner.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag and TEST-NATIVELIBRARY-001#ac-mock-then-bind cover committed recovery.</remarks>
public sealed class NativeImportCleanupRecoveryMockTests
{
    [Theory]
    [InlineData("ReplacementLostReply")]
    [InlineData("ReplacementCleanupFailure")]
    [InlineData("ReplacementForeignDestination")]
    [InlineData("CopyLostReply")]
    [InlineData("CopyForeignStage")]
    [InlineData("MoveLostReply")]
    [InlineData("LegacyCopyStage")]
    public void CompletedImportReplaysOnlyOwnedCleanup(string scenario)
    {
        var input = Enum.Parse<Case>(scenario);
        Verify(input, new LocalOwners(input).Observe());
    }

    [Theory]
    [InlineData("ReplacementLostReply", "bypass-cleanup", "a completed receipt replays exact owned cleanup after reopen")]
    [InlineData("ReplacementCleanupFailure", "suppress-retry", "a later replay cleans up after the transient failure")]
    [InlineData("ReplacementCleanupFailure", "forget-recovery", "failed cleanup keeps the complete owned recovery evidence")]
    [InlineData("ReplacementForeignDestination", "trust-audio-digest", "cleanup refuses to release an incumbent backup for a foreign destination generation")]
    [InlineData("CopyForeignStage", "trust-stage-digest", "a same-byte foreign scratch generation remains untouched")]
    [InlineData("LegacyCopyStage", "assume-legacy-ownership", "an unproven legacy scratch file remains untouched")]
    [InlineData("MoveLostReply", "reapply", "cleanup replay does not repeat the stock beets mutation")]
    [InlineData("CopyLostReply", "delete-authoritative", "cleanup preserves the authoritative audio generation and bytes")]
    public void CompletedImportCleanupRejectsWrongOwnerBehavior(string scenario, string defect, string reason)
    {
        var input = Enum.Parse<Case>(scenario);
        var observed = new LocalOwners(input, defect).Observe();
        var failure = Assert.Throws<TrueException>(() => Verify(input, observed));
        Assert.Contains(reason, failure.Message, StringComparison.Ordinal);
    }

    private sealed class LocalOwners
    {
        private readonly Case scenario;
        private readonly string? defect;
        private readonly Receipt receipt;
        private readonly Fingerprint approvedAudio = new("committed-audio-generation", "selected-audio-sha256");
        private Fingerprint activeAudio;
        private readonly Dictionary<string, Fingerprint> approved;
        private readonly Dictionary<string, Fingerprint> scratch;
        private readonly Fingerprint? original;
        private int nativeWrites = 1;

        internal LocalOwners(Case scenario, string? defect = null)
        {
            this.scenario = scenario;
            this.defect = defect;
            var replacement = scenario is Case.ReplacementLostReply or Case.ReplacementCleanupFailure or Case.ReplacementForeignDestination;
            receipt = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), replacement ? "Replaced" : "Imported", "Album/Orbit.flac");
            activeAudio = scenario == Case.ReplacementForeignDestination ? approvedAudio with { Generation = "later-audio-generation" } : approvedAudio;
            original = scenario == Case.MoveLostReply ? null : new("source-audio-generation", approvedAudio.Sha256);
            approved = replacement ? new() { ["backup"] = new("incumbent-generation", "incumbent-sha256"), ["proof"] = new("proof-generation", "proof-sha256") }
                : new() { ["stage"] = new("stage-generation", approvedAudio.Sha256) };
            if (scenario == Case.MoveLostReply) approved.Add("retirement", new("retirement-generation", "retirement-sha256"));
            scratch = new(approved);
            if (scenario == Case.CopyForeignStage) scratch["stage"] = approved["stage"] with { Generation = "foreign-stage-generation" };
        }

        internal Observation Observe()
        {
            var before = Read();
            var first = Replay(retry: false);
            var firstRead = Read();
            var retried = Replay(retry: true);
            return new(before, firstRead, Read(), first, retried, new Dictionary<string, Fingerprint>(approved));
        }

        private Receipt Replay(bool retry)
        {
            if (defect == "bypass-cleanup" || retry && defect == "suppress-retry") return receipt;
            if (scenario == Case.ReplacementCleanupFailure && !retry && defect != "forget-recovery") return receipt;
            if (activeAudio != approvedAudio && defect != "trust-audio-digest") return receipt;
            if (scenario == Case.LegacyCopyStage && defect != "assume-legacy-ownership") return receipt;
            if (defect == "reapply") nativeWrites++;
            if (defect == "delete-authoritative") activeAudio = new("missing", "no-bytes");
            foreach (var entry in approved)
            {
                if (scratch.TryGetValue(entry.Key, out var observed) &&
                    (observed == entry.Value || defect == "trust-stage-digest" && observed.Sha256 == entry.Value.Sha256))
                    scratch.Remove(entry.Key);
            }
            return receipt;
        }

        private State Read() => new(receipt, "stock-owner-row-73", 9, nativeWrites, activeAudio, original,
            new Dictionary<string, Fingerprint>(scratch));
    }
}
