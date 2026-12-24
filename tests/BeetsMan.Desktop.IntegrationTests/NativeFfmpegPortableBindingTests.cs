using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaJobs;
using Xunit;
using static BeetsMan.Testing.NativeFfmpegPortableBinding;
using static BeetsMan.Testing.NativeFfmpegWorkflowScenario;
using static BeetsMan.Testing.NativeFfmpegWorkerEvidence;

namespace BeetsMan.Testing;

/// <summary>Binds approved FFmpeg media cases to real desktop CQRS, LiteDB and private or published files.</summary>
/// <remarks>FR-MEDIAWORKFLOW-001#ac-runtime-capabilities and ac-convert-extract, TR-MEDIAWORKFLOW-ARCH-001#ac-contract, TEST-MEDIAWORKFLOW-001#ac-mock-then-bind.</remarks>
public sealed class NativeFfmpegPortableBindingTests
{
    [Fact]
    public async Task MediaCapabilitiesFollowInspectedRuntime()
    {
        using var owner = new NativeFfmpegPortableBinding();
        await NativeFfmpegWorkflowScenario.MediaCapabilitiesFollowInspectedRuntime(owner);
    }

    [Theory]
    [InlineData("missing executable", "ffmpeg-unavailable")]
    [InlineData("missing encoder", "media-encoder-unavailable")]
    [InlineData("wrong format", "media-encoding-combination-unavailable")]
    [InlineData("invalid compression", "media-quality-unsupported")]
    [InlineData("quality kind mismatch", "media-quality-unsupported")]
    [InlineData("restricted runtime range", "media-quality-unsupported")]
    [InlineData("graphics stream", "media-audio-stream-unavailable")]
    [InlineData("missing stream", "media-audio-stream-unavailable")]
    public async Task MediaCapabilitiesRejectInvalidSettings(string scenario, string diagnostic)
    {
        using var owner = new NativeFfmpegPortableBinding();
        var (tool, draft) = NativeFfmpegCaseInputs.RejectedCase(scenario);
        await owner.SelectRuntimeAsync(tool);
        var catalog = await owner.ReadCatalogAsync();
        var before = await owner.ReadSourceAsync(draft.Source);

        var result = await owner.ReviewProductAsync(draft);

        var code = scenario == "missing executable"
            ? Assert.IsType<Outcome<MediaJob>.DependencyFailure>(result).Code
            : Assert.Single(Assert.IsType<Outcome<MediaJob>.Invalid>(result).Issues).Code;
        Assert.Equal(diagnostic, code);
        Assert.Empty(Require(await owner.QueryJobsAsync()));
        await VerifyNoPublishedEffects(owner, draft, before, catalog, shouldStart: false);
    }

    [Fact]
    public async Task ReplacedExecutableInvalidatesReviewedSettings()
    {
        using var owner = new NativeFfmpegPortableBinding();
        await owner.SelectRuntimeAsync(PrimaryTool);
        var draft = AudioDraft();
        var catalog = await owner.ReadCatalogAsync();
        var review = Require(await owner.ReviewProductAsync(draft));
        await owner.ReplaceRuntimeAsync();

        var result = Require(await owner.RunProductAsync(review.JobId, review.Revision));

        Assert.Equal(MediaJobState.Interrupted, result.State);
        Assert.Equal("media-runtime-changed", result.Diagnostic);
        Assert.Contains(owner.Calls, call => call.Activity == NativeMediaActivity.InspectRuntime && call.Tool == Replaced);
        Assert.Empty(result.Published);
        await VerifyNoPublishedEffects(owner, draft, WaveSource, catalog, shouldStart: false);
    }

    [Fact]
    public async Task VanishedVideoStreamStopsReviewedJob()
    {
        using var owner = new NativeFfmpegPortableBinding();
        await owner.SelectRuntimeAsync(PrimaryTool);
        var draft = VideoDraft();
        var catalog = await owner.ReadCatalogAsync();
        var review = Require(await owner.ReviewProductAsync(draft));
        Assert.Equal(EnglishAudio, review.Conversion!.SelectedStream.Index);
        await owner.RemoveStreamAsync(VideoSource, EnglishAudio);
        var external = await owner.ReadSourceAsync(VideoSource);
        Assert.DoesNotContain(external.Streams, stream => stream.Index == EnglishAudio);
        Assert.Contains(French, external.Streams);
        Assert.Contains(Commentary, external.Streams);

        var result = Require(await owner.RunProductAsync(review.JobId, review.Revision));

        Assert.Equal(MediaJobState.Interrupted, result.State);
        Assert.Equal("media-source-changed", result.Diagnostic);
        await VerifyNoPublishedEffects(owner, draft, external, catalog, shouldStart: false);
    }

