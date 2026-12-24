using BeetsMan.Host.Contracts.V1;
using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.NativeImportedReplicaFileAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Proves the imported file allowance and contrary native generation observations before a product correction.</summary>
/// <remarks>2026-12-13: TEST-LIBRARYREPLICA-001#ac-mock-then-bind; FR-LIBRARYREPLICA-001#ac-baseline-resume.</remarks>
public sealed class NativeImportedReplicaFileMockTests
{
    [Theory]
    [InlineData("ExactRestart")]
    [InlineData("HeldPublicationReplay")]
    [InlineData("ChangedBeforeResume")]
    [InlineData("ChangedBeforePublish")]
    [InlineData("ChangedAfterPublish")]
    public void ImportedGenerationVerificationMatchesIndependentOwner(string scenario)
    {
        var current = Enum.Parse<Case>(scenario);
        Verify(current, new MockFiles().Exercise(current));
    }

    [Theory]
    [InlineData("ExactRestart", "advance-short-prefix", "only the exact first 32 KiB may advance the imported prefix")]
    [InlineData("ExactRestart", "move-before-full", "partial receipt cannot move the resident or create a publication candidate")]
    [InlineData("ExactRestart", "overwrite-unrelated", "unrelated resident bytes and generation remain unchanged")]
    [InlineData("ExactRestart", "overwrite-other-slot", "the baseline, older import and other Item retain their independent stage slots")]
    [InlineData("ChangedBeforeResume", "reuse-identical-file-by-digest", "a same-byte newer predecessor generation cannot authorize replacement")]
    [InlineData("ChangedBeforePublish", "reuse-identical-file-by-digest", "a same-byte newer predecessor generation cannot authorize replacement")]
    [InlineData("ExactRestart", "forget-persisted-prefix", "the new operation reopens at its exact persisted prefix")]
    [InlineData("ExactRestart", "publish-old-audio", "only the fully verified new audio may replace the exact predecessor")]
    [InlineData("HeldPublicationReplay", "recreate-candidate", "replaying publication cannot recreate an already consumed candidate")]
    [InlineData("ExactRestart", "leave-known-proof", "acknowledged cleanup removes only the old generation and private publication proof")]
    [InlineData("ChangedAfterPublish", "release-on-foreign-generation", "cleanup cannot release the exact predecessor for a substituted current generation")]
    public void RejectsIncorrectPhysicalOwnerObservations(string scenario, string fault, string reason)
    {
        var current = Enum.Parse<Case>(scenario);
        var result = new MockFiles(fault).Exercise(current);
        Assert.Contains(reason, Assert.Throws<TrueException>(() => Verify(current, result)).Message, StringComparison.Ordinal);
    }

    private sealed class MockFiles(string? fault = null)
    {
        private readonly FileStamp admitted = Stamp(11, "reviewed-incumbent");
        private readonly FileStamp incoming = Stamp(29, "verified-new-generation");
        private readonly FileStamp unrelated = Stamp(41, "unknown-owner");
        private readonly Dictionary<string, FileStamp> slots = new(StringComparer.Ordinal)
        {
            ["baseline"] = Partial(11, "baseline-slot"), ["older-import"] = Partial(17, "older-import-slot"), ["other-item"] = Partial(53, "other-item-slot")
        };

        private static FileStamp Stamp(int seed, string generation) => new(generation, Payload(seed).Length, Digest(Payload(seed)));
        private static FileStamp Partial(int seed, string generation) => new(generation, PrefixBytes, Digest(Payload(seed).AsSpan(0, PrefixBytes)));

        internal Result Exercise(Case scenario)
        {
            var initial = View(admitted);
            var flushed = new Prefix(fault == "advance-short-prefix" ? 32767 : PrefixBytes, Digest(Payload(29).AsSpan(0, PrefixBytes)),
                NativeReplicaMediaStatus.Partial);
            if (fault == "overwrite-other-slot") slots["other-item"] = Partial(29, "bad-new-slot");
            var partial = View(fault == "move-before-full" ? incoming : admitted, candidate: fault == "move-before-full");
            var competingBefore = scenario is Case.ChangedBeforeResume or Case.ChangedBeforePublish;
            var resident = competingBefore ? admitted with { Generation = "unowned-same-bytes" } : admitted;
            var before = View(resident);
            var reopened = fault == "forget-persisted-prefix" ? flushed with { Length = 0 } : flushed;
            var unrelatedCode = "native-media-destination-conflict";
            const string corrupt = "native-media-prefix-conflict";
            if (resident != admitted && fault != "reuse-identical-file-by-digest")
                return new(initial, partial, before, before, before, before, flushed, reopened, corrupt,
                    NativeReplicaMediaStatus.Conflict, unrelatedCode, NativeReplicaMediaStatus.Conflict, null, null, 0, null);

            var published = PreviewPublished(fault == "publish-old-audio" ? admitted : incoming);
            var after = scenario == Case.ChangedAfterPublish ? incoming with { Generation = "unowned-current-replacement" } : incoming;
            var retry = PreviewPublished(after) with { Candidate = fault == "recreate-candidate" };
            var keep = after != incoming && fault != "release-on-foreign-generation";
            var cleaned = keep ? retry : View(after, proof: fault == "leave-known-proof");
            return new(initial, partial, before, published, retry, cleaned, flushed, reopened, corrupt,
                NativeReplicaMediaStatus.Conflict, unrelatedCode, NativeReplicaMediaStatus.Complete, NativeReplicaMediaStatus.Reused,
                !keep, incoming.Bytes, incoming.Hash);
        }

        private Snapshot PreviewPublished(FileStamp resident) => View(resident, backup: admitted, proof: true);

        private Snapshot View(FileStamp resident, FileStamp? backup = null, bool candidate = false, bool proof = false) =>
            new(resident, fault == "overwrite-unrelated" && backup is not null ? incoming : unrelated,
                new Dictionary<string, FileStamp>(slots, StringComparer.Ordinal), backup, candidate, proof);
    }
}
