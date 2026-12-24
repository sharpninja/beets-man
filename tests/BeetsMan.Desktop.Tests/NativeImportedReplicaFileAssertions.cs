using System.Security.Cryptography;
using BeetsMan.Host.Contracts.V1;
using Xunit;

namespace BeetsMan.Testing;

/// <summary>Verifies independent owner observations around one imported audio generation and its sibling stages.</summary>
/// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-baseline-resume, ac-native-pending-track and ac-durable-reconciliation; FR-NATIVELIBRARY-001#ac-import-retag; TEST-LIBRARYREPLICA-001#ac-mock-then-bind.</remarks>
internal static class NativeImportedReplicaFileAssertions
{
    internal const int PrefixBytes = 32768;
    internal const string Destination = "Album/Orbit.flac";
    internal const string Unrelated = "Album/Private.flac";
    internal const string OtherItem = "Other/Ferry.flac";
    internal enum Case { ExactRestart, HeldPublicationReplay, ChangedBeforeResume, ChangedBeforePublish, ChangedAfterPublish }

    internal sealed record FileStamp(string Generation, long Bytes, string Hash);
    internal sealed record Snapshot(FileStamp Resident, FileStamp UnrelatedResident, IReadOnlyDictionary<string, FileStamp> OlderSlots,
        FileStamp? Backup, bool Candidate, bool Proof);
    internal sealed record Prefix(long Length, string Sha256, NativeReplicaMediaStatus PublishStatus);
    internal sealed record Result(Snapshot Initial, Snapshot AfterPrefix, Snapshot BeforeTerminal, Snapshot AfterTerminal, Snapshot AfterRetry,
        Snapshot AfterCleanup, Prefix Flushed, Prefix? Reopened, string CorruptPrefixCode, NativeReplicaMediaStatus UnrelatedStatus,
        string? UnrelatedCode, NativeReplicaMediaStatus TerminalStatus, NativeReplicaMediaStatus? RetryStatus, bool? CleanupSucceeded,
        long TerminalBytes, string? TerminalHash);

    /// <summary>Describes the admitted candidate, exact predecessor and observed published file identity.</summary>
    /// <remarks>2026-12-16: FR-LIBRARYREPLICA-001#ac-baseline-resume; FR-NATIVELIBRARY-001#ac-import-retag;
    /// TEST-LIBRARYREPLICA-001#ac-mock-then-bind use this identity oracle after content and stability checks.</remarks>
    internal sealed record PublishedIdentityEvidence(string Scenario, string Observed, string Candidate, string Predecessor, bool Matches);

    // Candidate, published name and predecessor values come from the Gate06 NTFS rename witness.
    private const string WindowsCandidate = "win:5A925381:00080000005E1A24:01D817D8DE74C900";
    private const string WindowsPublished = "win:5A925381:00080000005E1A24:01D5C03EEF254480";
    private const string WindowsPredecessor = "win:5A925381:00060000005E1A25:01D5C03EEF254480";
    private const string LinuxCandidate = "linux:00000008:00000001:0000000000000257:0000000067000001:12345678";
    private const string LinuxPredecessor = "linux:00000008:00000001:0000000000000203:0000000067000000:12345678";

