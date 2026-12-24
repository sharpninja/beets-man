using System.Collections.Concurrent;
using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MetadataProviders;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Application.MediaJobs;

/// <summary>Owns media reviews, independent source checks, and the lifetime of local jobs.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc, ac-runtime-capabilities, ac-convert-extract and ac-explicit-provider bind the approved CQRS flow.</remarks>
public sealed partial class MediaJobCoordinator(IAudioDiscReader discs, IMediaFileWorker worker, IMediaJobRepository repository,
    IMetadataLookup metadata, string stateDirectory, ILogger logger, IDiscPublicationFiles? discPublication = null) :
    IQueryHandler<GetAudioDiscDevices, ImmutableArray<AudioDiscDevice>>, IQueryHandler<InspectAudioDisc, AudioDiscLayout>,
    IQueryHandler<IdentifyAudioDisc, MetadataLookupResult>, IQueryHandler<GetMediaRuntime, MediaRuntime>,
    IQueryHandler<InspectMediaSource, MediaFileFacts>, IQueryHandler<GetMediaJob, MediaJob>, IQueryHandler<GetMediaJobs, ImmutableArray<MediaJob>>,
    IQueryHandler<GetMediaJobProgress, MediaJobProgress?>,
    ICommandHandler<ReviewMediaConversion, MediaJob>, ICommandHandler<ReviewAudioDiscRip, MediaJob>,
    ICommandHandler<RunReviewedMediaJob, MediaJob>, ICommandHandler<CancelMediaJob, MediaJob>,
    ICommandHandler<PrepareMediaJobImport, MediaImportDraft>, ICommandHandler<PublishVerifiedDiscTracks, MediaJob>
{
    private readonly ConcurrentDictionary<Guid, RunningMediaJob> activeJobs = new();
    private readonly string jobDirectory = Path.Combine(Path.GetFullPath(stateDirectory), "media-jobs");

    /// <summary>Registers the single coordinator on the existing application dispatcher.</summary>
    public void Register(RequestDispatcher.Builder routes)
    {
        routes.RegisterQuery<GetAudioDiscDevices, ImmutableArray<AudioDiscDevice>>(this)
            .RegisterQuery<InspectAudioDisc, AudioDiscLayout>(this)
            .RegisterQuery<IdentifyAudioDisc, MetadataLookupResult>(this)
            .RegisterQuery<GetMediaRuntime, MediaRuntime>(this)
            .RegisterQuery<InspectMediaSource, MediaFileFacts>(this)
            .RegisterQuery<GetMediaJob, MediaJob>(this)
            .RegisterQuery<GetMediaJobs, ImmutableArray<MediaJob>>(this)
            .RegisterQuery<GetMediaJobProgress, MediaJobProgress?>(this)
            .RegisterCommand<ReviewMediaConversion, MediaJob>(this)
            .RegisterCommand<ReviewAudioDiscRip, MediaJob>(this)
            .RegisterCommand<RunReviewedMediaJob, MediaJob>(this)
            .RegisterCommand<CancelMediaJob, MediaJob>(this)
            .RegisterCommand<PublishVerifiedDiscTracks, MediaJob>(this)
            .RegisterCommand<PrepareMediaJobImport, MediaImportDraft>(this);
    }

    /// <inheritdoc />
    public async Task<Outcome<ImmutableArray<AudioDiscDevice>>> HandleAsync(GetAudioDiscDevices query, RequestContext context,
        CancellationToken cancellationToken) =>
        new Outcome<ImmutableArray<AudioDiscDevice>>.Success(await discs.ListAsync(cancellationToken).ConfigureAwait(false));

    /// <inheritdoc />
    public async Task<Outcome<AudioDiscLayout>> HandleAsync(InspectAudioDisc query, RequestContext context,
        CancellationToken cancellationToken)
    {
        var result = await discs.OpenAsync(query.DeviceId, cancellationToken).ConfigureAwait(false);
        if (result is not Outcome<IAudioDiscSession>.Success success)
            return Failure<IAudioDiscSession, AudioDiscLayout>(result);
        await using var session = success.Value;
        return new Outcome<AudioDiscLayout>.Success(session.Layout);
    }

    /// <inheritdoc />
    public async Task<Outcome<MetadataLookupResult>> HandleAsync(IdentifyAudioDisc query, RequestContext context,
        CancellationToken cancellationToken)
    {
        var observed = await HandleAsync(new InspectAudioDisc(query.DeviceId), context, cancellationToken).ConfigureAwait(false);
        if (observed is not Outcome<AudioDiscLayout>.Success disc)
            return Failure<AudioDiscLayout, MetadataLookupResult>(observed);
        if (!string.Equals(disc.Value.LayoutDigest, query.DiscLayoutDigest, StringComparison.Ordinal))
            return new Outcome<MetadataLookupResult>.Conflict("disc-source-changed", null);

        var facts = new MetadataLookupFacts(DiscId: MusicBrainzDiscIdentity.TryCalculate(disc.Value));
        var subject = new MetadataLookupSubject(query.ListenerId, MetadataConsumer.DiscIdentification, disc.Value.LayoutDigest);
        return await metadata.LookupAsync(new LookupMetadata(subject, facts, query.OneTimeProviderId), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<Outcome<MediaRuntime>> HandleAsync(GetMediaRuntime query, RequestContext context,
        CancellationToken cancellationToken) => worker.InspectRuntimeAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<Outcome<MediaFileFacts>> HandleAsync(InspectMediaSource query, RequestContext context,
        CancellationToken cancellationToken)
    {
        if (!TryLocalPath(query.Path, out var path))
            return Invalid<MediaFileFacts>("media-source-path-invalid");
        var observed = await worker.InspectRuntimeAsync(cancellationToken).ConfigureAwait(false);
        return observed is Outcome<MediaRuntime>.Success runtime
            ? await worker.InspectFileAsync(runtime.Value, path, cancellationToken).ConfigureAwait(false)
            : Failure<MediaRuntime, MediaFileFacts>(observed);
    }

    /// <inheritdoc />
    public async Task<Outcome<MediaJob>> HandleAsync(GetMediaJob query, RequestContext context, CancellationToken cancellationToken)
    {
        var result = await ReadJobAsync(query.JobId, cancellationToken).ConfigureAwait(false);
        return result is Outcome<MediaJob>.Success found ? new Outcome<MediaJob>.Success(ProjectRecovery(found.Value)) : result;
    }

    /// <inheritdoc />
    public async Task<Outcome<ImmutableArray<MediaJob>>> HandleAsync(GetMediaJobs query, RequestContext context,
        CancellationToken cancellationToken)
    {
        var result = await repository.ListAsync(cancellationToken).ConfigureAwait(false);
        return result is Outcome<ImmutableArray<MediaJob>>.Success found ?
            new Outcome<ImmutableArray<MediaJob>>.Success(found.Value.Select(ProjectRecovery).ToImmutableArray()) : result;
    }

    /// <summary>Offers recovery of the existing revision when a prior process ended during execution.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc and TR-MEDIAWORKFLOW-ARCH-001#ac-contract resume reviewed work without replaying verified effects.</remarks>
    private MediaJob ProjectRecovery(MediaJob job) => job.State == MediaJobState.Running && !activeJobs.ContainsKey(job.JobId)
        ? job with { State = MediaJobState.Interrupted, Diagnostic = "media-job-restart-recovery" } : job;

    /// <summary>Reads only the running operation matching the requested job.</summary>
    /// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract ties worker progress to its local job.</remarks>
    public Task<Outcome<MediaJobProgress?>> HandleAsync(GetMediaJobProgress query, RequestContext context,
        CancellationToken cancellationToken) => Task.FromResult<Outcome<MediaJobProgress?>>(
        new Outcome<MediaJobProgress?>.Success(activeJobs.TryGetValue(query.JobId, out var operation) ? operation.Progress : null));

    /// <inheritdoc />
    public async Task<Outcome<MediaJob>> HandleAsync(ReviewMediaConversion command, CommandContext context,
        CancellationToken cancellationToken)
    {
        if (context.OperationId == Guid.Empty || !Enum.IsDefined(command.Mode) || !TryLocalPath(command.SourcePath, out var input)
            || !TryLocalPath(command.DestinationPath, out var destination) || PathEquals(input, destination))
            return Invalid<MediaJob>("media-conversion-path-invalid");

        var import = command.ImportToLibrary ?? command.Mode == MediaConversionMode.VideoAudioExtraction;
        if (import && !ValidTarget(command.ImportTarget))
            return Invalid<MediaJob>("media-import-target-required");

        var tool = await worker.InspectRuntimeAsync(cancellationToken).ConfigureAwait(false);
        if (tool is not Outcome<MediaRuntime>.Success runtime)
            return Failure<MediaRuntime, MediaJob>(tool);
        var inspected = await worker.InspectFileAsync(runtime.Value, input, cancellationToken).ConfigureAwait(false);
        if (inspected is not Outcome<MediaFileFacts>.Success source)
            return Failure<MediaFileFacts, MediaJob>(inspected);
        var stream = source.Value.Streams.FirstOrDefault(candidate =>
            candidate.Index == command.StreamIndex && candidate.Kind == MediaStreamKind.Audio);
        if (stream is null)
            return Invalid<MediaJob>("media-audio-stream-unavailable");
        if (command.Mode == MediaConversionMode.VideoAudioExtraction &&
            !source.Value.Streams.Any(candidate => candidate.Kind == MediaStreamKind.Video))
            return Invalid<MediaJob>("media-video-stream-unavailable");
        if (CheckEncoding(runtime.Value, command.Encoding, stream.Codec) is { } invalid)
            return Invalid<MediaJob>(invalid);

        var review = new MediaJob(context.OperationId, 1, MediaJobState.Reviewed, runtime.Value, command.Encoding,
            new(command.Mode, source.Value, stream, destination), null, import ? command.ImportTarget : null, []);
        return await StoreReviewAsync(review, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<Outcome<MediaJob>> HandleAsync(ReviewAudioDiscRip command, CommandContext context,
        CancellationToken cancellationToken)
    {
        if (context.OperationId == Guid.Empty || command.Tracks.IsDefaultOrEmpty ||
            (command.ImportTarget is not null && !ValidTarget(command.ImportTarget)) ||
            (command.Metadata is { } selected && (!MetadataProviderPreferences.IsProviderId(selected.ProviderId) ||
                string.IsNullOrWhiteSpace(selected.CandidateId) || selected.CandidateId.Length > 256)))
            return Invalid<MediaJob>("disc-review-invalid");

        var disc = await HandleAsync(new InspectAudioDisc(command.DeviceId), context.Request, cancellationToken).ConfigureAwait(false);
        if (disc is not Outcome<AudioDiscLayout>.Success observed)
            return Failure<AudioDiscLayout, MediaJob>(disc);
        if (!string.Equals(observed.Value.LayoutDigest, command.DiscLayoutDigest, StringComparison.Ordinal))
            return new Outcome<MediaJob>.Conflict("disc-source-changed", null);

        var assignments = ImmutableArray.CreateBuilder<DiscTrackAssignment>(command.Tracks.Length);
        var destinations = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var previousTrack = 0;
        foreach (var track in command.Tracks)
        {
            if (track.TrackNumber <= previousTrack ||
                !observed.Value.Tracks.Any(candidate => candidate.Number == track.TrackNumber && candidate.IsAudio) ||
                !TryLocalPath(track.DestinationPath, out var path) || IsManagedJobPath(path) || !destinations.Add(path) ||
                track.Tags.TrackNumber != track.TrackNumber || string.IsNullOrWhiteSpace(track.Tags.Title) ||
                string.IsNullOrWhiteSpace(track.Tags.Artist) || string.IsNullOrWhiteSpace(track.Tags.Album) ||
                string.IsNullOrWhiteSpace(track.Tags.AlbumArtist))
                return Invalid<MediaJob>("disc-track-review-invalid");
            assignments.Add(track with { DestinationPath = path });
            previousTrack = track.TrackNumber;
        }

        return await StoreDiscReviewAsync(command, context.OperationId, assignments.MoveToImmutable(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Checks the actual muxer and encoder capability before starting a worker.</summary>
    private static string? CheckEncoding(MediaRuntime runtime, MediaEncoding encoding, string sourceCodec)
    {
        if (encoding.CopyStream)
            return encoding.Encoder is null && encoding.Quality is null && encoding.QualityValue is null &&
                runtime.CopyRules.Any(rule => rule.Container == encoding.Container && rule.Codec == sourceCodec)
                ? null : "media-stream-copy-incompatible";

        if (!runtime.Encodings.Any(option => option.Encoder == encoding.Encoder))
            return "media-encoder-unavailable";
        var available = runtime.Encodings.FirstOrDefault(option =>
            option.Container == encoding.Container && option.Encoder == encoding.Encoder);
        if (available is null)
            return "media-encoding-combination-unavailable";
        if (encoding.Quality == available.Quality && (encoding.QualityValue is { } quality
            ? quality >= available.Minimum && quality <= available.Maximum
            : available.Quality is null))
            return null;
        return "media-quality-unsupported";
    }

    /// <summary>Persists the initial review under the command's exact operation identity.</summary>
    private async Task<Outcome<MediaJob>> StoreReviewAsync(MediaJob review, CancellationToken cancellationToken)
    {
        var outcome = await repository.AddAsync(review, cancellationToken).ConfigureAwait(false);
        if (outcome is not Outcome<bool>.Success inserted)
            return Failure<bool, MediaJob>(outcome);
        if (inserted.Value)
            return new Outcome<MediaJob>.Success(review);

        var prior = await ReadJobAsync(review.JobId, cancellationToken).ConfigureAwait(false);
        if (prior is not Outcome<MediaJob>.Success existing)
            return prior;
        return MatchesReview(existing.Value, review) ? existing : new Outcome<MediaJob>.Conflict("media-review-operation-reused", existing.Value.Revision);
    }

    /// <summary>Matches the replayed review to the permitted source and exact intended effects.</summary>
    private static bool MatchesReview(MediaJob existing, MediaJob review)
    {
        if (existing.Encoding != review.Encoding || existing.ImportTarget != review.ImportTarget)
            return false;
        if (existing.Conversion is { } former && review.Conversion is { } next)
            return SameRuntime(existing.Runtime, review.Runtime) && former.Mode == next.Mode && PathEquals(former.Source.FullPath, next.Source.FullPath) &&
                former.Source.Sha256 == next.Source.Sha256 && former.SelectedStream == next.SelectedStream &&
                PathEquals(former.DestinationPath, next.DestinationPath);
        if (existing.Disc is not { } first || review.Disc is not { } second || first.Metadata != second.Metadata ||
            !string.Equals(first.DeviceId, second.DeviceId, StringComparison.Ordinal) ||
            !string.Equals(first.DiscLayoutDigest, second.DiscLayoutDigest, StringComparison.Ordinal) || first.Tracks.Length != second.Tracks.Length)
            return false;
        return first.Tracks.Zip(second.Tracks).All(pair => pair.First.TrackNumber == pair.Second.TrackNumber &&
            PathEquals(pair.First.DestinationPath, pair.Second.DestinationPath) && MatchesTags(pair.First.Tags, pair.Second.Tags));
    }

    /// <summary>Reads the current job or reports a typed missing identity.</summary>
    private async Task<Outcome<MediaJob>> ReadJobAsync(Guid jobId, CancellationToken cancellationToken)
    {
        var stored = await repository.ReadAsync(jobId, cancellationToken).ConfigureAwait(false);
        return stored is Outcome<MediaJob?>.Success job
            ? job.Value is null ? Invalid<MediaJob>("media-job-not-found") : new Outcome<MediaJob>.Success(job.Value)
            : Failure<MediaJob?, MediaJob>(stored);
    }

    /// <summary>Recognizes the exact source or destination path on the current platform.</summary>
    private static bool PathEquals(string left, string right) =>
        string.Equals(left, right, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>Validates an absolute desktop path before it reaches a process argument.</summary>
    private static bool TryLocalPath(string path, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.Any(char.IsControl))
            return false;
        try { fullPath = Path.GetFullPath(path); }
        catch (ArgumentException) { return false; }
        return !string.IsNullOrEmpty(Path.GetFileName(fullPath));
    }

    /// <summary>Checks the exact owning identifiers required for a later import.</summary>
    private static bool ValidTarget(MediaImportTarget? target) =>
        target is not null && target.LibraryId != Guid.Empty && target.LocalCatalogId != Guid.Empty;

    /// <summary>Compares the two independently identified executable files.</summary>
    private static bool SameRuntime(MediaRuntime left, MediaRuntime right) =>
        PathEquals(left.Executable, right.Executable) && PathEquals(left.ProbeExecutable, right.ProbeExecutable) &&
        left.Sha256 == right.Sha256 && left.ProbeSha256 == right.ProbeSha256;

    /// <summary>Creates one typed validation error for an invalid review, selection, or stale input format.</summary>
    private static Outcome<T>.Invalid Invalid<T>(string code) => new([new(code)]);

    /// <summary>Carries a dependency, invalid input, conflict, or cancellation outcome through an application boundary.</summary>
    private static Outcome<TResult> Failure<T, TResult>(Outcome<T> outcome) => outcome switch
    {
        Outcome<T>.Invalid invalid => new Outcome<TResult>.Invalid(invalid.Issues),
        Outcome<T>.Conflict conflict => new Outcome<TResult>.Conflict(conflict.Code, conflict.ActualRevision),
        Outcome<T>.DependencyFailure dependency => new Outcome<TResult>.DependencyFailure(dependency.Code, dependency.Retryable),
        Outcome<T>.Cancelled => new Outcome<TResult>.Cancelled(),
        _ => throw new ArgumentException("The outcome did not represent a failure.", nameof(outcome))
    };
}
