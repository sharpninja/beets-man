using Xunit;
using static BeetsMan.Testing.ReviewedDiscRipAssertions;

namespace BeetsMan.Testing;

/// <summary>Checks CD boundary failures, durable side effects and worker lifetime from independent observation.</summary>
/// <remarks>Task 4 F01, F02 and optical F04. Keep these observations when binding the same cases to real owners.</remarks>
internal static class ReviewedDiscRipRecoveryAssertions
{
    internal const string DisposeInvocationCount = "Dispose every acquired optical and encoder port exactly once at its call boundary.";
    internal sealed record OwnedFile(Guid Job, Guid Approval, Tag Tags, string AudioSha256, string FileSha256);
    internal sealed record OpticalRead(string Disc, int Track, int StartSector, int Sectors, string? PcmSha256);
    internal sealed record StagedRead(string File, OwnedFile? FileContents, bool MatchedReview);
    internal sealed record Failure(string ActualCode, string[] Calls, OwnedFile[] Published, OwnedFile[] Imported,
        OpticalRead[] OpticalReads, StagedRead[] StagedReads, string[] DisposalCalls);
    internal sealed record Job(Guid Id, Guid Review, string Phase, OwnedFile? Accepted, OwnedFile? Imported);
    internal sealed record Recovery(Job Interrupted, Job ReopenedStage, Job Unacknowledged, Job ReopenedPublish,
        OwnedFile InitialFileEffect, OwnedFile RecoveredPublication, OwnedFile RepeatPublication,
        Job Reviewed, Job? Cancelled, OwnedFile? RetainedAfterCancel, Job? ReopenedCancelled,
        OwnedFile[] NativeAtCancel, OwnedFile[] NativeAtCancelReopen,
        Job RecoveredImport, Job RepeatedImport, OwnedFile[] Published, OwnedFile[] Native, string[] Calls,
        string SourceDigestBefore, string SourceDigestAfter, string[] StagedFiles, bool ImportBeforeAcknowledged,
        UnapprovedStaging BeforeApproval, UnapprovedStaging ReopenedBeforeApproval);

    internal sealed record UnapprovedStaging(string[] DestinationEntries, bool UnderPrivateJobRoot,
        string? StagedSha256, string? DecodedPcmSha256, Tag? Tags);

    /// <summary>Checks an interrupted job's destination and its independently reopened verified stage.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind require private staging even before explicit publication after reopening.</remarks>
    internal static void VerifyUnapprovedStaging(UnapprovedStaging observed, Tag expectedTags, string expectedFileSha256,
        string expectedPcmSha256)
    {
        Assert.True(observed.DestinationEntries.Length == 0, "The destination must have zero entries before approval.");
        Assert.True(observed.UnderPrivateJobRoot, "The verified stage must be inside the current private job directory.");
        Assert.True(observed.StagedSha256 == expectedFileSha256, "Independently reopened staged bytes must match the verified receipt.");
        Assert.Equal(expectedPcmSha256, observed.DecodedPcmSha256);
        Assert.Equal(expectedTags, observed.Tags);
    }

    internal const string CancelAcknowledgesOwnedRename = "Cancel must acknowledge the owned final rename while its private copy still exists.";

    internal sealed record CancelledPublication(bool PrivateCopyBeforeCancel, bool TransferConsumed, string Phase,
        OwnedFile? Acknowledged, OwnedFile[] Destination, OwnedFile[] Native);

    /// <summary>Checks that cancellation recognizes the previously approved final file without publishing or importing again.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc preserves the owned effect during lost bookkeeping after rename.</remarks>
    internal static void VerifyCancelAfterOwnedRename(CancelledPublication actual, OwnedFile expected)
    {
        Assert.True(actual.PrivateCopyBeforeCancel);
        Assert.True(actual.TransferConsumed);
        Assert.Equal("cancelled", actual.Phase);
        Assert.Equal(expected, Assert.Single(actual.Destination));
        Assert.Empty(actual.Native);
        Assert.True(actual.Acknowledged == expected, CancelAcknowledgesOwnedRename);
    }

