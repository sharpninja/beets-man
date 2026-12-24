using System.Collections.Immutable;
using Xunit;
using static BeetsMan.Testing.NativeFfmpegWorkflowScenario;

namespace BeetsMan.Testing;

internal enum NativeMediaWorkerEvent { Opened, Progress, Completed, Failed, Interrupted, Disposed }
internal sealed record NativeMediaWorkerObservation(Guid ReviewId, NativeMediaWorkerEvent Event, int? Percent = null);
internal sealed record NativeMediaInputMap(string SourcePath, string SourceFileDigest, int StreamIndex, string StreamPayloadDigest);
internal sealed record NativeDecodedAudio(int SampleRate, ImmutableArray<double> Samples);
internal sealed record NativeEncodeIdentityFixture(NativeMediaTool Runtime, NativeMediaDraft Draft, NativeMediaSource Source,
    NativeMediaStream Selected, NativeMediaStream Decoy, int SelectedTone, int DecoyTone);

/// <summary>Shares independent selected-stream, decoded content and worker-lifecycle assertions with later native bindings.</summary>
/// <remarks>2026-12-12: Task 4 F03 and FFmpeg F04 address FR-MEDIAWORKFLOW-001#ac-convert-extract and TR-MEDIAWORKFLOW-ARCH-001#ac-contract.</remarks>
internal static class NativeFfmpegWorkerEvidence
{
    private static readonly int[] FixtureFrequencies = [320, 440, 660, 735];
    private static readonly NativeEncodeIdentityFixture DefaultIdentity =
        new(Full, ForceEncode(English), MovieSource, English, Commentary, 440, 735);

    internal static NativeMediaInputMap ToInputMap(NativeMediaSource source, NativeMediaStream stream) =>
        new(source.Path, source.FileDigest, stream.Index, stream.PayloadDigest);

    internal static int ExpectedFixtureTone(NativeMediaStream stream)
    {
        if (stream == Wave) return 320;
        if (stream == English) return 440;
        if (stream == French) return 660;
        if (stream == Commentary) return 735;
        throw new ArgumentException("The fixture has no independently specified signal for this stream.", nameof(stream));
    }

    internal static bool MatchesDecodedSignal(NativeDecodedAudio? audio, int expectedTone)
    {
        if (audio is null || audio.SampleRate < 16000 || audio.Samples.Length < audio.SampleRate / 20)
            return false;
        var selected = MeasureTone(audio, expectedTone);
        var strongestOther = FixtureFrequencies.Where(tone => tone != expectedTone).Max(tone => MeasureTone(audio, tone));
        return selected >= 0.000001 && selected >= strongestOther * 16;
    }

    private static double MeasureTone(NativeDecodedAudio audio, int tone)
    {
        var sine = 0d;
        var cosine = 0d;
        var step = 2 * Math.PI * tone / audio.SampleRate;
        for (var index = 0; index < audio.Samples.Length; index++)
        {
            var weight = 0.5 - 0.5 * Math.Cos(2 * Math.PI * index / (audio.Samples.Length - 1));
            var sample = weight * audio.Samples[index];
            sine += sample * Math.Sin(step * index);
            cosine += sample * Math.Cos(step * index);
        }
        return (sine * sine + cosine * cosine) / ((double)audio.Samples.Length * audio.Samples.Length);
    }

    internal static async Task EncodedExtractionRejectsCompatibleWrongStreamAfterReview(INativeFfmpegWorkflowScenario owner, bool wrongMapping,
        NativeEncodeIdentityFixture? identity = null)
    {
        identity ??= DefaultIdentity;
        await owner.SelectRuntimeAsync(identity.Runtime.Executable);
        var draft = identity.Draft;
        var catalog = await owner.ReadCatalogAsync();
        var review = await owner.ReviewAsync(draft);
        Assert.Equal(NativeMediaIssue.None, review.Issue);
        Assert.Equal(identity.Selected, review.Stream);
        Assert.True(review.CanCopy);

        var result = await owner.RunAsync(review.Id);
        var observed = Assert.Single(owner.Calls, call => call.Activity == NativeMediaActivity.Encode);
        var staged = Assert.Single(owner.Calls, call => call.Activity == NativeMediaActivity.VerifyStagedOutput);
        Assert.Equal(ToInputMap(identity.Source, wrongMapping ? identity.Decoy : identity.Selected), observed.InputMap);
        var decoded = await owner.ReadDecodedAudioAsync(staged.Path);
        Assert.True(MatchesDecodedSignal(decoded, wrongMapping ? identity.SelectedTone : identity.DecoyTone),
            "the independent staged decoder observes the intended fault without trusting the worker's stream or tags");
        Assert.True(result.Issue == NativeMediaIssue.OutputUnverified, wrongMapping
            ? "a substituted worker input map must block publication"
            : "wrong decoded audio after a correct input map must block publication");
        Assert.Null(result.Output);
        Assert.False(result.CanContinueToImport);
        await VerifyNoPublishedEffects(owner, draft, identity.Source, catalog, shouldStart: true);
        Assert.Null((await owner.OpenImportReviewAsync(review.Id)).ReviewId);
        Assert.DoesNotContain(owner.Calls, call => call.Activity is NativeMediaActivity.ReviewImport or NativeMediaActivity.CommitImport);
    }

