using System.Collections.Immutable;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaJobs;
using BeetsMan.Desktop.Application.MetadataProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BeetsMan.Testing;

/// <summary>Runs the reviewed FFmpeg fixture inputs through desktop CQRS, the real journal, and actual files.</summary>
/// <remarks>TEST-MEDIAWORKFLOW-001#ac-mock-then-bind. The installed FFmpeg process and regular native importer have separate bindings.</remarks>
internal sealed class NativeFfmpegPortableBinding : INativeFfmpegWorkflowScenario, INativeFfmpegPrivateInput, IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("beetsman-ffmpeg-binding-");
    private readonly List<NativeMediaCall> calls = [];
    private readonly RequestContext context = new(Guid.NewGuid(), Guid.NewGuid());
    private readonly NativeFfmpegPortableWorker worker;
    private readonly string storage;
    private LiteDbDesktopPlaylistStore store;
    private IRequestDispatcher dispatcher;
    private bool reopen;
    private NativeMediaDraft? draft;

    internal NativeFfmpegPortableBinding(MockStagedMediaFault fault = MockStagedMediaFault.None)
    {
        storage = Path.Combine(root.FullName, "desktop.db");
        Directory.CreateDirectory(Path.Combine(root.FullName, "catalog-fixture"));
        worker = new(root.FullName, calls.Add, fault);
        worker.ReadProgress = async job => Require(await Query(new GetMediaJobProgress(job)));
        worker.Seed();
        store = LiteDbDesktopPlaylistStore.Open(storage, allowCreate: true);
        dispatcher = CreateRoutes();
    }

    internal static MediaImportTarget ImportTarget { get; } = new(
        Guid.Parse("8b147a3f-6dae-4d4a-a546-1a10ee58e2bf"), Guid.Parse("6a3c435f-f647-4b8b-bdaf-30f551eb4c1f"));

    internal Action<MediaJob>? AfterSave { get; set; }
    internal Func<MediaJob, Outcome<bool>?>? BeforeSave { get; set; }
    internal List<(MediaJobState State, bool HasOpenWorker)> DurableTerminal { get; } = [];
    internal string FullPath(string path) => Path.GetFullPath(path, root.FullName);
    public string PrivateSourceDirectory => Path.Combine(root.FullName, "media-jobs");
    public ImmutableArray<NativeMediaCall> Calls => [.. calls];
    public ImmutableArray<NativeMediaWorkerObservation> WorkerObservations => [.. worker.Lifecycle];
    internal IReadOnlyList<MediaJobProgress> ProgressAtDisposal => worker.ProgressAtDisposal;
    internal string? WrittenStagePath => worker.WrittenStagePath;

    public Task SelectRuntimeAsync(string executable)
    {
        worker.Select(executable);
        return Task.CompletedTask;
    }

    public async Task<NativeMediaCapabilities?> InspectAsync()
    {
        var outcome = await Query(new GetMediaRuntime());
        if (outcome is not Outcome<MediaRuntime>.Success current)
            return null;
        var runtime = current.Value;
        return new(worker.ToFixtureTool(runtime),
            [.. runtime.Encodings.Select(encoding => new NativeMediaFormat(encoding.Container, encoding.Encoder, encoding.Codec,
                encoding.Quality!, encoding.Minimum!.Value, encoding.Maximum!.Value))],
            [.. runtime.CopyRules.Select(copy => new NativeMediaCopyRule(copy.Container, copy.Codec))]);
    }

    public Task ReplaceRuntimeAsync()
    {
        worker.ReplaceSelectedTool();
        return Task.CompletedTask;
    }

    public Task RemoveStreamAsync(string source, int stream)
    {
        worker.RemoveStream(FullPath(source), stream);
        return Task.CompletedTask;
    }

    internal Task<Outcome<MediaJob>> ReviewProductAsync(NativeMediaDraft scenario, Guid? operation = null)
    {
        draft = scenario;
        return Send(new ReviewMediaConversion(scenario.Mode == NativeMediaMode.AudioTranscode
                ? MediaConversionMode.AudioTranscode : MediaConversionMode.VideoAudioExtraction,
            FullPath(scenario.Source), scenario.Stream, FullPath(scenario.Destination),
            new(scenario.Container, scenario.Encoding == NativeMediaEncoding.Copy, scenario.Encoder, scenario.Quality, scenario.QualityValue),
            ImportTarget, scenario.ImportToLibrary), operation);
    }

    public async Task<NativeMediaReview> ReviewAsync(NativeMediaDraft scenario)
    {
        var reviewed = Require(await ReviewProductAsync(scenario));
        var converted = reviewed.Conversion!;
        var source = await ReadSourceAsync(scenario.Source);
        var selected = source.Streams.Single(stream => stream.Index == converted.SelectedStream.Index);
        Assert.Equal(converted.Source.Sha256, source.FileDigest);
        Assert.Equal(converted.SelectedStream.Codec, selected.Codec);
        var canCopy = reviewed.Runtime.CopyRules.Any(rule => rule.Container == reviewed.Encoding.Container
            && rule.Codec == converted.SelectedStream.Codec);
        return new(reviewed.JobId, ObserveDraft(reviewed, scenario.ImportToLibrary), worker.ToFixtureTool(reviewed.Runtime), selected, canCopy,
            reviewed.ImportTarget is not null, NativeMediaIssue.None, null);
    }

    internal async Task<Outcome<MediaJob>> RunProductAsync(Guid job, long revision)
    {
        if (await QueryJobAsync(job) is Outcome<MediaJob>.Success observed)
            worker.ActiveDraft = ObserveDraft(observed.Value, RequireDraft().ImportToLibrary);
        worker.ActiveJob = job;
        return await Send(new RunReviewedMediaJob(job, revision));
    }
    internal Task<Outcome<MediaJob>> QueryJobAsync(Guid job) => Query(new GetMediaJob(job));
    internal Task<Outcome<ImmutableArray<MediaJob>>> QueryJobsAsync() => Query(new GetMediaJobs());

    public async Task<NativeMediaJobResult> RunAsync(Guid reviewId)
    {
        var previous = Require(await QueryJobAsync(reviewId));
        var result = Require(await RunProductAsync(reviewId, previous.Revision));
        if (result.State != MediaJobState.Published)
            return new(result.Diagnostic switch
            {
                "media-runtime-changed" => NativeMediaIssue.RuntimeChanged,
                "media-source-changed" => NativeMediaIssue.StreamUnavailable,
                "media-worker-failed" => NativeMediaIssue.WorkerFailed,
                "media-worker-interrupted" => NativeMediaIssue.WorkerInterrupted,
                "media-worker-stream-mismatch" or "media-staged-file-missing" or "media-staged-output-does-not-match-review" or "media-staged-audio-does-not-match-review" =>
                    NativeMediaIssue.OutputUnverified,
                _ => throw new InvalidOperationException($"Unexpected product job outcome {result.State}/{result.Diagnostic}.")
            }, null, false, result.Diagnostic);

        var output = RequireDraft().Destination;
        var publication = Assert.Single(result.Published);
        var read = Assert.IsType<NativeMediaOutput>(await FindPublishedAsync(output));
        Assert.Equal(FullPath(output), publication.Path);
        Assert.Equal(read.FileDigest, publication.Sha256);
        if (previous.State != MediaJobState.Published)
            calls.Add(new(NativeMediaActivity.Publish, output, ArtifactDigest: read.FileDigest));
        return new(NativeMediaIssue.None, read, result.ImportTarget is not null, null);
    }

    internal Task<Outcome<MediaImportDraft>> PrepareProductImportAsync(Guid job, long revision) =>
        Send(new PrepareMediaJobImport(job, revision));

    public async Task<NativeMediaHandoff> OpenImportReviewAsync(Guid mediaReviewId)
    {
        var current = Require(await QueryJobAsync(mediaReviewId));
        var result = await PrepareProductImportAsync(mediaReviewId, current.Revision);
        if (result is not Outcome<MediaImportDraft>.Success prepared)
        {
            var code = Assert.Single(Assert.IsType<Outcome<MediaImportDraft>.Invalid>(result).Issues).Code;
            Assert.Equal("media-import-unavailable", code);
            return new(NativeMediaIssue.ImportDisabled, null, null);
        }

        var persisted = Assert.Single(prepared.Value.Files);
        var output = RequireDraft().Destination;
        var read = Assert.IsType<NativeMediaOutput>(await FindPublishedAsync(output));
        Assert.Equal(persisted.Path, FullPath(output));
        Assert.Equal(persisted.Sha256, read.FileDigest);
        calls.Add(new(NativeMediaActivity.ReviewImport, output));
        return new(NativeMediaIssue.None, prepared.Value.JobId, read);
    }

    public Task CommitImportAsync(Guid importReviewId) =>
        throw new NotSupportedException("The portable media coordinator exposes the verified import draft. Acceptance into native beets is a separate binding.");

    public Task<NativeMediaSource> ReadSourceAsync(string path) => Task.FromResult(worker.ObserveSource(path));
    public Task<NativeMediaOutput?> FindPublishedAsync(string path) => Task.FromResult(worker.ObserveOutput(path));
    public Task<NativeDecodedAudio?> ReadDecodedAudioAsync(string path) => Task.FromResult(worker.ObserveDecoded(path));

    public Task<NativeMediaCatalog> ReadCatalogAsync()
    {
        // Read the actual fixture boundary independently. This adapter never owns the native import operation.
        var admitted = Directory.GetFiles(Path.Combine(root.FullName, "catalog-fixture"));
        return Task.FromResult(new NativeMediaCatalog(admitted.Length,
            [.. admitted.Select(path => worker.ObserveOutput(path) ?? throw new FileNotFoundException("Catalog fixture disappeared.", path))]));
    }

    internal void Reopen()
    {
        store.Dispose();
        store = LiteDbDesktopPlaylistStore.Open(storage, allowCreate: false);
        reopen = true;
        dispatcher = CreateRoutes();
    }

    internal static T Require<T>(Outcome<T> outcome) => Assert.IsType<Outcome<T>.Success>(outcome).Value;

    public void Dispose()
    {
        store.Dispose();
        root.Delete(recursive: true);
    }

    private IRequestDispatcher CreateRoutes()
    {
        var routes = new RequestDispatcher.Builder();
        var media = new MediaJobCoordinator(new UnusedDisc(), worker, new ObservedRepository(store, this),
            new UnusedMetadata(), root.FullName, NullLogger.Instance);
        media.Register(routes);
        return routes.Build();
    }

    private Task<Outcome<T>> Query<T>(IQuery<T> query) =>
        dispatcher.QueryAsync(query, context, TestContext.Current.CancellationToken);

    private Task<Outcome<T>> Send<T>(ICommand<T> command, Guid? operation = null) =>
        dispatcher.SendAsync(command, new(context, operation ?? Guid.NewGuid()), TestContext.Current.CancellationToken);

    private NativeMediaDraft RequireDraft() => draft ?? throw new InvalidOperationException("The scenario has no reviewed conversion.");

    private NativeMediaDraft ObserveDraft(MediaJob job, bool? suppliedImportChoice)
    {
        var conversion = Assert.IsType<ReviewedMediaConversion>(job.Conversion);
        var encoding = job.Encoding;
        // The command value remains fixture input. The effective import choice is observed from the durable target.
        return new(conversion.Mode == MediaConversionMode.AudioTranscode ? NativeMediaMode.AudioTranscode : NativeMediaMode.VideoExtraction,
            LogicalPath(conversion.Source.FullPath), conversion.SelectedStream.Index, LogicalPath(conversion.DestinationPath), encoding.Container,
            encoding.CopyStream ? NativeMediaEncoding.Copy : NativeMediaEncoding.Encode, encoding.Encoder, encoding.Quality, encoding.QualityValue,
            suppliedImportChoice);
    }

    private string LogicalPath(string path) => Path.GetRelativePath(root.FullName, path).Replace(Path.DirectorySeparatorChar, '/');

    private sealed class ObservedRepository(IMediaJobRepository durable, NativeFfmpegPortableBinding binding) : IMediaJobRepository
    {
        public Task<Outcome<MediaJob?>> ReadAsync(Guid jobId, CancellationToken token) => durable.ReadAsync(jobId, token);

        public Task<Outcome<ImmutableArray<MediaJob>>> ListAsync(CancellationToken token) => durable.ListAsync(token);

        public Task<Outcome<bool>> AddAsync(MediaJob job, CancellationToken token) => durable.AddAsync(job, token);

        public async Task<Outcome<bool>> AdvanceAsync(MediaJob job, long expectedRevision, CancellationToken token)
        {
            if (!binding.reopen && binding.BeforeSave?.Invoke(job) is { } interrupted)
                return interrupted;
            var written = await durable.AdvanceAsync(job, expectedRevision, token);
            if (written is Outcome<bool>.Success { Value: true })
            {
                if (job.State is MediaJobState.Published or MediaJobState.Interrupted or MediaJobState.Cancelled)
                    binding.DurableTerminal.Add((job.State, binding.worker.SessionOpen));
                binding.AfterSave?.Invoke(job);
            }
            return written;
        }
    }

    private sealed class UnusedDisc : IAudioDiscReader
    {
        public ValueTask<ImmutableArray<AudioDiscDevice>> ListAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A file job cannot enumerate optical drives.");

        public ValueTask<Outcome<IAudioDiscSession>> OpenAsync(string deviceId, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A file job cannot read an optical disc.");
    }

    private sealed class UnusedMetadata : IMetadataLookup
    {
        public Task<Outcome<MetadataLookupResult>> LookupAsync(LookupMetadata query, CancellationToken token) =>
            throw new InvalidOperationException("A file conversion uses its reviewed embedded tags.");
    }
}