    internal enum Destination { PublishedReplay, PublishedHandoff, NativeImport }
    internal enum Conflict { Job, Approval, Bytes }
    internal sealed record Placement(OwnedFile Staged, OwnedFile[] Published, OwnedFile[] Native);
    internal sealed record Collision(Job Before, Job After, Placement BeforeFiles, Placement AfterFiles,
        bool ReturnedPublishedOutput, string[] Calls);

    internal static void VerifyBlocked(Failure actual, string sourceCase)
    {
        var code = sourceCase switch
        {
            "missing-disc" => "disc-unavailable",
            "unsafe-range" => "optical-read-out-of-scope",
            "missing-staged" => "staged-output-missing",
            _ => "staged-output-does-not-match-review"
        };
        Assert.Equal(code, actual.ActualCode);
        Assert.Empty(actual.Published);
        Assert.Empty(actual.Imported);
        Assert.DoesNotContain(actual.Calls, call => call is "effect:publish" or "effect:import" or "progress:verified");
        if (sourceCase is "missing-disc" or "unsafe-range")
            Assert.DoesNotContain("encode:1", actual.Calls);
        else
            Assert.Contains("readback:staged", actual.Calls);
    }

    internal static void VerifyRestart(Recovery actual, Tag track, bool cancels)
    {
        if (cancels)
        {
            Assert.True(actual.NativeAtCancel.Length == 0 && actual.NativeAtCancelReopen.Length == 0,
                "Cancel must leave zero native files before a separate import review.");
        }
        var interrupted = actual.Interrupted;
        Assert.Equal("interrupted", interrupted.Phase);
        Assert.Equal(interrupted, actual.ReopenedStage);
        Assert.Equal(interrupted, actual.Unacknowledged);
        Assert.Equal("verified", actual.ReopenedPublish.Phase);
        Assert.Equal("import-review", actual.Reviewed.Phase);
        Assert.Equal("complete", actual.RecoveredImport.Phase);
        Assert.Equal(actual.RecoveredImport, actual.RepeatedImport);
        Assert.All(new[] { actual.ReopenedStage, actual.ReopenedPublish, actual.Reviewed, actual.RecoveredImport }, job =>
            Assert.Equal((interrupted.Id, interrupted.Review), (job.Id, job.Review)));
        Assert.Equal(track, actual.InitialFileEffect.Tags);
        Assert.Equal((interrupted.Id, interrupted.Review), (actual.InitialFileEffect.Job, actual.InitialFileEffect.Approval));
        Assert.Equal(actual.InitialFileEffect, actual.RecoveredPublication);
        Assert.Equal(actual.RecoveredPublication, actual.RepeatPublication);
        Assert.Equal(actual.RecoveredPublication, Assert.Single(actual.Published));
        Assert.Equal(actual.RecoveredPublication, Assert.Single(actual.Native));
        Assert.Equal(actual.RecoveredPublication, actual.RepeatedImport.Imported);
        Assert.True(actual.ImportBeforeAcknowledged);
        Assert.Equal(actual.SourceDigestBefore, actual.SourceDigestAfter);
        Assert.Equal(actual.SourceDigestBefore, actual.RecoveredPublication.AudioSha256);
        VerifyUnapprovedStaging(actual.BeforeApproval, track, actual.InitialFileEffect.FileSha256, actual.SourceDigestBefore);
        VerifyUnapprovedStaging(actual.ReopenedBeforeApproval, track, actual.InitialFileEffect.FileSha256, actual.SourceDigestBefore);
        Assert.Equal([FileName(track)], actual.StagedFiles);
        Assert.Single(actual.Calls, call => call == "effect:publish");
        Assert.Single(actual.Calls, call => call == "effect:import");
        Assert.Single(actual.Calls, call => call == "discard:2");
        if (cancels)
        {
            Assert.Equal(actual.ReopenedPublish, actual.Cancelled);
            Assert.Equal(actual.Cancelled, actual.ReopenedCancelled);
            Assert.Equal(actual.RecoveredPublication, actual.RetainedAfterCancel);
            var cancel = Array.IndexOf(actual.Calls, "review:cancel-retain");
            Assert.True(cancel > Array.IndexOf(actual.Calls, "effect:publish"));
            Assert.True(cancel < Array.IndexOf(actual.Calls, "effect:import"));
            var cancelRead = Array.IndexOf(actual.Calls, "readback:native-after-cancel");
            var reopenedRead = Array.IndexOf(actual.Calls, "readback:native-after-cancel-reopen");
            var repeatReview = Array.LastIndexOf(actual.Calls, "review:import");
            Assert.True(cancel < cancelRead && cancelRead < reopenedRead && reopenedRead < repeatReview,
                "Take independent native readbacks at Cancel and reopen before the second review.");
            Assert.Equal(2, actual.Calls.Count(call => call == "review:import"));
        }
        else
        {
            Assert.Null(actual.Cancelled);
            Assert.Single(actual.Calls, call => call == "review:import");
        }
    }