    internal static NativeMediaDraft ForceEncode(NativeMediaStream stream) => VideoDraft() with
    {
        Stream = stream.Index, Encoding = NativeMediaEncoding.Encode, Encoder = "aac", Quality = "bitrate-kbps", QualityValue = 192
    };

    internal static async Task MediaWorkerReportsProgressAndDisposesPorts(INativeFfmpegWorkflowScenario owner, NativeMediaWorkerEvent terminal,
        NativeEncodeIdentityFixture? identity = null)
    {
        identity ??= DefaultIdentity;
        await owner.SelectRuntimeAsync(identity.Runtime.Executable);
        var draft = identity.Draft;
        var originalCatalog = await owner.ReadCatalogAsync();
        var review = await owner.ReviewAsync(draft);
        Assert.Equal(NativeMediaIssue.None, review.Issue);
        Assert.Equal(identity.Selected, review.Stream);
        Assert.Empty(owner.WorkerObservations);

        var result = await owner.RunAsync(review.Id);
        VerifyWorkerTimeline(owner.WorkerObservations, review.Id, terminal);
        Assert.Equal(terminal switch
        {
            NativeMediaWorkerEvent.Completed => NativeMediaIssue.None,
            NativeMediaWorkerEvent.Failed => NativeMediaIssue.WorkerFailed,
            NativeMediaWorkerEvent.Interrupted => NativeMediaIssue.WorkerInterrupted,
            _ => throw new ArgumentOutOfRangeException(nameof(terminal))
        }, result.Issue);
        if (terminal == NativeMediaWorkerEvent.Completed)
        {
            Assert.NotNull(result.Output);
            Assert.True(result.CanContinueToImport);
            Assert.Equal(result.Output, await owner.FindPublishedAsync(draft.Destination));
            VerifySource(identity.Source, await owner.ReadSourceAsync(draft.Source));
            VerifyCatalog(originalCatalog, await owner.ReadCatalogAsync());
            Assert.DoesNotContain(owner.Calls, call => call.Activity is NativeMediaActivity.ReviewImport or NativeMediaActivity.CommitImport);
        }
        else
        {
            Assert.Null(result.Output);
            Assert.False(result.CanContinueToImport);
            Assert.False(string.IsNullOrWhiteSpace(result.Recovery));
            Assert.DoesNotContain(owner.Calls, call => call.Activity == NativeMediaActivity.VerifyStagedOutput);
            await VerifyNoPublishedEffects(owner, draft, identity.Source, originalCatalog, shouldStart: true);
            Assert.Null((await owner.OpenImportReviewAsync(review.Id)).ReviewId);
        }
    }

    private static void VerifyWorkerTimeline(ImmutableArray<NativeMediaWorkerObservation> timeline, Guid review, NativeMediaWorkerEvent terminal)
    {
        Assert.NotEmpty(timeline);
        Assert.All(timeline, item => Assert.Equal(review, item.ReviewId));
        Assert.Equal(NativeMediaWorkerEvent.Opened, timeline[0].Event);
        Assert.Single(timeline, item => item.Event == NativeMediaWorkerEvent.Opened);
        var completed = Assert.Single(timeline, item => item.Event is NativeMediaWorkerEvent.Completed or NativeMediaWorkerEvent.Failed or NativeMediaWorkerEvent.Interrupted);
        Assert.Equal(terminal, completed.Event);
        var terminalIndex = timeline.IndexOf(completed);
        Assert.True(timeline.Skip(terminalIndex + 1).All(item => item.Event != NativeMediaWorkerEvent.Progress),
            "the worker must not publish progress after termination");
        var progress = timeline.Where(item => item.Event == NativeMediaWorkerEvent.Progress).Select(item => item.Percent).ToArray();
        Assert.True(progress.Length >= 2 && progress[0] == 0 && progress.Any(value => value is > 0 and < 100),
            "the worker reports initial and intermediate progress before termination");
        Assert.True(progress.All(value => value is >= 0 and <= 100) &&
            progress.Zip(progress.Skip(1), (previous, next) => next > previous).All(increases => increases),
            "worker progress is strictly ordered");
        Assert.Equal(terminal == NativeMediaWorkerEvent.Completed, progress[^1] == 100);
        Assert.True(timeline.Count(item => item.Event == NativeMediaWorkerEvent.Disposed) == 1 &&
            timeline[^1].Event == NativeMediaWorkerEvent.Disposed && timeline.Length - 1 > terminalIndex,
            "the worker port is disposed exactly once after termination");
    }
}
