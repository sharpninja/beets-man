using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.NativeFfmpegCaseInputs;
using static BeetsMan.Testing.NativeFfmpegWorkflowScenario;
using static BeetsMan.Testing.NativeFfmpegWorkerEvidence;

namespace BeetsMan.Testing;

/// <summary>Verifies Task 4 runtime capability and conversion contracts against independently configurable mock ports.</summary>
/// <remarks>2026-12-12: TEST-MEDIAWORKFLOW-001#ac-mock-then-bind.</remarks>
public sealed class NativeFfmpegWorkflowMockTests
{
    [Fact]
    public Task MediaCapabilitiesFollowInspectedRuntime() =>
        NativeFfmpegWorkflowScenario.MediaCapabilitiesFollowInspectedRuntime(new NativeFfmpegWorkflowMockOwner());

    [Theory]
    [InlineData("missing executable", nameof(NativeMediaIssue.MissingTool), "FFmpeg executable")]
    [InlineData("missing encoder", nameof(NativeMediaIssue.MissingEncoder), "flac encoder")]
    [InlineData("wrong format", nameof(NativeMediaIssue.UnsupportedCombination), "container")]
    [InlineData("invalid compression", nameof(NativeMediaIssue.UnsupportedQuality), "0 and 12")]
    [InlineData("quality kind mismatch", nameof(NativeMediaIssue.UnsupportedQuality), "compression")]
    [InlineData("restricted runtime range", nameof(NativeMediaIssue.UnsupportedQuality), "96 and 192")]
    [InlineData("graphics stream", nameof(NativeMediaIssue.StreamUnavailable), "stream 0")]
    [InlineData("missing stream", nameof(NativeMediaIssue.StreamUnavailable), "stream 7")]
    public Task MediaCapabilitiesRejectInvalidSettings(string rejected, string issue, string diagnosticTerm)
    {
        var (tool, draft) = RejectedCase(rejected);
        return NativeFfmpegWorkflowScenario.MediaCapabilitiesRejectInvalidSettings(new NativeFfmpegWorkflowMockOwner(), tool, draft,
            Enum.Parse<NativeMediaIssue>(issue), diagnosticTerm);
    }

    [Fact]
    public Task ReplacedExecutableInvalidatesReviewedSettings() =>
        NativeFfmpegWorkflowScenario.ReplacedExecutableInvalidatesReviewedSettings(new NativeFfmpegWorkflowMockOwner());

    [Fact]
    public Task VanishedVideoStreamStopsReviewedJob() =>
        NativeFfmpegWorkflowScenario.VanishedVideoStreamStopsReviewedJob(new NativeFfmpegWorkflowMockOwner());

    [Theory]
    [InlineData("audio flac")]
    [InlineData("audio on limited runtime")]
    [InlineData("video default import")]
    [InlineData("video file only")]
    public Task TranscodeAndExtractPreservingSourceAndTags(string workflow)
    {
        var owner = new NativeFfmpegWorkflowMockOwner();
        return workflow switch
        {
            "audio flac" => NativeFfmpegWorkflowScenario.TranscodeAndExtractPreservingSourceAndTags(owner, AudioDraft(), WaveSource,
                Wave, canCopy: false, shouldImport: false),
            "audio on limited runtime" => NativeFfmpegWorkflowScenario.TranscodeAndExtractPreservingSourceAndTags(owner, AlternateAudioDraft(),
                WaveSource, Wave, canCopy: false, shouldImport: false, runtime: Limited),
            "video default import" => NativeFfmpegWorkflowScenario.TranscodeAndExtractPreservingSourceAndTags(owner, VideoDraft(), MovieSource,
                English, canCopy: true, shouldImport: true),
            "video file only" => NativeFfmpegWorkflowScenario.TranscodeAndExtractPreservingSourceAndTags(owner, VideoDraft(import: false), MovieSource,
                English, canCopy: true, shouldImport: false),
            _ => throw new ArgumentOutOfRangeException(nameof(workflow))
        };
    }

    [Fact]
    public Task IncompatibleCopyOffersExplicitFallback() =>
        NativeFfmpegWorkflowScenario.IncompatibleCopyOffersExplicitFallback(new NativeFfmpegWorkflowMockOwner());

    /// <summary>Checks the independently observed decoded signal of both eligible AAC inputs through explicit encode.</summary>
    /// <remarks>Task 4 F03, FR-MEDIAWORKFLOW-001#ac-convert-extract.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task EncodedExtractionPreservesExactReviewedSignal(bool commentary)
    {
        var selected = commentary ? Commentary : English;
        return NativeFfmpegWorkflowScenario.TranscodeAndExtractPreservingSourceAndTags(new NativeFfmpegWorkflowMockOwner(),
            ForceEncode(selected), MovieSource, selected, canCopy: true, shouldImport: true);
    }