    internal static void VerifyCollision(Collision actual, Destination target, Conflict kind, Tag reviewed, string pcm)
    {
        var before = actual.BeforeFiles;
        var after = actual.AfterFiles;
        Assert.Equal(new OwnedFile(actual.Before.Id, actual.Before.Review, reviewed, pcm, before.Staged.FileSha256), before.Staged);
        var competing = Assert.Single(target == Destination.NativeImport ? before.Native : before.Published);
        switch (kind)
        {
            case Conflict.Job:
                Assert.NotEqual(before.Staged.Job, competing.Job);
                Assert.Equal(before.Staged.Approval, competing.Approval);
                break;
            case Conflict.Approval:
                Assert.Equal(before.Staged.Job, competing.Job);
                Assert.NotEqual(before.Staged.Approval, competing.Approval);
                break;
            case Conflict.Bytes:
                Assert.Equal((before.Staged.Job, before.Staged.Approval), (competing.Job, competing.Approval));
                break;
        }
        Assert.Equal((reviewed, pcm), (competing.Tags, competing.AudioSha256));
        Assert.NotEqual(before.Staged.FileSha256, competing.FileSha256);
        if (target == Destination.PublishedReplay)
            Assert.Null(actual.Before.Accepted);
        else
            Assert.Equal(before.Staged, actual.Before.Accepted);
        if (target == Destination.NativeImport)
            Assert.Equal(before.Staged, Assert.Single(before.Published));
        else
            Assert.Empty(before.Native);

        Assert.True(before.Staged == after.Staged && before.Published.SequenceEqual(after.Published) && before.Native.SequenceEqual(after.Native),
            "Preserve the reviewed staged output and the pre-existing destination bytes.");
        Assert.True(!actual.ReturnedPublishedOutput && actual.After == actual.Before && actual.After.Imported is null,
            "A conflicting destination must not acknowledge publication or record native completion.");
        var expected = target switch
        {
            Destination.PublishedReplay => "refuse:published-collision",
            Destination.PublishedHandoff => "refuse:published-identity",
            _ => "refuse:native-collision"
        };
        Assert.True(actual.Calls.SequenceEqual([expected]), "Refuse the exact conflicting boundary without another publish or import effect.");
    }