    [Theory]
    [InlineData("audio flac")]
    [InlineData("audio on limited runtime")]
    [InlineData("video default import")]
    [InlineData("video file only")]
    public async Task TranscodeAndExtractPreservingSourceAndTags(string workflow)
    {
        using var owner = new NativeFfmpegPortableBinding();
        var evidence = workflow switch
        {
            "audio flac" => await VerifyConvertedOutputAsync(owner, AudioDraft(), WaveSource, Wave, false, false),
            "audio on limited runtime" => await VerifyConvertedOutputAsync(owner, NativeFfmpegCaseInputs.AlternateAudioDraft(),
                WaveSource, Wave, false, false, Limited),
            "video default import" => await VerifyConvertedOutputAsync(owner, VideoDraft(), MovieSource, English, true, true),
            "video file only" => await VerifyConvertedOutputAsync(owner, VideoDraft(import: false), MovieSource, English, true, false),
            _ => throw new ArgumentOutOfRangeException(nameof(workflow))
        };
        await CheckPreparedImportAsync(owner, evidence.Review.Id, evidence.Output, shouldImport: workflow == "video default import");
    }

    [Fact]
    public async Task IncompatibleCopyOffersExplicitFallback()
    {
        using var owner = new NativeFfmpegPortableBinding();
        await owner.SelectRuntimeAsync(PrimaryTool);
        var copy = VideoDraft(import: false) with { Stream = FrenchAudio };
        var catalog = await owner.ReadCatalogAsync();

        var result = await owner.ReviewProductAsync(copy);

        Assert.Equal("media-stream-copy-incompatible", Assert.Single(Assert.IsType<Outcome<MediaJob>.Invalid>(result).Issues).Code);
        await VerifyNoPublishedEffects(owner, copy, MovieSource, catalog, shouldStart: false);
        var encode = copy with { Encoding = NativeMediaEncoding.Encode, Encoder = "aac", Quality = "bitrate-kbps", QualityValue = 192 };
        var converted = await VerifyConvertedOutputAsync(owner, encode, MovieSource, French, canCopy: false, shouldImport: false);
        await CheckPreparedImportAsync(owner, converted.Review.Id, converted.Output, shouldImport: false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EncodedExtractionPreservesExactReviewedSignal(bool commentary)
    {
        using var owner = new NativeFfmpegPortableBinding();
        var selected = commentary ? Commentary : English;
        var converted = await VerifyConvertedOutputAsync(owner, ForceEncode(selected), MovieSource, selected, canCopy: true, shouldImport: true);
        await CheckPreparedImportAsync(owner, converted.Review.Id, converted.Output, shouldImport: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EncodedExtractionRejectsCompatibleWrongStreamAfterReview(bool wrongMapping)
    {
        using var owner = new NativeFfmpegPortableBinding(wrongMapping ? MockStagedMediaFault.WrongInputMap : MockStagedMediaFault.WrongStream);
        await owner.SelectRuntimeAsync(PrimaryTool);
        var draft = ForceEncode(English);
        var catalog = await owner.ReadCatalogAsync();
        var review = await owner.ReviewAsync(draft);

        var failed = await owner.RunAsync(review.Id);

        Assert.Equal(NativeMediaIssue.OutputUnverified, failed.Issue);
        Assert.Equal(wrongMapping ? "media-worker-stream-mismatch" : "media-staged-audio-does-not-match-review", failed.Recovery);
        var executed = Assert.Single(owner.Calls, call => call.Activity == NativeMediaActivity.Encode);
        Assert.Equal(wrongMapping ? CommentaryAudio : EnglishAudio, executed.InputMap!.StreamIndex);
        Assert.Equal(MovieSource.FileDigest, executed.InputMap.SourceFileDigest);
        var stage = Assert.IsType<string>(owner.WrittenStagePath);
        var observed = await owner.ReadDecodedAudioAsync(stage);
        Assert.True(MatchesDecodedSignal(observed, wrongMapping ? 440 : 735));
        Assert.False(MatchesDecodedSignal(observed, wrongMapping ? 735 : 440));
        if (wrongMapping)
            Assert.DoesNotContain(owner.Calls, call => call.Activity == NativeMediaActivity.VerifyStagedOutput);
        else
            Assert.Equal(stage, Assert.Single(owner.Calls, call => call.Activity == NativeMediaActivity.VerifyStagedOutput).Path);
        await VerifyNoPublishedEffects(owner, draft, MovieSource, catalog, shouldStart: true);
        Assert.Null((await owner.OpenImportReviewAsync(review.Id)).ReviewId);
    }

    [Theory]
    [InlineData(nameof(NativeMediaWorkerEvent.Completed))]
    [InlineData(nameof(NativeMediaWorkerEvent.Failed))]
    [InlineData(nameof(NativeMediaWorkerEvent.Interrupted))]
    public async Task MediaWorkerReportsProgressAndDisposesPorts(string terminal)
    {
        var state = Enum.Parse<NativeMediaWorkerEvent>(terminal);
        var fault = state switch
        {
            NativeMediaWorkerEvent.Completed => MockStagedMediaFault.None,
            NativeMediaWorkerEvent.Failed => MockStagedMediaFault.WorkerFailed,
            NativeMediaWorkerEvent.Interrupted => MockStagedMediaFault.WorkerInterrupted,
            _ => throw new ArgumentOutOfRangeException(nameof(terminal))
        };
        using var owner = new NativeFfmpegPortableBinding(fault);

        await NativeFfmpegWorkerEvidence.MediaWorkerReportsProgressAndDisposesPorts(owner, state);

        var disposal = Assert.Single(owner.ProgressAtDisposal);
        Assert.Equal(Assert.Single(owner.WorkerObservations, item => item.Event == NativeMediaWorkerEvent.Disposed).ReviewId, disposal.JobId);
        Assert.Equal(state == NativeMediaWorkerEvent.Completed ? 1 : 0, disposal.VerifiedFiles);
        var saved = Assert.Single(owner.DurableTerminal);
        Assert.False(saved.HasOpenWorker);
        Assert.Equal(state == NativeMediaWorkerEvent.Completed ? MediaJobState.Published : MediaJobState.Interrupted, saved.State);
    }

    [Theory]
    [InlineData(nameof(MockStagedMediaFault.Missing), "media-staged-file-missing")]
    [InlineData(nameof(MockStagedMediaFault.WrongStream), "media-staged-audio-does-not-match-review")]
    [InlineData(nameof(MockStagedMediaFault.WrongContainer), "media-staged-output-does-not-match-review")]
    [InlineData(nameof(MockStagedMediaFault.LostTag), "media-staged-output-does-not-match-review")]
    [InlineData(nameof(MockStagedMediaFault.ChangedCopyPayload), "media-staged-audio-does-not-match-review")]
    [InlineData(nameof(MockStagedMediaFault.VideoRetained), "media-staged-output-does-not-match-review")]
    public async Task UnverifiedStagedMediaCannotPublishOrImport(string defect, string diagnostic)
    {
        using var owner = new NativeFfmpegPortableBinding(Enum.Parse<MockStagedMediaFault>(defect));
        await owner.SelectRuntimeAsync(PrimaryTool);
        var draft = VideoDraft();
        var catalog = await owner.ReadCatalogAsync();
        var review = await owner.ReviewAsync(draft);

        var failed = await owner.RunAsync(review.Id);

        Assert.Equal(NativeMediaIssue.OutputUnverified, failed.Issue);
        Assert.Equal(diagnostic, failed.Recovery);
        Assert.Null(failed.Output);
        Assert.False(failed.CanContinueToImport);
        Assert.Single(owner.Calls, call => call.Activity == NativeMediaActivity.VerifyStagedOutput);
        await VerifyNoPublishedEffects(owner, draft, MovieSource, catalog, shouldStart: true);
        Assert.Null((await owner.OpenImportReviewAsync(review.Id)).ReviewId);
    }

    [Theory]
    [InlineData(nameof(MockStagedMediaFault.WorkerFailed), "media-worker-failed")]
    [InlineData(nameof(MockStagedMediaFault.WorkerInterrupted), "media-worker-interrupted")]
    public async Task WorkerFailureOrInterruptionPersistsWithoutPublishing(string defect, string diagnostic)
    {
        using var owner = new NativeFfmpegPortableBinding(Enum.Parse<MockStagedMediaFault>(defect));
        await owner.SelectRuntimeAsync(PrimaryTool);
        var draft = ForceEncode(English);
        var catalog = await owner.ReadCatalogAsync();
        var review = Require(await owner.ReviewProductAsync(draft));
        var failed = Require(await owner.RunProductAsync(review.JobId, review.Revision));
        owner.Reopen();

        var reopened = Require(await owner.QueryJobAsync(review.JobId));
        Assert.Equal(MediaJobState.Interrupted, reopened.State);
        Assert.Equal(diagnostic, reopened.Diagnostic);
        Assert.Equal(failed.Revision, reopened.Revision);
        Assert.Empty(reopened.Published);
        await VerifyNoPublishedEffects(owner, draft, MovieSource, catalog, shouldStart: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReopensUnacknowledgedOrCollidedPublicationWithoutReencoding(bool collision)
    {
        using var owner = new NativeFfmpegPortableBinding();
        await owner.SelectRuntimeAsync(PrimaryTool);
        var draft = AudioDraft();
        var review = Require(await owner.ReviewProductAsync(draft));
        var output = owner.FullPath(draft.Destination);
        if (collision)
            owner.AfterSave = checkpoint =>
            {
                if (checkpoint.PendingPublication is not null && !File.Exists(output))
                    File.WriteAllText(output, "independently occupied destination");
            };
        else
            owner.BeforeSave = checkpoint => checkpoint.Published.Length != 0 && checkpoint.PendingPublication is null
                ? new Outcome<bool>.DependencyFailure("fixture-acknowledgement-cut", true) : null;

        _ = await owner.RunProductAsync(review.JobId, review.Revision);
        owner.AfterSave = null;
        owner.Reopen();

        var retained = Require(await owner.QueryJobAsync(review.JobId));
        var pending = Assert.IsType<PendingMediaPublication>(retained.PendingPublication);
        Assert.Empty(retained.Published);
        Assert.Equal(review.JobId, retained.JobId);
        Assert.Equal(output, pending.Output.Path);
        if (collision)
        {
            Assert.Equal("media-publication-collision", retained.Diagnostic);
            Assert.Equal("independently occupied destination", File.ReadAllText(output));
            Assert.Equal(pending.Output.Sha256, NativeFfmpegPortableWorker.ReadSha256(pending.StagedPath));
            File.Delete(output);
        }
        else
        {
            Assert.False(File.Exists(pending.StagedPath));
            Assert.Equal(pending.Output.Sha256, NativeFfmpegPortableWorker.ReadSha256(output));
        }

        var resumed = Require(await owner.RunProductAsync(review.JobId, retained.Revision));
        Assert.Equal(MediaJobState.Published, resumed.State);
        Assert.Null(resumed.PendingPublication);
        var published = Assert.Single(resumed.Published);
        Assert.Equal(pending.Output.Sha256, published.Sha256);
        Assert.Equal(published.Sha256, NativeFfmpegPortableWorker.ReadSha256(output));
        Assert.Single(owner.Calls, call => call.Activity == NativeMediaActivity.Encode);
        var oldRevision = Assert.IsType<Outcome<MediaJob>.Conflict>(await owner.RunProductAsync(review.JobId, retained.Revision));
        Assert.Equal("media-job-revision-changed", oldRevision.Code);
        Assert.Equal(resumed.Revision, oldRevision.ActualRevision);
    }

    [Fact]
    public async Task ReplacedPublishedBytesCannotEnterRegularImport()
    {
        using var owner = new NativeFfmpegPortableBinding();
        var (review, output, _) = await VerifyConvertedOutputAsync(owner, VideoDraft(), MovieSource, English, true, true);
        var published = Require(await owner.QueryJobAsync(review.Id));
        File.AppendAllText(owner.FullPath(output.Path), "later substituted bytes");
        owner.Reopen();

        var refused = Assert.IsType<Outcome<MediaImportDraft>.Conflict>(
            await owner.PrepareProductImportAsync(review.Id, published.Revision));

        Assert.Equal("media-publication-changed", refused.Code);
        Assert.DoesNotContain(owner.Calls, call => call.Activity is NativeMediaActivity.ReviewImport or NativeMediaActivity.CommitImport);
        Assert.Equal(MovieSource.FileDigest, (await owner.ReadSourceAsync(MovieSource.Path)).FileDigest);
    }

    private static async Task CheckPreparedImportAsync(NativeFfmpegPortableBinding owner, Guid review, NativeMediaOutput output, bool shouldImport)
    {
        var job = Require(await owner.QueryJobAsync(review));
        var intake = await owner.PrepareProductImportAsync(review, job.Revision);
        if (!shouldImport)
        {
            Assert.Equal("media-import-unavailable", Assert.Single(Assert.IsType<Outcome<MediaImportDraft>.Invalid>(intake).Issues).Code);
            return;
        }

        var prepared = Require(intake);
        Assert.Equal((review, job.Revision, ImportTarget), (prepared.JobId, prepared.JobRevision, prepared.Target));
        var file = Assert.Single(prepared.Files);
        Assert.Equal(owner.FullPath(output.Path), file.Path);
        Assert.Equal(output.FileDigest, file.Sha256);
        Assert.Equal(output.FileDigest, NativeFfmpegPortableWorker.ReadSha256(file.Path));
        Assert.Equal((output.Tags.Artist, output.Tags.AlbumArtist, output.Tags.Track),
            (file.Tags.Artist, file.Tags.AlbumArtist, file.Tags.TrackNumber));
        Assert.DoesNotContain(owner.Calls, call => call.Activity == NativeMediaActivity.CommitImport);
    }
}
