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