    private static readonly PublishedIdentityEvidence[] publishedIdentityEvidence =
    [
        new("exact-windows", WindowsCandidate, WindowsCandidate, "not-required-for-exact-identity", true),
        new("exact-linux", LinuxCandidate, LinuxCandidate, LinuxPredecessor, true),
        new("windows-name-tunneling", WindowsPublished, WindowsCandidate, WindowsPredecessor, true),
        new("wrong-observed-volume", "win:6A925381:00080000005E1A24:01D5C03EEF254480", WindowsCandidate, WindowsPredecessor, false),
        new("wrong-observed-index", "win:5A925381:00080000005E1A34:01D5C03EEF254480", WindowsCandidate, WindowsPredecessor, false),
        new("third-creation-time", "win:5A925381:00080000005E1A24:01D6C03EEF254480", WindowsCandidate, WindowsPredecessor, false),
        new("predecessor-volume-mismatch", WindowsPublished, WindowsCandidate, "win:6A925381:00060000005E1A25:01D5C03EEF254480", false),
        new("predecessor-is-candidate", WindowsPublished, WindowsCandidate, WindowsPublished, false),
        new("same-bytes-predecessor", WindowsPredecessor, WindowsCandidate, WindowsPredecessor, false),
        new("same-bytes-unrelated-generation", "win:5A925381:00090000005E1A26:01D5C03EEF254480", WindowsCandidate, WindowsPredecessor, false),
        new("malformed-observed-width", "win:5A92538:00080000005E1A24:01D5C03EEF254480", WindowsCandidate, WindowsPredecessor, false),
        new("malformed-observed-volume-matches-malformed-candidate", "win:5A92538:00080000005E1A24:01D5C03EEF254480",
            "win:5A92538:00080000005E1A24:01D817D8DE74C900", "win:5A92538:00060000005E1A25:01D5C03EEF254480", false),
        new("malformed-lowercase-hex", "win:5a925381:00080000005e1a24:01d5c03eef254480", WindowsCandidate, WindowsPredecessor, false),
        new("malformed-uppercase-platform", "WIN:5A925381:00080000005E1A24:01D5C03EEF254480", WindowsCandidate, WindowsPredecessor, false),
        new("malformed-extra-segment", WindowsPublished + ":00", WindowsCandidate, WindowsPredecessor, false),
        new("malformed-candidate-birth", WindowsPublished, "win:5A925381:00080000005E1A24:01G817D8DE74C900", WindowsPredecessor, false),
        new("malformed-predecessor-index", WindowsPublished, WindowsCandidate, "win:5A925381:00060000005Z1A25:01D5C03EEF254480", false),
        new("non-windows-alternate", "linux:00000008:00000001:0000000000000257:0000000067000000:12345678",
            LinuxCandidate, LinuxPredecessor, false),
        new("mixed-predecessor-platform", WindowsPublished, WindowsCandidate, LinuxPredecessor, false),
    ];

    /// <summary>Supplies identical publication identity scenario names to the mock and native binding.</summary>
    /// <remarks>2026-12-16: TEST-LIBRARYREPLICA-001#ac-mock-then-bind keeps all affirmative and rejection rows paired.</remarks>
    internal static TheoryData<string> PublishedIdentityScenarioNames()
    {
        var scenarios = new TheoryData<string>();
        foreach (var evidence in publishedIdentityEvidence)
            scenarios.Add(evidence.Scenario);
        return scenarios;
    }

    /// <summary>Reads the pinned evidence for a named published identity scenario.</summary>
    /// <remarks>2026-12-16: FR-LIBRARYREPLICA-001#ac-baseline-resume and FR-NATIVELIBRARY-001#ac-import-retag
    /// separate the authorized rename from a different object carrying the same bytes.</remarks>
    internal static PublishedIdentityEvidence ReadPublishedIdentity(string scenario) =>
        publishedIdentityEvidence.Single(evidence => string.Equals(evidence.Scenario, scenario, StringComparison.Ordinal));

    /// <summary>Verifies that the published identity matches the exact admitted generation.</summary>
    /// <remarks>2026-12-16: TEST-LIBRARYREPLICA-001#ac-mock-then-bind drives the same inputs and assertions through
    /// the independent reference owner and the production identity matcher.</remarks>
    internal static void VerifyPublishedIdentity(PublishedIdentityEvidence evidence, Func<string, string, string, bool> matches)
    {
        var actual = matches(evidence.Observed, evidence.Candidate, evidence.Predecessor);
        Assert.True(actual == evidence.Matches,
            $"published identity {evidence.Scenario} expected {evidence.Matches} but observed {actual}");
    }

