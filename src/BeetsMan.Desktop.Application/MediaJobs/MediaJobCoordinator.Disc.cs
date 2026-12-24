using System.Collections.Immutable;
using System.Globalization;
using BeetsMan.Desktop.Application.Dispatch;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Application.MediaJobs;

public sealed partial class MediaJobCoordinator
{
    private const string RuntimeUnavailable = "media-runtime-unavailable";
    private const string EncoderUnavailable = "media-encoder-unavailable";
    private static readonly MediaRuntime UnavailableDiscRuntime = new("", "", "", "", "", [], []);

    /// <summary>Publishes only the independently verified tracks already retained by the exact revision.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc binds Keep verified tracks to the reviewed disc checkpoint.</remarks>
    public async Task<Outcome<MediaJob>> HandleAsync(PublishVerifiedDiscTracks command, CommandContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            using var lease = AcquireJobLease(command.JobId);
            var outcome = await ReadJobAsync(command.JobId, cancellationToken).ConfigureAwait(false);
            if (outcome is not Outcome<MediaJob>.Success found)
                return outcome;
            var current = found.Value;
            if (current.Revision != command.ExpectedRevision)
                return new Outcome<MediaJob>.Conflict("media-job-revision-changed", current.Revision);
            if (current.Disc is not { } disc)
                return Invalid<MediaJob>("disc-verified-tracks-unavailable");
            await VerifyPublicationsAsync(current, cancellationToken).ConfigureAwait(false);
            if (current.State == MediaJobState.Published)
                return found;
            if (current.StagedDiscFiles.IsEmpty && current.PendingPublication is null)
                return Invalid<MediaJob>("disc-verified-tracks-unavailable");

            return new Outcome<MediaJob>.Success(await PublishDiscFilesAsync(current, disc, cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new Outcome<MediaJob>.Cancelled();
        }
        catch (MediaWorkException failure)
        {
            logger.LogWarning("Disc job {JobId} could not publish its verified tracks with {MediaCode}.", command.JobId, failure.Code);
            return new Outcome<MediaJob>.Conflict(failure.Code, null);
        }
        catch (Exception error) when (IsMediaFileError(error))
        {
            logger.LogWarning(error, "Could not publish the verified tracks of disc job {JobId}.", command.JobId);
            return new Outcome<MediaJob>.DependencyFailure("media-publication-unavailable", true);
        }
    }

    /// <summary>Persists the reviewed disc settings even when the selected encoder or runtime is genuinely unavailable.</summary>
    private async Task<Outcome<MediaJob>> StoreDiscReviewAsync(ReviewAudioDiscRip command, Guid jobId,
        ImmutableArray<DiscTrackAssignment> tracks, CancellationToken cancellationToken)
    {
        var encoding = command.Encoding;
        if (string.IsNullOrWhiteSpace(encoding.Container) || (encoding.CopyStream
            ? encoding.Encoder is not null || encoding.Quality is not null || encoding.QualityValue is not null
            : string.IsNullOrWhiteSpace(encoding.Encoder) || (encoding.Quality is null) != (encoding.QualityValue is null)))
            return Invalid<MediaJob>("disc-encoding-review-invalid");

        var discovered = await worker.InspectRuntimeAsync(cancellationToken).ConfigureAwait(false);
        MediaRuntime runtime;
        string? unavailable;
        if (discovered is Outcome<MediaRuntime>.Success observed)
        {
            runtime = observed.Value;
            unavailable = CheckEncoding(runtime, encoding, "pcm_s16le");
            if (unavailable is not null && unavailable != EncoderUnavailable)
                return Invalid<MediaJob>(unavailable);
        }
        else if (discovered is Outcome<MediaRuntime>.DependencyFailure { Code: RuntimeUnavailable })
        {
            runtime = UnavailableDiscRuntime;
            unavailable = RuntimeUnavailable;
        }
        else
        {
            return Failure<MediaRuntime, MediaJob>(discovered);
        }

        var state = unavailable is null ? MediaJobState.Reviewed : MediaJobState.Interrupted;
        var review = new MediaJob(jobId, 1, state, runtime, encoding, null,
            new(command.DeviceId, command.DiscLayoutDigest, tracks, command.Metadata), command.ImportTarget, [], unavailable)
        {
            DiscRuntimeUnbound = unavailable is not null
        };
        return await StoreReviewAsync(review, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs, resumes or completes an exact disc capture under the existing local job lease.</summary>
    private async Task<Outcome<MediaJob>> RunReviewedDiscAsync(MediaJob current, RunningMediaJob operation,
        CancellationToken cancellationToken)
    {
        var disc = current.Disc!;
        await VerifyPublicationsAsync(current, cancellationToken).ConfigureAwait(false);
        if (current.State == MediaJobState.Published)
            return new Outcome<MediaJob>.Success(current);
        if (current.DiscPublicationApproved)
            return new Outcome<MediaJob>.Success(await PublishDiscFilesAsync(current, disc, cancellationToken).ConfigureAwait(false));
        if (current.PendingPublication is not null)
            throw new MediaWorkException("disc-publication-approval-required");
        current = await RestoreDiscStagingAsync(current, disc, cancellationToken).ConfigureAwait(false);

        if (current.Published.Length + current.StagedDiscFiles.Length < disc.Tracks.Length)
        {
            var runtime = Require(await worker.InspectRuntimeAsync(cancellationToken).ConfigureAwait(false));
            if (!current.DiscRuntimeUnbound && !SameRuntime(current.Runtime, runtime))
                throw new MediaWorkException("media-runtime-changed");
            if (CheckEncoding(runtime, current.Encoding, "pcm_s16le") is { } unsupported)
                throw new MediaWorkException(unsupported);
            current = await SaveJobAsync(current with
            {
                State = MediaJobState.Running,
                Runtime = runtime,
                DiscRuntimeUnbound = false,
                InterruptedDiscTrack = null,
                Diagnostic = null
            }, cancellationToken).ConfigureAwait(false);
            current = await ExecuteDiscAsync(current, disc, operation, cancellationToken).ConfigureAwait(false);
        }

        if (current.Published.Length + current.StagedDiscFiles.Length != disc.Tracks.Length)
            throw new MediaWorkException("disc-verified-tracks-incomplete");
        return new Outcome<MediaJob>.Success(await PublishDiscFilesAsync(current, disc, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Captures only outstanding approved sectors and retains each verified file privately.</summary>
    private async Task<MediaJob> ExecuteDiscAsync(MediaJob job, ReviewedAudioDiscRip disc, RunningMediaJob operation,
        CancellationToken cancellationToken)
    {
        var opened = Require(await discs.OpenAsync(disc.DeviceId, cancellationToken).ConfigureAwait(false));
        await using var session = opened;
        var layout = session.Layout;
        if (!string.Equals(layout.LayoutDigest, disc.DiscLayoutDigest, StringComparison.Ordinal))
            throw new MediaWorkException("disc-source-changed");

        foreach (var track in disc.Tracks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (job.Published.Any(file => PathEquals(file.Path, track.DestinationPath)) ||
                job.StagedDiscFiles.Any(file => PathEquals(file.Output.Path, track.DestinationPath)))
                continue;
            if (File.Exists(track.DestinationPath) || Directory.Exists(track.DestinationPath))
                throw new MediaWorkException("media-output-already-exists");

            operation.BeginFile(track.TrackNumber, job.Published.Length + job.StagedDiscFiles.Length);
            var capture = Path.Combine(jobDirectory,
                string.Create(CultureInfo.InvariantCulture, $"{job.JobId:N}-track-{track.TrackNumber}-{Guid.NewGuid():N}.wav"));
            try
            {
                if (!Require(await AudioDiscCapture.CaptureAsync(session, track.TrackNumber, capture, cancellationToken).ConfigureAwait(false)))
                    throw new MediaWorkException("disc-capture-failed");
                var start = layout.Tracks.First(entry => entry.Number == track.TrackNumber).StartSector;
                var next = layout.Tracks.FirstOrDefault(entry => entry.Number > track.TrackNumber);
                var end = next.Number == 0 ? layout.LeadOutSector : next.StartSector;
                var request = new MediaWorkerRequest(capture, 0, string.Empty, job.Encoding, track.Tags,
                    DurationSeconds: (end - start) / 75d);
                job = await VerifyAndStageAsync(job, request, track.DestinationPath, "pcm_s16le", null, operation, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                DeleteScratch(capture);
            }
        }
        return job;
    }

    /// <summary>Persists publication admission before attempting any final file effect.</summary>
    private async Task<MediaJob> PublishDiscFilesAsync(MediaJob job, ReviewedAudioDiscRip disc, CancellationToken cancellationToken)
    {
        job = await RestoreDiscStagingAsync(job, disc, cancellationToken).ConfigureAwait(false);
        if (!job.DiscPublicationApproved)
        {
            job = await SaveJobAsync(job with { DiscPublicationApproved = true, State = MediaJobState.Running, Diagnostic = null },
                cancellationToken).ConfigureAwait(false);
        }
        if (job.PendingPublication is not null)
            job = await ReconcilePublicationAsync(job, cancellationToken).ConfigureAwait(false);

        while (!job.StagedDiscFiles.IsEmpty)
        {
            var staged = job.StagedDiscFiles[0];
            job = await SaveJobAsync(job with
            {
                StagedDiscFiles = job.StagedDiscFiles.RemoveAt(0),
                PendingPublication = staged
            }, cancellationToken).ConfigureAwait(false);
            job = await ReconcilePublicationAsync(job, cancellationToken).ConfigureAwait(false);
        }
        return await SaveJobAsync(job with { State = MediaJobState.Published, Diagnostic = null }, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Checks exact reviewed destinations, restores private staging, and refuses competing effects before publication.</summary>
    private async Task<MediaJob> RestoreDiscStagingAsync(MediaJob job, ReviewedAudioDiscRip disc, CancellationToken cancellationToken)
    {
        var destinations = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var published in job.Published)
            destinations.Add(published.Path);
        if (job.PendingPublication is { } pending)
            CheckReviewedStage(pending);
        foreach (var entry in job.StagedDiscFiles)
            CheckReviewedStage(entry);

        job = await MoveLegacyDiscStagesAsync(job, cancellationToken).ConfigureAwait(false);
        foreach (var entry in job.StagedDiscFiles)
        {
            if (File.Exists(entry.Output.Path) || Directory.Exists(entry.Output.Path))
                throw new MediaWorkException("media-publication-collision");
            await ReadDiscStageIdentityAsync(entry.StagedPath, entry.Output.Sha256, cancellationToken).ConfigureAwait(false);
        }
        return job;

        void CheckReviewedStage(PendingMediaPublication entry)
        {
            if (!IsDiscStagePath(job.JobId, entry) || !destinations.Add(entry.Output.Path) || !disc.Tracks.Any(track => PathEquals(track.DestinationPath, entry.Output.Path) &&
                MatchesTags(track.Tags, entry.Output.Tags)))
                throw new MediaWorkException("media-verified-stage-out-of-scope");
        }
    }
}
