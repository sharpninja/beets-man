using System.Collections.Immutable;
using static BeetsMan.Testing.NativeFfmpegWorkflowScenario;
using static BeetsMan.Testing.NativeFfmpegWorkerEvidence;

namespace BeetsMan.Testing;

internal enum NativeMediaMockDefect
{
    None, IgnoresRuntimeCapabilities, RunsRejectedSettings, AcceptsChangedExecutable, SwitchesStream,
    TurnsDefaultImportOff, RewritesSource, PublishesBeforeVerification, TrustsEncoderExitCode, ImportsWhenDisabled, ImportsBeforeReview,
    PublishesSubstitutedArtifact, IgnoresWorkerInputMap, IgnoresEncodedStreamIdentity, DropsWorkerProgress,
    ReordersWorkerProgress, EmitsProgressAfterTerminal, LeavesWorkerUndisposed
}

/// <summary>Models independently observed executable capability, source, staged output and native import owners.</summary>
/// <remarks>2026-12-12: Faults represent either faulty encoded output or a workflow that ignores its observed owners.</remarks>
internal sealed class NativeFfmpegWorkflowMockOwner(NativeMediaMockDefect defect = NativeMediaMockDefect.None,
    MockStagedMediaFault stagedFault = MockStagedMediaFault.None) : INativeFfmpegWorkflowScenario
{
    private readonly Dictionary<Guid, NativeMediaReview> reviews = [];
    private readonly Dictionary<Guid, NativeMediaOutput> eligibleImports = [];
    private readonly Dictionary<Guid, NativeMediaOutput> importReviews = [];
    private readonly Dictionary<string, NativeMediaOutput> published = new(StringComparer.Ordinal);
    private readonly Dictionary<string, NativeMediaSource> sources = new(StringComparer.Ordinal)
    {
        [AudioSource] = WaveSource,
        [VideoSource] = MovieSource
    };
    private readonly List<NativeMediaCall> traffic = [];
    private readonly List<NativeMediaWorkerObservation> workerTraffic = [];
    private readonly Dictionary<string, NativeDecodedAudio> decoded = new(StringComparer.Ordinal);
    private NativeMediaCatalog catalog = new(17,
    [
        new("Library/Unrelated song.flac", "flac", Wave with { Codec = "flac" },
            new("Unrelated song", "Juniper Line", "Winter Signals", "Juniper Line", 3), Hash("previously-imported-audio"), [])
    ]);
    private string executable = PrimaryTool;
    private NativeMediaTool primary = Full;

    public ImmutableArray<NativeMediaCall> Calls => [.. traffic];
    public ImmutableArray<NativeMediaWorkerObservation> WorkerObservations => [.. workerTraffic];

    public Task SelectRuntimeAsync(string selectedExecutable)
    {
        executable = selectedExecutable;
        return Task.CompletedTask;
    }

    public Task<NativeMediaCapabilities?> InspectAsync()
    {
        var capabilities = executable switch
        {
            PrimaryTool when primary == Replaced => new NativeMediaCapabilities(primary, [Aac], [CopyAac]),
            PrimaryTool => new NativeMediaCapabilities(primary, [Flac, Aac], [CopyAac]),
            LimitedTool when defect == NativeMediaMockDefect.IgnoresRuntimeCapabilities => new NativeMediaCapabilities(Limited, [Flac, Aac], [CopyAac]),
            LimitedTool => new NativeMediaCapabilities(Limited, [LimitedAac], [CopyAac]),
            _ => null
        };
        traffic.Add(new(NativeMediaActivity.InspectRuntime, executable, capabilities?.Tool));
        return Task.FromResult(capabilities);
    }

    public Task ReplaceRuntimeAsync()
    {
        primary = Replaced;
        return Task.CompletedTask;
    }

    public Task RemoveStreamAsync(string source, int stream)
    {
        var media = sources[source];
        sources[source] = media with
        {
            FileDigest = Hash(media.FileDigest + "-different-outside-source"),
            Streams = [.. media.Streams.Where(item => item.Index != stream)]
        };
        return Task.CompletedTask;
    }

    public async Task<NativeMediaReview> ReviewAsync(NativeMediaDraft draft)
    {
        var runtime = await InspectAsync();
        var source = await ReadSourceAsync(draft.Source);
        var stream = SelectAudio(source, defect == NativeMediaMockDefect.SwitchesStream ? CommentaryAudio : draft.Stream);
        var canCopy = stream is not null && runtime?.CopyRules.Any(rule =>
            Same(rule.Container, draft.Container) && Same(rule.Codec, stream.Codec)) is true;
        var import = draft.Mode == NativeMediaMode.VideoExtraction &&
            (draft.ImportToLibrary ?? defect != NativeMediaMockDefect.TurnsDefaultImportOff);
        var problem = DiagnoseDraft(draft, runtime, stream, canCopy);
        var review = new NativeMediaReview(Guid.NewGuid(), draft, runtime?.Tool, stream, canCopy, import, problem.Issue, problem.Recovery);
        reviews.Add(review.Id, review);
        return review;
    }

    public async Task<NativeMediaJobResult> RunAsync(Guid reviewId)
    {
        var review = reviews[reviewId];
        if (review.Issue != NativeMediaIssue.None)
        {
            if (defect == NativeMediaMockDefect.RunsRejectedSettings)
                traffic.Add(new(NativeMediaActivity.Encode, review.Draft.Source, review.Tool, review.Draft));
            return Rejected(review.Issue, review.Recovery);
        }

        var runtime = await InspectAsync();
        if (runtime?.Tool != review.Tool && defect != NativeMediaMockDefect.AcceptsChangedExecutable)
            return Rejected(NativeMediaIssue.RuntimeChanged, "Review the new FFmpeg executable and choose an available encoder.");

        var draft = review.Draft;
        var source = await ReadSourceAsync(draft.Source);
        var stream = SelectAudio(source, draft.Stream);
        if (stream is null || stream != review.Stream)
            return Rejected(NativeMediaIssue.StreamUnavailable, $"Review video audio streams. Selected stream {draft.Stream} is unavailable.");

        var stage = $"Staging/{review.Id:N}/{Path.GetFileName(draft.Destination)}";
        var workerInput = ToInputMap(source, stagedFault == MockStagedMediaFault.WrongInputMap ? Commentary : stream);
        NativeMediaOutput? produced;
        try { produced = RunWorker(source, stream, review, runtime?.Tool, workerInput, stage); }
        catch (InvalidDataException)
        {
            return Rejected(NativeMediaIssue.WorkerFailed, "Review the failed conversion and retry from the original source.");
        }
        catch (OperationCanceledException)
        {
            return Rejected(NativeMediaIssue.WorkerInterrupted, "Conversion was interrupted. Retry when the source is available.");
        }
        if (defect == NativeMediaMockDefect.RewritesSource)
            sources[draft.Source] = source with { FileDigest = Hash(source.FileDigest + "-rewritten") };

        if (defect == NativeMediaMockDefect.PublishesBeforeVerification && produced is not null)
            Publish(review, produced);
        if (defect != NativeMediaMockDefect.TrustsEncoderExitCode)
        {
            traffic.Add(new(NativeMediaActivity.VerifyStagedOutput, stage, runtime?.Tool, ArtifactDigest: produced?.FileDigest));
            if (!VerifyStaged(produced, source, stream, review, workerInput))
                return Rejected(NativeMediaIssue.OutputUnverified, "Inspect the unverified output and retry the reviewed job.");
        }

        var output = defect == NativeMediaMockDefect.PublishesBeforeVerification ? published[draft.Destination] : Publish(review, produced!);
        if (defect == NativeMediaMockDefect.ImportsBeforeReview)
            AddToCatalog(output);
        return new(NativeMediaIssue.None, output, review.ImportToLibrary, null);
    }

    public Task<NativeMediaHandoff> OpenImportReviewAsync(Guid mediaReviewId)
    {
        var review = reviews[mediaReviewId];
        if (!review.ImportToLibrary && defect != NativeMediaMockDefect.ImportsWhenDisabled)
            return Task.FromResult(new NativeMediaHandoff(NativeMediaIssue.ImportDisabled, null, null));
        var output = eligibleImports.GetValueOrDefault(mediaReviewId);
        if (output is null && defect == NativeMediaMockDefect.ImportsWhenDisabled)
            output = published.GetValueOrDefault(review.Draft.Destination);
        if (output is null)
            return Task.FromResult(new NativeMediaHandoff(NativeMediaIssue.OutputUnverified, null, null));

        var id = Guid.NewGuid();
        importReviews.Add(id, output);
        traffic.Add(new(NativeMediaActivity.ReviewImport, output.Path));
        return Task.FromResult(new NativeMediaHandoff(NativeMediaIssue.None, id, output));
    }

    public Task CommitImportAsync(Guid importReviewId)
    {
        if (!importReviews.Remove(importReviewId, out var output))
            throw new InvalidOperationException("The native import review has not been opened.");
        traffic.Add(new(NativeMediaActivity.CommitImport, output.Path));
        AddToCatalog(output);
        return Task.CompletedTask;
    }

    public Task<NativeMediaSource> ReadSourceAsync(string path)
    {
        traffic.Add(new(NativeMediaActivity.ReadSource, path));
        return Task.FromResult(sources[path]);
    }

    public Task<NativeMediaOutput?> FindPublishedAsync(string path) => Task.FromResult(published.GetValueOrDefault(path));
    public Task<NativeDecodedAudio?> ReadDecodedAudioAsync(string path) => Task.FromResult(decoded.GetValueOrDefault(path));
    public Task<NativeMediaCatalog> ReadCatalogAsync() => Task.FromResult(catalog);

    private static (NativeMediaIssue Issue, string? Recovery) DiagnoseDraft(NativeMediaDraft draft, NativeMediaCapabilities? runtime,
        NativeMediaStream? stream, bool canCopy)
    {
        if (runtime is null)
            return (NativeMediaIssue.MissingTool, $"Select a usable FFmpeg executable at a path other than {MissingTool}.");
        if (stream is null)
            return (NativeMediaIssue.StreamUnavailable, $"Select an available audio stream. Stream {draft.Stream} is unavailable.");
        if (draft.Encoding == NativeMediaEncoding.Copy)
            return canCopy ? (NativeMediaIssue.None, null) :
                (NativeMediaIssue.IncompatibleCopy, $"Copying {stream.Codec} into {draft.Container} is incompatible. Select the aac encoder.");
        if (!runtime.Formats.Any(format => Same(format.Encoder, draft.Encoder)))
            return (NativeMediaIssue.MissingEncoder, $"The {draft.Encoder} encoder is unavailable. Select an encoder exposed by {runtime.Tool.Version}.");
        var pair = runtime.Formats.SingleOrDefault(format => Same(format.Encoder, draft.Encoder) && Same(format.Container, draft.Container));
        if (pair is null)
            return (NativeMediaIssue.UnsupportedCombination, $"Select a container supported by the {draft.Encoder} encoder in this executable.");
        if (!Same(pair.Quality, draft.Quality) || draft.QualityValue is not { } value || value < pair.Minimum || value > pair.Maximum)
            return (NativeMediaIssue.UnsupportedQuality, $"Select {pair.Quality} between {pair.Minimum} and {pair.Maximum}.");
        return (NativeMediaIssue.None, null);
    }

    private NativeMediaOutput? RunWorker(NativeMediaSource source, NativeMediaStream selected, NativeMediaReview review,
        NativeMediaTool? runtime, NativeMediaInputMap actualInput, string path)
    {
        var worker = new ConversionWorkerPort(review.Id, workerTraffic);
        try
        {
            traffic.Add(new(NativeMediaActivity.Encode, actualInput.SourcePath, runtime, review.Draft, InputMap: actualInput));
            if (defect != NativeMediaMockDefect.DropsWorkerProgress)
            {
                worker.Report(0);
                worker.Report(35);
                if (defect == NativeMediaMockDefect.ReordersWorkerProgress)
                    worker.Report(20);
            }
            if (stagedFault == MockStagedMediaFault.WorkerFailed)
                throw new InvalidDataException("The fixture encoder failed after opening the input.");
            if (stagedFault == MockStagedMediaFault.WorkerInterrupted)
                throw new OperationCanceledException("The fixture input became unavailable while encoding.");
            var output = ProduceStaged(source, selected, review, path);
            if (defect != NativeMediaMockDefect.DropsWorkerProgress)
                worker.Report(100);
            worker.Terminate(NativeMediaWorkerEvent.Completed);
            return output;
        }
        catch (InvalidDataException)
        {
            worker.Terminate(NativeMediaWorkerEvent.Failed);
            throw;
        }
        catch (OperationCanceledException)
        {
            worker.Terminate(NativeMediaWorkerEvent.Interrupted);
            throw;
        }
        finally
        {
            if (defect == NativeMediaMockDefect.EmitsProgressAfterTerminal)
                worker.Report(99);
            if (defect != NativeMediaMockDefect.LeavesWorkerUndisposed)
                worker.Dispose();
        }
    }

    private NativeMediaOutput? ProduceStaged(NativeMediaSource source, NativeMediaStream selected, NativeMediaReview review, string path)
    {
        if (stagedFault == MockStagedMediaFault.Missing)
            return null;

        var draft = review.Draft;
        var audio = stagedFault == MockStagedMediaFault.WrongStream ? Commentary : selected;
        decoded.Add(path, ProduceDecodedSignal(audio, encoded: draft.Encoding == NativeMediaEncoding.Encode));
        if (draft.Encoding == NativeMediaEncoding.Encode)
            audio = audio with { Codec = draft.Encoder!, PayloadDigest = Hash(audio.PayloadDigest + draft.Encoder + draft.QualityValue) };
        if (stagedFault == MockStagedMediaFault.ChangedCopyPayload)
            audio = audio with { PayloadDigest = Hash(audio.PayloadDigest + "-recoded") };
        var tags = stagedFault == MockStagedMediaFault.LostTag ? source.Tags with { AlbumArtist = string.Empty } : source.Tags;
        var container = stagedFault == MockStagedMediaFault.WrongContainer ? "matroska" : draft.Container;
        var additional = stagedFault == MockStagedMediaFault.VideoRetained
            ? source.Streams.Where(item => item.Kind == NativeMediaKind.Video).ToImmutableArray() : [];
        return new(path, container, audio with { Index = 0 }, tags, Hash(container + audio.PayloadDigest + tags), additional);
    }

    private bool VerifyStaged(NativeMediaOutput? output, NativeMediaSource source, NativeMediaStream stream, NativeMediaReview review, NativeMediaInputMap observedInput)
    {
        if (output is null || !output.AdditionalStreams.IsEmpty || !Same(output.Container, review.Draft.Container) || output.Tags != source.Tags ||
            output.Audio.Kind != NativeMediaKind.Audio || output.Audio.Channels != stream.Channels || !Same(output.Audio.Language, stream.Language))
            return false;
        var copied = review.Draft.Encoding == NativeMediaEncoding.Copy;
        if (observedInput != ToInputMap(source, stream) && defect != NativeMediaMockDefect.IgnoresWorkerInputMap)
            return false;
        return copied ? Same(output.Audio.Codec, stream.Codec) && Same(output.Audio.PayloadDigest, stream.PayloadDigest) :
            Same(output.Audio.Codec, review.Draft.Encoder) && (defect == NativeMediaMockDefect.IgnoresEncodedStreamIdentity ||
                MatchesDecodedSignal(decoded.GetValueOrDefault(output.Path), ExpectedFixtureTone(stream)));
    }

    private NativeMediaOutput Publish(NativeMediaReview review, NativeMediaOutput staged)
    {
        var output = staged with { Path = review.Draft.Destination };
        if (defect == NativeMediaMockDefect.PublishesSubstitutedArtifact)
            output = output with { FileDigest = Hash(output.FileDigest + "-substituted") };
        published.Add(output.Path, output);
        decoded.Add(output.Path, decoded[staged.Path]);
        traffic.Add(new(NativeMediaActivity.Publish, output.Path, ArtifactDigest: output.FileDigest));
        if (review.ImportToLibrary)
            eligibleImports.Add(review.Id, output);
        return output;
    }

    private void AddToCatalog(NativeMediaOutput output) => catalog = new(catalog.Version + 1, catalog.Contents.Add(output));

    private static NativeMediaStream? SelectAudio(NativeMediaSource source, int index) =>
        source.Streams.SingleOrDefault(stream => stream.Index == index && stream.Kind == NativeMediaKind.Audio);

    private static bool Same(string? first, string? second) => string.Equals(first, second, StringComparison.Ordinal);

    private static NativeMediaJobResult Rejected(NativeMediaIssue issue, string? recovery) => new(issue, null, false, recovery);

    private static NativeDecodedAudio ProduceDecodedSignal(NativeMediaStream input, bool encoded)
    {
        const int rate = 48000;
        var tone = ExpectedFixtureTone(input);
        var samples = Enumerable.Range(0, 4800).Select(index =>
        {
            var time = (double)index / rate;
            var carrier = Math.Sin(2 * Math.PI * tone * time + (encoded ? 0.43 : 0));
            var perturbation = encoded ? 0.007 * Math.Sin(2 * Math.PI * 107 * time) : 0;
            return (encoded ? 0.19 : 0.25) * carrier + perturbation;
        });
        return new(rate, [.. samples]);
    }

    private sealed class ConversionWorkerPort : IDisposable
    {
        private readonly Guid review;
        private readonly List<NativeMediaWorkerObservation> observations;

        internal ConversionWorkerPort(Guid review, List<NativeMediaWorkerObservation> observations)
        {
            this.review = review;
            this.observations = observations;
            observations.Add(new(review, NativeMediaWorkerEvent.Opened));
        }

        internal void Report(int percent) => observations.Add(new(review, NativeMediaWorkerEvent.Progress, percent));
        internal void Terminate(NativeMediaWorkerEvent status) => observations.Add(new(review, status));
        public void Dispose() => observations.Add(new(review, NativeMediaWorkerEvent.Disposed));
    }
}