    internal static byte[] Payload(int seed) => [.. Enumerable.Range(0, PrefixBytes + 17).Select(index => (byte)((index + seed) % 251))];
    internal static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    internal static void Verify(Case scenario, Result result)
    {
        var incoming = Payload(29);
        var baseline = result.Initial;
        Assert.Equal(incoming.Length, baseline.Resident.Bytes);
        Assert.Equal(Digest(Payload(11)), baseline.Resident.Hash);
        Assert.Equal(3, baseline.OlderSlots.Count);
        Assert.True(result.Flushed is { Length: PrefixBytes, PublishStatus: NativeReplicaMediaStatus.Partial } &&
            result.Flushed.Sha256 == Digest(incoming.AsSpan(0, PrefixBytes)), "only the exact first 32 KiB may advance the imported prefix");
        Assert.True(result.AfterPrefix.Resident == baseline.Resident && result.AfterPrefix.Backup is null && !result.AfterPrefix.Candidate,
            "partial receipt cannot move the resident or create a publication candidate");
        Assert.Equal("native-media-prefix-conflict", result.CorruptPrefixCode);
        Assert.Equal((NativeReplicaMediaStatus.Conflict, "native-media-destination-conflict"), (result.UnrelatedStatus, result.UnrelatedCode));
        foreach (var observed in new[] { result.AfterPrefix, result.BeforeTerminal, result.AfterTerminal, result.AfterRetry, result.AfterCleanup })
        {
            Assert.True(observed.UnrelatedResident == baseline.UnrelatedResident, "unrelated resident bytes and generation remain unchanged");
            Assert.True(observed.OlderSlots.Count == baseline.OlderSlots.Count &&
                baseline.OlderSlots.All(entry => observed.OlderSlots.TryGetValue(entry.Key, out var actual) && actual == entry.Value),
                "the baseline, older import and other Item retain their independent stage slots");
        }

        if (scenario is Case.ChangedBeforeResume or Case.ChangedBeforePublish)
        {
            var replacement = result.BeforeTerminal.Resident;
            Assert.Equal((baseline.Resident.Bytes, baseline.Resident.Hash), (replacement.Bytes, replacement.Hash));
            Assert.NotEqual(baseline.Resident.Generation, replacement.Generation);
            Assert.True(result.TerminalStatus == NativeReplicaMediaStatus.Conflict && result.TerminalBytes == 0 && result.TerminalHash is null &&
                result.AfterTerminal.Resident == replacement && result.AfterTerminal.Backup is null,
                "a same-byte newer predecessor generation cannot authorize replacement");
            Assert.Null(result.CleanupSucceeded);
            return;
        }

        Assert.True(result.Reopened == result.Flushed, "the new operation reopens at its exact persisted prefix");
        Assert.True(result.TerminalStatus == NativeReplicaMediaStatus.Complete && result.TerminalBytes == incoming.Length &&
            result.TerminalHash == Digest(incoming) && result.AfterTerminal.Resident.Hash == Digest(incoming) &&
            result.AfterTerminal.Resident.Generation != baseline.Resident.Generation,
            "only the fully verified new audio may replace the exact predecessor");
        Assert.Equal(baseline.Resident, result.AfterTerminal.Backup);
        Assert.True(result.AfterTerminal.Proof, "the published audio retains predecessor evidence until acknowledgement");

        if (scenario == Case.ChangedAfterPublish)
        {
            Assert.Equal(result.AfterTerminal.Resident.Hash, result.AfterRetry.Resident.Hash);
            Assert.NotEqual(result.AfterTerminal.Resident.Generation, result.AfterRetry.Resident.Generation);
            Assert.True(result.CleanupSucceeded == false && result.AfterCleanup.Backup == baseline.Resident && result.AfterCleanup.Proof &&
                result.AfterCleanup.Resident == result.AfterRetry.Resident,
                "cleanup cannot release the exact predecessor for a substituted current generation");
            return;
        }

        Assert.Equal(result.AfterTerminal.Resident, result.AfterRetry.Resident);
        Assert.True(result.RetryStatus is NativeReplicaMediaStatus.Complete or NativeReplicaMediaStatus.Reused &&
            !result.AfterRetry.Candidate, "replaying publication cannot recreate an already consumed candidate");
        Assert.True(result.CleanupSucceeded == true && result.AfterCleanup.Backup is null && !result.AfterCleanup.Proof && !result.AfterCleanup.Candidate &&
            result.AfterCleanup.Resident == result.AfterTerminal.Resident,
            "acknowledged cleanup removes only the old generation and private publication proof");
    }
}