    internal static void VerifyLifetime(Failure evidence, string terminal, bool openedEncoder, bool producedTrack,
        Tag approved, string pcm, string interruptedPcm)
    {
        const string TrackProgress = "progress:track-1-verified";
        var observed = evidence.Calls;
        Assert.Equal(terminal, evidence.ActualCode);
        var last = $"progress:{terminal}";
        Assert.True(observed.Last() == last && observed.Count(item => item == last) == 1,
            "Emit one terminal progress event and do not publish progress after it.");
        var progressIndex = Array.IndexOf(observed, TrackProgress);
        var readbackIndex = Array.IndexOf(observed, "readback:staged");
        var proofIndex = Array.IndexOf(observed, "verify:staged:matched");
        Assert.True(producedTrack
                ? observed.Count(item => item == TrackProgress) == 1 && readbackIndex >= 0 && readbackIndex < proofIndex && proofIndex < progressIndex
                : progressIndex < 0 && proofIndex < 0,
            "Verified track progress must follow independent staged PCM and tag readback.");
        Assert.True(observed.Count(item => item == "dispose:optical") == 1 &&
            observed.Count(item => item == "dispose:encoder") == (openedEncoder ? 1 : 0),
            "Dispose every acquired optical and encoder port exactly once on this terminal path.");

        var expected = new List<string> { "progress:started", "open:optical" };
        if (openedEncoder)
        {
            var trackReads = new List<OpticalRead> { new(DiscId, approved.Number, 150, 4, pcm) };
            if (terminal == "interrupted") trackReads.Add(new(DiscId, 2, 154, 4, interruptedPcm));
            Assert.True(trackReads.SequenceEqual(evidence.OpticalReads), "Read exact approved disc sectors through the acquired optical port.");
            var reopened = Assert.Single(evidence.StagedReads);
            Assert.Equal(FileName(approved), reopened.File);
            Assert.True(reopened.MatchedReview == producedTrack, "Report checked staged PCM and tags before promoting the track.");
            Assert.Equal(producedTrack, reopened.FileContents is { } file && file.Tags == approved && file.AudioSha256 == pcm);
            expected.AddRange(["read:optical:1", "open:encoder", "encode:1", "readback:staged"]);
            expected.Add(producedTrack ? "verify:staged:matched" : "verify:staged:rejected");
            if (producedTrack) expected.Add(TrackProgress);
            if (terminal == "interrupted") expected.AddRange(["read:optical:2", "discard:2"]);
            expected.Add("dispose:encoder");
        }
        else
        {
            if (terminal == "optical-read-out-of-scope")
            {
                Assert.Equal(new OpticalRead(DiscId, approved.Number, -1, 4, null), Assert.Single(evidence.OpticalReads));
                expected.Add("read:optical:1");
            }
            else
            {
                Assert.Empty(evidence.OpticalReads);
            }
            Assert.Empty(evidence.StagedReads);
        }
        expected.AddRange(["dispose:optical", last]);
        Assert.True(expected.SequenceEqual(observed), "Read, verify and dispose while the corresponding worker ports are owned and in exact order.");
        string[] expectedDisposals = openedEncoder ? ["encoder", "optical"] : ["optical"];
        Assert.True(expectedDisposals.SequenceEqual(evidence.DisposalCalls), DisposeInvocationCount);
    }
    internal enum CancelBoundary { BeforeRename, RenamedPrivateRetained, RenamedPrivateRemoved }
    internal sealed record OpticalFileReceipt(string File, string Sha256);
    internal sealed record OpticalDestination(OpticalFileReceipt File, string BirthIdentity);
    internal sealed record OpticalSettlement(bool ActiveTokenSignalled, bool StaleRejected, string Phase,
        long PreviousRevision, long TerminalRevision, long ReplayRevision, int CheckpointWrites,
        bool PrivateExistedAtCancel, bool TransferExistedAtCancel, bool FirstPrivateExistsAfter,
        bool ApprovedTransferRemains, int CompletedRenames, OpticalFileReceipt[] Published,
        OpticalDestination[] FinalFiles, string[] DestinationEntries, OpticalFileReceipt[] RetainedTracks,
        string[] NativeFiles);

    internal const string StaleOpticalCancelGuard = "A stale Cancel must not trigger settlement or signal the active token.";
    internal const string OpticalReceiptGuard = "The terminal receipt must acknowledge the exact owned rename once.";
    internal const string OpticalIdentityGuard = "Independently reopened final output must match the reserved birth identity.";
    internal const string OpticalDigestGuard = "Independently reopened final bytes must match the approved digest.";
    internal const string OpticalTerminalWriteGuard = "Settlement and terminal state must advance together exactly once.";
    internal const string OpticalRetainedSubsetGuard = "Cancellation must preserve the other verified private tracks without publishing them.";

    /// <summary>Compares cancellation to independently observed native file, retained subset and exact durable receipt.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind reuse the same active and idle settlement observations.</remarks>
    internal const string OpticalReservationAtPauseGuard = "The uncommitted reservation must match the independently observed pause.";
    internal const string OpticalReservationCleanupGuard = "An uncommitted cancellation must leave the destination empty.";