    /// <summary>Tests an incorrect actual map independently of decoded substitution after a correct review.</summary>
    /// <remarks>Task 4 F03, FR-MEDIAWORKFLOW-001#ac-convert-extract.</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task EncodedExtractionRejectsCompatibleWrongStreamAfterReview(bool wrongMapping) =>
        NativeFfmpegWorkerEvidence.EncodedExtractionRejectsCompatibleWrongStreamAfterReview(
            new NativeFfmpegWorkflowMockOwner(stagedFault: wrongMapping ? MockStagedMediaFault.WrongInputMap : MockStagedMediaFault.WrongStream), wrongMapping);

    [Theory]
    [InlineData(nameof(NativeMediaMockDefect.IgnoresWorkerInputMap), true, "a substituted worker input map must block publication")]
    [InlineData(nameof(NativeMediaMockDefect.IgnoresEncodedStreamIdentity), false, "wrong decoded audio after a correct input map must block publication")]
    public async Task EncodedExtractionAssertionRejectsMissingSourceProof(string defect, bool wrongMapping, string reason)
    {
        var owner = new NativeFfmpegWorkflowMockOwner(Enum.Parse<NativeMediaMockDefect>(defect),
            wrongMapping ? MockStagedMediaFault.WrongInputMap : MockStagedMediaFault.WrongStream);
        var rejected = await Assert.ThrowsAnyAsync<XunitException>(() =>
            NativeFfmpegWorkerEvidence.EncodedExtractionRejectsCompatibleWrongStreamAfterReview(owner, wrongMapping));
        Assert.Contains(reason, rejected.Message, StringComparison.Ordinal);
    }

    /// <summary>Observes the encoder port's progress, terminal disposition and disposal in a single scoped job.</summary>
    /// <remarks>Task 4 FFmpeg F04, TR-MEDIAWORKFLOW-ARCH-001#ac-contract and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind.</remarks>
    [Theory]
    [InlineData(nameof(NativeMediaWorkerEvent.Completed))]
    [InlineData(nameof(NativeMediaWorkerEvent.Failed))]
    [InlineData(nameof(NativeMediaWorkerEvent.Interrupted))]
    public Task MediaWorkerReportsProgressAndDisposesPorts(string terminal)
    {
        var expected = Enum.Parse<NativeMediaWorkerEvent>(terminal);
        return NativeFfmpegWorkerEvidence.MediaWorkerReportsProgressAndDisposesPorts(
            new NativeFfmpegWorkflowMockOwner(stagedFault: WorkerFault(expected)), expected);
    }

