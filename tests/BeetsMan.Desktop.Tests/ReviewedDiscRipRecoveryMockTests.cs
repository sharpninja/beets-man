using System.Security.Cryptography;
using System.Text.Json;
using Xunit;
using Xunit.Sdk;
using IOPath = System.IO.Path;
using static BeetsMan.Testing.ReviewedDiscRipAssertions;
using static BeetsMan.Testing.ReviewedDiscRipRecoveryAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Exercises rejecting and recovering an approved CD job through independent file and journal owners.</summary>
public sealed partial class ReviewedDiscRipRecoveryMockTests
{
    private static readonly Tag First = new(1, "Night Drive", Artist, "Open Water", Artist);
    private static readonly Tag Second = new(2, "Full Tide", Guest, "Open Water", Artist);
    private static readonly byte[] Pcm = [12, 20, 0, 31, 27, 11, 4, 68];

    [Theory]
    [InlineData("wrong-tags")]
    [InlineData("wrong-audio")]
    [InlineData("missing-staged")]
    [InlineData("missing-disc")]
    [InlineData("unsafe-range")]
    public void InvalidDiscReadOrStagedOutputCannotPublish(string sourceCase) => VerifyBlocked(ObserveFailure(sourceCase, ""), sourceCase);

    [Theory]
    [InlineData("wrong-tags")]
    [InlineData("wrong-audio")]
    [InlineData("missing-staged")]
    [InlineData("missing-disc")]
    [InlineData("unsafe-range")]
    public void InvalidDiscReadOrStagedOutputCannotPublishRejectsUnverifiedPublication(string sourceCase)
    {
        var unsafeObservation = ObserveFailure(sourceCase, "publish-without-proof");
        Assert.ThrowsAny<XunitException>(() => VerifyBlocked(unsafeObservation, sourceCase));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InterruptedRipReopensAndReusesPublishedOutput(bool cancel) => VerifyRestart(ExerciseRestart(cancel, ""), First, cancel);

    [Theory]
    [InlineData("republishes-on-reopen")]
    [InlineData("reimports-on-reopen")]
    [InlineData("cancel-removes-verified-output")]
    [InlineData("cancel-imports-output")]
    public void InterruptedRipReopensAndReusesPublishedOutputRejectsUnsafeRecovery(string fault)
    {
        var wrong = ExerciseRestart(cancel: true, fault);
        Assert.ThrowsAny<XunitException>(() => VerifyRestart(wrong, First, cancels: true));
    }

    /// <summary>Challenges the same interrupted-stage oracle before publication approves any file effect.</summary>
    /// <remarks>2026-12-13: TEST-MEDIAWORKFLOW-001#ac-mock-then-bind detects exposed output and a wrong private-stage readback independently.</remarks>
    [Theory]
    [InlineData("leak-verified-stage", "The destination must have zero entries before approval.")]
    [InlineData("stage-outside-job", "The verified stage must be inside the current private job directory.")]
    [InlineData("mutate-verified-stage", "Independently reopened staged bytes must match the verified receipt.")]
    public void InterruptedRipRejectsUnapprovedStagingPlacementOrBytes(string fault, string expectedGuard)
    {
        var root = Directory.CreateTempSubdirectory("beets-task4-optical-private-stage-");
        try
        {
            var owner = new OwnedJob(root.FullName, [], fault);
            Assert.Equal("interrupted", owner.Capture("interrupt"));
            var receipt = owner.StagedReads.Single(read => read.MatchedReview).FileContents!;
            var reopened = new OwnedJob(root.FullName, [], fault);
            var observed = reopened.ObserveUnapprovedStaging();
            var rejection = Assert.ThrowsAny<XunitException>(() =>
                VerifyUnapprovedStaging(observed, First, receipt.FileSha256, Digest(Pcm)));
            Assert.Contains(expectedGuard, rejection.Message, StringComparison.Ordinal);
        }
        finally { root.Delete(recursive: true); }
    }

    /// <summary>Mocks cancellation after the approved transfer was consumed and before the retained private copy was cleaned.</summary>
    /// <remarks>2026-12-13: TEST-MEDIAWORKFLOW-001#ac-mock-then-bind requires the same local reads for the known wrong owner.</remarks>
    [Fact]
    public void CancelAfterOwnedRenameRecognizesPublishedFile() => CheckCancelAfterOwnedRename(omitAcknowledgment: false);

    /// <summary>Rejects a cancellation route that mistakes the still-present private copy for an unperformed move.</summary>
    [Fact]
    public void CancelAfterOwnedRenameRejectsOmittedAcknowledgment() => CheckCancelAfterOwnedRename(omitAcknowledgment: true);

    private static void CheckCancelAfterOwnedRename(bool omitAcknowledgment)
    {
        var root = Directory.CreateTempSubdirectory("beets-task4-optical-cancel-");
        try
        {
            var events = new List<string>();
            var source = new OwnedJob(root.FullName, events, "");
            Assert.Equal("interrupted", source.Capture("interrupt"));
            var expected = source.StagedReads.Single(read => read.MatchedReview).FileContents!;
            source.RenameBeforeCheckpoint();
            var reopened = new OwnedJob(root.FullName, events, omitAcknowledgment ? "ignore-owned-rename" : "");
            var observation = reopened.CancelAfterOwnedRename();
            Assert.Single(events, item => item == "effect:publication-rename");
            if (omitAcknowledgment)
            {
                var rejection = Assert.ThrowsAny<XunitException>(() => VerifyCancelAfterOwnedRename(observation, expected));
                Assert.Contains(CancelAcknowledgesOwnedRename, rejection.Message, StringComparison.Ordinal);
            }
            else
                VerifyCancelAfterOwnedRename(observation, expected);
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("success", "verified", true, true)]
    [InlineData("interrupt", "interrupted", true, true)]
    [InlineData("missing-disc", "disc-unavailable", false, false)]
    [InlineData("wrong-audio", "staged-output-does-not-match-review", true, false)]
    public void MediaWorkerReportsProgressAndDisposesPorts(string scenario, string terminal, bool encoder, bool verified)
    {
        var observed = ObserveFailure(scenario, "");
        VerifyLifetime(observed, terminal, encoder, verified, First, Digest(Pcm), Digest([Pcm[0]]));
    }

    [Theory]
    [InlineData("omits-progress")]
    [InlineData("progress-after-terminal")]
    [InlineData("optical-undisposed")]
    [InlineData("encoder-undisposed")]
    public void MediaWorkerReportsProgressAndDisposesPortsRejectsUnsafeLifetime(string fault)
    {
        var unsafeObservation = ObserveFailure("interrupt", fault);
        Assert.ThrowsAny<XunitException>(() =>
            VerifyLifetime(unsafeObservation, "interrupted", openedEncoder: true, producedTrack: true, First, Digest(Pcm), Digest([Pcm[0]])));
    }

    private static Failure ObserveFailure(string scenario, string fault)
    {
        var root = Directory.CreateTempSubdirectory("beets-task4-optical-verification-");
        try
        {
            var owner = new OwnedJob(root.FullName, [], fault);
            var result = owner.Capture(scenario);
            if (scenario is not ("interrupt" or "success"))
            {
                _ = owner.Publish(loseAck: false);
                if (owner.State.Accepted is not null)
                {
                    owner.ReviewImport();
                    owner.Import(loseAck: false);
                }
            }
            return new(result, owner.Transcript, owner.ReadPublished(), owner.ReadNative(), owner.OpticalReads, owner.StagedReads,
                owner.DisposalCalls);
        }
        finally { root.Delete(recursive: true); }
    }

    private static Recovery ExerciseRestart(bool cancel, string fault)
    {
        var root = Directory.CreateTempSubdirectory("beets-task4-optical-reopen-");
        try
        {
            var events = new List<string>();
            var beforeDigest = Digest(Pcm);
            var initial = new OwnedJob(root.FullName, events, fault);
            initial.Capture("interrupt");
            var interrupted = initial.State;
            var beforeApproval = initial.ObserveUnapprovedStaging();
            var firstRestart = new OwnedJob(root.FullName, events, fault);
            var reopened = firstRestart.State;
            var reopenedBeforeApproval = firstRestart.ObserveUnapprovedStaging();
            _ = firstRestart.Publish(loseAck: true);
            var firstEffect = Assert.Single(firstRestart.ReadPublished());
            var unacknowledged = firstRestart.State;
            var secondRestart = new OwnedJob(root.FullName, events, fault);
            var accepted = secondRestart.Publish(loseAck: false)!;
            var reopenedPublish = secondRestart.State;
            var replayed = secondRestart.Publish(loseAck: false)!;
            secondRestart.ReviewImport();
            var reviewed = secondRestart.State;
            Job? cancelled = null;
            Job? reopenedCancelled = null;
            OwnedFile? retained = null;
            OwnedFile[] nativeAtCancel = [];
            OwnedFile[] nativeAtCancelReopen = [];
            if (cancel)
            {
                secondRestart.CancelReview();
                cancelled = secondRestart.State;
                retained = secondRestart.ReadPublished().FirstOrDefault();
                nativeAtCancel = secondRestart.ReadCancelledNative(reopened: false);
                secondRestart = new(root.FullName, events, fault);
                reopenedCancelled = secondRestart.State;
                nativeAtCancelReopen = secondRestart.ReadCancelledNative(reopened: true);
                secondRestart.ReviewImport();
            }
            secondRestart.Import(loseAck: true);
            var importUnacknowledged = secondRestart.State.Imported is null && secondRestart.ReadNative().Length == 1;
            var thirdRestart = new OwnedJob(root.FullName, events, fault);
            thirdRestart.Import(loseAck: false);
            var recoveredImport = thirdRestart.State;
            new OwnedJob(root.FullName, events, fault).Import(loseAck: false);
            return new(interrupted, reopened, unacknowledged, reopenedPublish, firstEffect, accepted, replayed, reviewed,
                cancelled, retained, reopenedCancelled, nativeAtCancel, nativeAtCancelReopen,
                recoveredImport, thirdRestart.State, thirdRestart.ReadPublished(),
                thirdRestart.ReadNative(), thirdRestart.Transcript, beforeDigest, Digest(Pcm), thirdRestart.StagedFiles(), importUnacknowledged,
                beforeApproval, reopenedBeforeApproval);
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed record Packet(Guid Job, Guid Approval, Tag Tags, byte[] Audio);

    /// <summary>Test-owned journal and files. Every reopen reconstructs the owner from persisted bytes.</summary>
    private sealed class OwnedJob
    {
        private readonly string spool;
        private readonly List<string> audit;
        private readonly string fault;
        private readonly List<OpticalRead> opticalReads = [];
        private readonly List<StagedRead> stagedReads = [];
        private readonly List<string> disposalCalls = [];
        private string Journal => IOPath.Combine(spool, "job.json");

        internal OwnedJob(string root, List<string> audit, string fault)
        {
            spool = root;
            this.audit = audit;
            this.fault = fault;
            foreach (var phase in new[] { "staged", "published", "imported" })
                Directory.CreateDirectory(IOPath.Combine(spool, phase));
            if (!File.Exists(Journal)) Save(new(Guid.NewGuid(), Guid.NewGuid(), "review", null, null));
        }

        internal Job State => JsonSerializer.Deserialize<Job>(File.ReadAllBytes(Journal))!;
        internal string[] Transcript => audit.ToArray();
        internal OpticalRead[] OpticalReads => [.. opticalReads];
        internal StagedRead[] StagedReads => [.. stagedReads];
        internal string[] DisposalCalls => [.. disposalCalls];
        private void Save(Job value) => File.WriteAllBytes(Journal, JsonSerializer.SerializeToUtf8Bytes(value));
        private string FilePath(string phase, Tag tag) => IOPath.Combine(spool, phase, FileName(tag));
        internal string[] StagedFiles() => Directory.GetFiles(IOPath.Combine(spool, "staged")).Select(IOPath.GetFileName).Select(value => value!).ToArray();
        internal OwnedFile[] ReadPublished() => ReadFiles("published");
        internal OwnedFile[] ReadNative() => ReadFiles("imported");
        internal OwnedFile[] ReadCancelledNative(bool reopened)
        {
            var files = ReadNative();
            audit.Add(reopened ? "readback:native-after-cancel-reopen" : "readback:native-after-cancel");
            return files;
        }

        internal UnapprovedStaging ObserveUnapprovedStaging()
        {
            var destination = IOPath.Combine(spool, "published");
            var stage = FilePath(fault == "stage-outside-job" ? "unowned" : "staged", First);
            var jobRoot = IOPath.Combine(spool, "staged");
            var actual = File.Exists(stage) ? ReadFile(stage) : null;
            return new(Directory.EnumerateFileSystemEntries(destination, "*", SearchOption.AllDirectories).ToArray(),
                string.Equals(IOPath.GetDirectoryName(stage), jobRoot, StringComparison.Ordinal),
                actual?.FileSha256, actual?.AudioSha256, actual?.Tags);
        }

        internal Placement ObservePlacement() => new(ReadFile(FilePath("staged", First))!, ReadPublished(), ReadNative());

        internal string Capture(string scenario)
        {
            audit.Add("progress:started");
            var acquired = new List<WorkerPort>();
            var result = ReadAndEncode(scenario, acquired);
            foreach (var port in acquired)
            {
                if (fault == $"{port.Name}-double-dispose")
                    port.Dispose();
            }
            Save(State with { Phase = result });
            audit.Add($"progress:{result}");
            if (fault == "progress-after-terminal") audit.Add("progress:track-1-verified");
            return result;
        }

        private string ReadAndEncode(string scenario, List<WorkerPort> acquired)
        {
            using var optical = new WorkerPort(audit, disposalCalls, "optical", fault);
            acquired.Add(optical);
            if (scenario == "missing-disc") return "disc-unavailable";
            var start = scenario == "unsafe-range" ? -1 : 150;
            var audio = optical.ReadOptical(DiscId, First.Number, start, 4, opticalReads);
            if (audio is null) return "optical-read-out-of-scope";
            using var encoder = new WorkerPort(audit, disposalCalls, "encoder", fault);
            acquired.Add(encoder);
            audit.Add("encode:1");
            var staged = FilePath("staged", First);
            if (scenario != "missing-staged")
                CaptureFile(staged, scenario == "wrong-tags" ? First with { Artist = Guest } : First,
                    scenario == "wrong-audio" ? [0, 91, 0, 89] : audio);
            if (fault == "encoder-dispose-before-readback") encoder.Dispose();
            if (fault == "early-progress") audit.Add("progress:track-1-verified");
            audit.Add("readback:staged");
            var observed = ReadFile(staged);
            var verified = Verified(observed);
            stagedReads.Add(new(FileName(First), observed, verified));
            audit.Add(verified ? "verify:staged:matched" : "verify:staged:rejected");
            if (observed is null) return "staged-output-missing";
            if (!verified) return "staged-output-does-not-match-review";
            if (fault is not ("omits-progress" or "early-progress")) audit.Add("progress:track-1-verified");
            if (scenario != "interrupt") return "verified";
            var incomplete = FilePath("staged", Second);
            var partial = optical.ReadOptical(DiscId, Second.Number, 154, 4, opticalReads)!;
            CaptureFile(incomplete, Second, partial);
            File.Delete(incomplete);
            audit.Add("discard:2");
            switch (fault)
            {
                case "leak-verified-stage":
                    File.Copy(staged, IOPath.Combine(spool, "published", ".retained.part"));
                    break;
                case "stage-outside-job":
                    Directory.CreateDirectory(IOPath.Combine(spool, "unowned"));
                    File.Move(staged, FilePath("unowned", First));
                    break;
                case "mutate-verified-stage":
                    CaptureFile(staged, First, [0, 91, 0, 89]);
                    break;
            }
            return "interrupted";
        }

        internal OwnedFile? Publish(bool loseAck)
        {
            var state = State;
            var path = FilePath("published", First);
            var staged = FilePath("staged", First);
            var observed = ReadFile(path);
            if (observed is not null && fault != "republishes-on-reopen" &&
                (!Verified(observed) || fault != "trust-published-bytes" && observed != ReadFile(staged)))
            {
                audit.Add("refuse:published-collision");
                return null;
            }
            if (observed is null || fault == "republishes-on-reopen")
            {
                if (fault == "publish-without-proof")
                {
                    if (!File.Exists(staged)) CaptureFile(staged, First, Pcm);
                }
                else if (state.Phase is not ("interrupted" or "verified") || !Verified(ReadFile(staged)))
                    return null;
                File.Copy(staged, path, overwrite: fault == "republishes-on-reopen");
                audit.Add("effect:publish");
                observed = ReadFile(path);
            }
            if (!Verified(observed) || loseAck) return null;
            Save(state with { Phase = "verified", Accepted = observed });
            return observed;
        }

        private string TransferPath => IOPath.Combine(spool, "published", ".approved-transfer.part");
        private string ApprovalJournal => IOPath.Combine(spool, "admission.json");

        internal void RenameBeforeCheckpoint()
        {
            var verified = ReadFile(FilePath("staged", First))!;
            Assert.True(Verified(verified));
            File.Copy(FilePath("staged", First), TransferPath);
            File.WriteAllBytes(ApprovalJournal, JsonSerializer.SerializeToUtf8Bytes(verified));
            File.Move(TransferPath, FilePath("published", First), overwrite: false);
            audit.Add("effect:publication-rename");
        }

        internal CancelledPublication CancelAfterOwnedRename()
        {
            var privateCopy = File.Exists(FilePath("staged", First));
            var transferConsumed = !File.Exists(TransferPath);
            var final = ReadFile(FilePath("published", First));
            var admitted = JsonSerializer.Deserialize<OwnedFile>(File.ReadAllBytes(ApprovalJournal));
            var state = State;
            var acknowledged = fault != "ignore-owned-rename" && transferConsumed && final == admitted ? final : state.Accepted;
            Save(state with { Phase = "cancelled", Accepted = acknowledged });
            var reopened = State;
            return new(privateCopy, transferConsumed, reopened.Phase, reopened.Accepted, ReadPublished(), ReadNative());
        }

        internal void ReviewImport()
        {
            if (State.Accepted is null) throw new InvalidOperationException("Published output requires approval before import.");
            audit.Add("review:import");
            Save(State with { Phase = "import-review" });
        }

        internal void CancelReview()
        {
            if (fault == "cancel-imports-output") Import(loseAck: false);
            Save(State with { Phase = "verified" });
            if (fault == "cancel-removes-verified-output") File.Move(FilePath("published", First), IOPath.Combine(spool, "cancel-lost.flac"));
            audit.Add("review:cancel-retain");
            if (fault == "cancel-removes-verified-output")
                File.Copy(IOPath.Combine(spool, "cancel-lost.flac"), FilePath("staged", First), overwrite: true);
        }

        internal void Import(bool loseAck)
        {
            var state = State;
            var destination = FilePath("imported", First);
            if (state.Phase is not ("complete" or "import-review")) return;
            var source = FilePath("published", First);
            var published = ReadFile(source);
            if (fault != "ignore-published-handoff" && (!Verified(published) || published != state.Accepted))
            {
                audit.Add("refuse:published-identity");
                return;
            }
            var existing = ReadFile(destination);
            if (existing is not null && existing != published && fault is not ("reuse-conflicting-native" or "overwrite-conflicting-native"))
            {
                audit.Add("refuse:native-collision");
                return;
            }
            if (existing is null || fault is "reimports-on-reopen" or "overwrite-conflicting-native")
            {
                File.Copy(source, destination, overwrite: existing is not null);
                audit.Add("effect:import");
            }
            if (!loseAck) Save(state with { Phase = "complete", Imported = ReadFile(destination) });
        }

        private bool Verified(OwnedFile? file)
        {
            var state = State;
            return file is not null && file.Job == state.Id && file.Approval == state.Review &&
                MatchesReviewedOutput(new(file.Tags, FileName(First), file.AudioSha256, FileState.VerifiedStaged), First, Digest(Pcm));
        }
        private void CaptureFile(string path, Tag tag, byte[] audio) =>
            File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(new Packet(State.Id, State.Review, tag, audio)));

        private OwnedFile[] ReadFiles(string phase) => Directory.GetFiles(IOPath.Combine(spool, phase)).Select(path => ReadFile(path)!).ToArray();

        private static OwnedFile? ReadFile(string path)
        {
            if (!File.Exists(path)) return null;
            var bytes = File.ReadAllBytes(path);
            var file = JsonSerializer.Deserialize<Packet>(bytes)!;
            return new(file.Job, file.Approval, file.Tags, Digest(file.Audio), Digest(bytes));
        }
    }

    private sealed class WorkerPort : IDisposable
    {
        private readonly List<string> audit;
        private readonly List<string> disposalCalls;
        private readonly string name;
        private readonly string fault;
        private bool disposed;

        internal WorkerPort(List<string> audit, List<string> disposalCalls, string name, string fault)
        {
            this.audit = audit;
            this.disposalCalls = disposalCalls;
            this.name = name;
            this.fault = fault;
            audit.Add($"open:{name}");
        }

        internal string Name => name;

        internal byte[]? ReadOptical(string disc, int track, int start, int count, List<OpticalRead> readback)
        {
            if (name != "optical" || disposed) throw new InvalidOperationException("Read requires an open optical port.");
            audit.Add($"read:optical:{track}");
            byte[]? bytes = (disc, track, start, count) switch
            {
                (DiscId, 1, 150, 4) => Pcm.ToArray(),
                (DiscId, 2, 154, 4) => [Pcm[0]],
                _ => null
            };
            var sourceIdentity = fault == "read-wrong-disc" ? "other-disc-with-same-sector-layout" : disc;
            readback.Add(new(sourceIdentity, track, start, count, bytes is null ? null : Digest(bytes)));
            return bytes;
        }

        /// <summary>Records each disposal call at the port before applying the idempotent release.</summary>
        /// <remarks>2026-12-12. Task 4 F04, FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc and TR-MEDIAWORKFLOW-ARCH-001#ac-contract.
        /// Observe duplicate calls even when the resource is already released.</remarks>
        public void Dispose()
        {
            disposalCalls.Add(name);
            if (disposed) return;
            disposed = true;
            if (fault == $"{name}-undisposed") return;
            audit.Add($"dispose:{name}");
        }
    }

    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