    /// <remarks>2026-12-16: TEST-MEDIAWORKFLOW-001#ac-mock-then-bind separates the held Windows reservation from the settled destination.</remarks>
    internal static void VerifyOpticalSettlement(OpticalSettlement actual, bool active, CancelBoundary boundary,
        OpticalDestination approved, OpticalFileReceipt other, bool namedReservationAtPause)
    {
        var moved = boundary != CancelBoundary.BeforeRename;
        Assert.True(actual.StaleRejected, StaleOpticalCancelGuard);
        Assert.Equal(active, actual.ActiveTokenSignalled);
        Assert.Equal(boundary != CancelBoundary.RenamedPrivateRemoved, actual.PrivateExistedAtCancel);
        Assert.True(actual.TransferExistedAtCancel == (namedReservationAtPause && !moved), OpticalReservationAtPauseGuard);
        Assert.Equal("cancelled", actual.Phase);
        Assert.True(actual.TerminalRevision == actual.PreviousRevision + 1 &&
            actual.ReplayRevision == actual.TerminalRevision && actual.CheckpointWrites == 1, OpticalTerminalWriteGuard);
        Assert.True(actual.Published.SequenceEqual(moved ? [approved.File] : []), OpticalReceiptGuard);
        Assert.Equal(!moved, actual.ApprovedTransferRemains);
        Assert.Equal(!moved, actual.FirstPrivateExistsAfter);
        Assert.Equal(moved ? 1 : 0, actual.CompletedRenames);
        Assert.True(actual.RetainedTracks.SequenceEqual([other]), OpticalRetainedSubsetGuard);
        Assert.Empty(actual.NativeFiles);

        if (moved)
        {
            var final = Assert.Single(actual.FinalFiles);
            Assert.Equal(approved.File.File, final.File.File);
            Assert.True(approved.BirthIdentity == final.BirthIdentity, OpticalIdentityGuard);
            Assert.True(approved.File.Sha256 == final.File.Sha256, OpticalDigestGuard);
            Assert.Equal([approved.File.File], actual.DestinationEntries);
        }
        else
        {
            Assert.Empty(actual.FinalFiles);
            Assert.True(actual.DestinationEntries.Length == 0, OpticalReservationCleanupGuard);
        }
    }
    internal const string OpticalProtectedCommitGuard = "The publication boundary must receive the independently verified open object.";
    internal const string OpticalCommitBytesGuard = "Every visible final effect must contain only the verified bytes.";
    internal const string OpticalNoReplaceGuard = "A competing final file must remain unchanged.";
    internal const string OpticalCommittedRecoveryGuard = "An independently verified owned final must receive exactly one durable receipt.";
    internal const string OpticalOldNamePreservedGuard = "The unrelated entry at the former transfer name must remain unchanged.";
    internal const string OpticalCleanupRecoveryGuard = "Optional cleanup cannot invalidate the verified final receipt.";

    internal sealed record OpticalCommit(string CandidateBirthIdentity, string CandidateDigest, bool ProtectedObjectHeld,
        OpticalDestination[] VisibleEffects, OpticalDestination? ObservedFinal, int NativeCommitCount);
    internal sealed record OpticalRecovery(OpticalDestination OwnedFinal, OpticalDestination? RetiredBefore,
        OpticalDestination? RetiredAfter, bool CleanupFault, int FinalEffects, int DurableReceipts, bool PendingAfter,
        OpticalFileReceipt[] RecordedFinals, bool CleanupFailureLogged);

    /// <summary>Checks source continuity and the first visible effect without inferring it from the eventual job status.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind retain the verified object across native publication.</remarks>
    internal static void VerifyOpticalCommit(OpticalCommit actual, OpticalDestination approved,
        OpticalDestination? incumbent, bool publishes)
    {
        Assert.True(actual.ProtectedObjectHeld && actual.CandidateBirthIdentity == approved.BirthIdentity &&
            actual.CandidateDigest == approved.File.Sha256, OpticalProtectedCommitGuard);
        if (publishes)
        {
            Assert.True(actual.VisibleEffects.SequenceEqual([approved]), OpticalCommitBytesGuard);
            Assert.Equal(approved, actual.ObservedFinal);
            Assert.Equal(1, actual.NativeCommitCount);
        }
        else
        {
            Assert.True(actual.ObservedFinal == incumbent, OpticalNoReplaceGuard);
            Assert.Empty(actual.VisibleEffects);
            Assert.Equal(0, actual.NativeCommitCount);
        }
    }