    [Theory]
    [InlineData(nameof(NativeMediaMockDefect.DropsWorkerProgress), nameof(NativeMediaWorkerEvent.Completed), "the worker reports initial and intermediate progress")]
    [InlineData(nameof(NativeMediaMockDefect.ReordersWorkerProgress), nameof(NativeMediaWorkerEvent.Completed), "worker progress is strictly ordered")]
    [InlineData(nameof(NativeMediaMockDefect.EmitsProgressAfterTerminal), nameof(NativeMediaWorkerEvent.Completed), "the worker must not publish progress after termination")]
    [InlineData(nameof(NativeMediaMockDefect.EmitsProgressAfterTerminal), nameof(NativeMediaWorkerEvent.Interrupted), "the worker must not publish progress after termination")]
    [InlineData(nameof(NativeMediaMockDefect.LeavesWorkerUndisposed), nameof(NativeMediaWorkerEvent.Completed), "the worker port is disposed exactly once after termination")]
    [InlineData(nameof(NativeMediaMockDefect.LeavesWorkerUndisposed), nameof(NativeMediaWorkerEvent.Failed), "the worker port is disposed exactly once after termination")]
    [InlineData(nameof(NativeMediaMockDefect.LeavesWorkerUndisposed), nameof(NativeMediaWorkerEvent.Interrupted), "the worker port is disposed exactly once after termination")]
    public async Task MediaWorkerLifecycleAssertionRejectsInvalidObservations(string defect, string terminal, string reason)
    {
        var expected = Enum.Parse<NativeMediaWorkerEvent>(terminal);
        var owner = new NativeFfmpegWorkflowMockOwner(Enum.Parse<NativeMediaMockDefect>(defect), WorkerFault(expected));
        var rejected = await Assert.ThrowsAnyAsync<XunitException>(() => NativeFfmpegWorkerEvidence.MediaWorkerReportsProgressAndDisposesPorts(owner, expected));
        Assert.Contains(reason, rejected.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(nameof(MockStagedMediaFault.Missing))]
    [InlineData(nameof(MockStagedMediaFault.WrongStream))]
    [InlineData(nameof(MockStagedMediaFault.WrongContainer))]
    [InlineData(nameof(MockStagedMediaFault.LostTag))]
    [InlineData(nameof(MockStagedMediaFault.ChangedCopyPayload))]
    [InlineData(nameof(MockStagedMediaFault.VideoRetained))]
    public Task UnverifiedStagedMediaCannotPublishOrImport(string stagedFault) =>
        NativeFfmpegWorkflowScenario.UnverifiedStagedMediaCannotPublishOrImport(new NativeFfmpegWorkflowMockOwner(
            stagedFault: Enum.Parse<MockStagedMediaFault>(stagedFault)));

    [Theory]
    [InlineData(nameof(NativeMediaMockDefect.IgnoresRuntimeCapabilities), "formats and quality ranges come from the selected executable")]
    [InlineData(nameof(NativeMediaMockDefect.RunsRejectedSettings), "preflight and output verification must observe the exact number of encoder starts")]
    [InlineData(nameof(NativeMediaMockDefect.AcceptsChangedExecutable), nameof(NativeMediaIssue.RuntimeChanged))]
    [InlineData(nameof(NativeMediaMockDefect.SwitchesStream), "review pins the exact selected input stream")]
    [InlineData(nameof(NativeMediaMockDefect.TurnsDefaultImportOff), "extraction defaults to regular import")]
    [InlineData(nameof(NativeMediaMockDefect.RewritesSource), "source file bytes remain identical")]
    [InlineData(nameof(NativeMediaMockDefect.PublishesBeforeVerification), "independent staged readback must finish before publication")]
    [InlineData(nameof(NativeMediaMockDefect.TrustsEncoderExitCode), nameof(NativeMediaIssue.OutputUnverified))]
    [InlineData(nameof(NativeMediaMockDefect.ImportsWhenDisabled), nameof(NativeMediaIssue.ImportDisabled))]
    [InlineData(nameof(NativeMediaMockDefect.ImportsBeforeReview), "native catalog changes only after the exact regular beets import review is accepted")]
    [InlineData(nameof(NativeMediaMockDefect.PublishesSubstitutedArtifact), "the published file must have the exact verified staged bytes")]
    public async Task SharedAssertionsRejectAWorkflowThatIgnoresItsOwners(string defect, string diagnostic)
    {
        var wrong = Enum.Parse<NativeMediaMockDefect>(defect);
        var owner = new NativeFfmpegWorkflowMockOwner(wrong, wrong == NativeMediaMockDefect.TrustsEncoderExitCode ? MockStagedMediaFault.LostTag : MockStagedMediaFault.None);
        var failure = await Assert.ThrowsAnyAsync<XunitException>(() => ExecuteWrongWorkflow(owner, wrong));
        Assert.Contains(diagnostic, failure.Message, StringComparison.Ordinal);
    }

    private static Task ExecuteWrongWorkflow(INativeFfmpegWorkflowScenario owner, NativeMediaMockDefect defect) => defect switch
    {
        NativeMediaMockDefect.IgnoresRuntimeCapabilities => NativeFfmpegWorkflowScenario.MediaCapabilitiesFollowInspectedRuntime(owner),
        NativeMediaMockDefect.RunsRejectedSettings => NativeFfmpegWorkflowScenario.MediaCapabilitiesRejectInvalidSettings(owner,
            LimitedTool, AudioDraft(), NativeMediaIssue.MissingEncoder, "flac encoder"),
        NativeMediaMockDefect.AcceptsChangedExecutable => NativeFfmpegWorkflowScenario.ReplacedExecutableInvalidatesReviewedSettings(owner),
        NativeMediaMockDefect.TrustsEncoderExitCode => NativeFfmpegWorkflowScenario.UnverifiedStagedMediaCannotPublishOrImport(owner),
        NativeMediaMockDefect.ImportsWhenDisabled => NativeFfmpegWorkflowScenario.TranscodeAndExtractPreservingSourceAndTags(owner, VideoDraft(import: false),
            MovieSource, English, canCopy: true, shouldImport: false),
        _ => NativeFfmpegWorkflowScenario.TranscodeAndExtractPreservingSourceAndTags(owner, VideoDraft(),
            MovieSource, English, canCopy: true, shouldImport: true)
    };

    private static MockStagedMediaFault WorkerFault(NativeMediaWorkerEvent outcome) => outcome switch
    {
        NativeMediaWorkerEvent.Completed => MockStagedMediaFault.None,
        NativeMediaWorkerEvent.Failed => MockStagedMediaFault.WorkerFailed,
        NativeMediaWorkerEvent.Interrupted => MockStagedMediaFault.WorkerInterrupted,
        _ => throw new ArgumentOutOfRangeException(nameof(outcome))
    };
}