    /// <summary>Checks independent final ownership, terminal persistence and isolated cleanup after restart or Cancel.</summary>
    /// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind prove an owned receipt even when a retired name is occupied or cleanup fails.</remarks>
    internal static void VerifyOwnedOpticalRecovery(OpticalRecovery actual, OpticalDestination approved)
    {
        Assert.Equal(approved, actual.OwnedFinal);
        Assert.True(actual.RetiredBefore == actual.RetiredAfter, OpticalOldNamePreservedGuard);
        Assert.Equal(0, actual.FinalEffects);
        if (actual.CleanupFault)
            Assert.True(actual.CleanupFailureLogged && actual.DurableReceipts == 1 && !actual.PendingAfter, OpticalCleanupRecoveryGuard);
        Assert.True(actual.DurableReceipts == 1 && !actual.PendingAfter &&
            actual.RecordedFinals.SequenceEqual([approved.File]), OpticalCommittedRecoveryGuard);
    }
    internal const string UnsupportedOpticalCode = "media-protected-publication-unavailable";
    internal const string UnsupportedOpticalOutcomeGuard = "Unsupported protected publication must report its exact recoverable outcome.";
    internal const string UnsupportedOpticalPrivateGuard = "Unsupported publication must retain the original exact private capture.";
    internal const string UnsupportedOpticalEffectsGuard = "Unsupported publication must leave destination, receipt and import draft empty.";
    internal sealed record UnsupportedOpticalPublication(string Diagnostic, bool Retriable, OpticalFileReceipt? Preserved,
        int VisibleFinals, int Published, bool DraftAvailable);

    /// <summary>Checks recoverable lack of a protected destination primitive without exposing captured media.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind preserve verified private content for another destination.</remarks>
    internal static void VerifyUnsupportedOpticalPublication(UnsupportedOpticalPublication current, OpticalFileReceipt expected)
    {
        Assert.True(current.Diagnostic == UnsupportedOpticalCode && current.Retriable, UnsupportedOpticalOutcomeGuard);
        Assert.True(current.Preserved == expected, UnsupportedOpticalPrivateGuard);
        Assert.True(current.VisibleFinals == 0 && current.Published == 0 && !current.DraftAvailable, UnsupportedOpticalEffectsGuard);
    }
    internal const string OpticalIdentityCleanupReplyGuard = "Native cleanup identity rejection must not fail the command after a durable receipt.";
    internal const string OpticalIdentityCleanupStateGuard = "The verified receipt and terminal state must remain observable after native identity rejection.";
    internal const string OpticalIdentityCleanupDraftGuard = "Only the completed publication must offer its exact approved import draft.";
    internal const string OpticalIdentityCleanupWarningGuard = "The optional cleanup warning must retain the native InvalidDataException.";
    internal const string OpticalIdentityCleanupPreservationGuard = "Rejected cleanup must preserve both stage names and unrelated bytes.";

    internal sealed record OpticalCleanupDraft(OpticalFileReceipt File, Guid Library, Guid Catalog);

    internal sealed record OpticalCleanupIdentityObservation(bool CommandCompleted, string Terminal, OpticalDestination OnDiskFinal,
        OpticalFileReceipt[] Receipts, bool Pending, int AdditionalCommits, bool WarnedInvalidData,
        OpticalCleanupDraft? Draft, string? DraftFailure, string StageDigest, string AliasDigest, string UnrelatedDigest);

    /// <summary>Checks the exact terminal and draft outcomes after the native private-stage ownership boundary refuses cleanup.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind preserve verified effects, linked evidence, and unrelated files.</remarks>
    internal static void VerifyOpticalCleanupIdentityRejection(OpticalCleanupIdentityObservation actual, string terminal,
        OpticalDestination expected, OpticalCleanupDraft? draft, string unrelatedDigest)
    {
        Assert.True(actual.CommandCompleted, OpticalIdentityCleanupReplyGuard);
        Assert.True(actual.Terminal == terminal && actual.OnDiskFinal == expected && actual.Receipts.SequenceEqual([expected.File]) &&
            !actual.Pending && actual.AdditionalCommits == 0, OpticalIdentityCleanupStateGuard);
        Assert.True(actual.Draft == draft && actual.DraftFailure == (draft is null ? "media-import-unavailable" : null),
            OpticalIdentityCleanupDraftGuard);
        Assert.True(actual.WarnedInvalidData, OpticalIdentityCleanupWarningGuard);
        Assert.True(actual.StageDigest == expected.File.Sha256 && actual.AliasDigest == expected.File.Sha256 &&
            actual.UnrelatedDigest == unrelatedDigest, OpticalIdentityCleanupPreservationGuard);
    }
}
