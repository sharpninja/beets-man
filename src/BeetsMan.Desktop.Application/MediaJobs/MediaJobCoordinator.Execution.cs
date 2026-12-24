using BeetsMan.Desktop.Application.Dispatch;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Application.MediaJobs;

public sealed partial class MediaJobCoordinator
{
    /// <inheritdoc />
    public async Task<Outcome<MediaJob>> HandleAsync(RunReviewedMediaJob command, CommandContext context,
        CancellationToken cancellationToken)
    {
        using var operation = new RunningMediaJob(command.JobId, cancellationToken);
        if (!activeJobs.TryAdd(command.JobId, operation))
            return new Outcome<MediaJob>.Conflict("media-job-already-running", null);

        Outcome<MediaJob> result = new Outcome<MediaJob>.DependencyFailure("media-job-unavailable", true);
        try
        {
            using var lease = AcquireJobLease(command.JobId);
            result = await RunUnderLeaseAsync(command, operation, operation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested)
        {
            result = new Outcome<MediaJob>.Cancelled();
        }
        catch (Exception error)
        {
            logger.LogError(error, "Could not acquire, read, or update media job {JobId}.", command.JobId);
            result = new Outcome<MediaJob>.DependencyFailure("media-job-unavailable", true);
        }
        finally
        {
            operation.Finished.TrySetResult(result);
            activeJobs.TryRemove(command.JobId, out _);
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<Outcome<MediaJob>> HandleAsync(CancelMediaJob command, CommandContext context,
        CancellationToken cancellationToken)
    {
        var result = await ReadJobAsync(command.JobId, cancellationToken).ConfigureAwait(false);
        if (result is not Outcome<MediaJob>.Success found)
            return result;
        if (found.Value.Revision != command.ExpectedRevision)
            return new Outcome<MediaJob>.Conflict("media-job-revision-changed", found.Value.Revision);
        if (found.Value.State is MediaJobState.Published or MediaJobState.Cancelled)
            return found;
        if (activeJobs.TryGetValue(command.JobId, out var operation))
        {
            await operation.CancelAsync().ConfigureAwait(false);
            return await operation.Finished.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            using var lease = AcquireJobLease(command.JobId);
            var current = Require(await ReadJobAsync(command.JobId, cancellationToken).ConfigureAwait(false));
            if (current.Revision != command.ExpectedRevision)
                return new Outcome<MediaJob>.Conflict("media-job-revision-changed", current.Revision);
            var unacknowledged = current.Disc is null ? null : current.PendingPublication;
            current = await RecoverCommittedPublicationOnStopAsync(current, cancellationToken).ConfigureAwait(false);
            var cancelled = await SaveJobAsync(current with { State = MediaJobState.Cancelled, Diagnostic = null },
                cancellationToken).ConfigureAwait(false);
            if (cancelled.PendingPublication is null)
                await CleanupCommittedDiscStageAsync(cancelled.JobId, unacknowledged).ConfigureAwait(false);
            return new Outcome<MediaJob>.Success(cancelled);
        }
        catch (MediaWorkException failure)
        {
            return new Outcome<MediaJob>.DependencyFailure(failure.Code, true);
        }
        catch (Exception error) when (IsMediaFileError(error))
        {
            logger.LogWarning(error, "Could not cancel media job {JobId}.", command.JobId);
            return new Outcome<MediaJob>.DependencyFailure("media-job-cancellation-unavailable", true);
        }
    }

    /// <inheritdoc />
    public async Task<Outcome<MediaImportDraft>> HandleAsync(PrepareMediaJobImport command, CommandContext context,
        CancellationToken cancellationToken)
    {
        var result = await ReadJobAsync(command.JobId, cancellationToken).ConfigureAwait(false);
        if (result is not Outcome<MediaJob>.Success found)
            return Failure<MediaJob, MediaImportDraft>(result);
        var current = found.Value;
        if (current.Revision != command.ExpectedRevision)
            return new Outcome<MediaImportDraft>.Conflict("media-job-revision-changed", current.Revision);
        if (current.State != MediaJobState.Published || current.ImportTarget is not { } target || current.Published.IsDefaultOrEmpty)
            return Invalid<MediaImportDraft>("media-import-unavailable");

        try
        {
            await VerifyPublicationsAsync(current, cancellationToken).ConfigureAwait(false);
            return new Outcome<MediaImportDraft>.Success(new(current.JobId, current.Revision, target, current.Published));
        }
        catch (MediaWorkException failure)
        {
            return new Outcome<MediaImportDraft>.Conflict(failure.Code, current.Revision);
        }
        catch (Exception error) when (IsMediaFileError(error))
        {
            logger.LogWarning(error, "Could not read published output for media job {JobId}.", command.JobId);
            return new Outcome<MediaImportDraft>.DependencyFailure("media-publication-unavailable", true);
        }
    }

    /// <summary>Runs a current revision while holding the exclusive local job lease.</summary>
    private async Task<Outcome<MediaJob>> RunUnderLeaseAsync(RunReviewedMediaJob command, RunningMediaJob operation,
        CancellationToken cancellationToken)
    {
        var result = await ReadJobAsync(command.JobId, cancellationToken).ConfigureAwait(false);
        if (result is not Outcome<MediaJob>.Success found)
            return result;
        var current = found.Value;
        if (current.Revision != command.ExpectedRevision)
            return new Outcome<MediaJob>.Conflict("media-job-revision-changed", current.Revision);
        if (current.State == MediaJobState.Cancelled)
            return Invalid<MediaJob>("media-job-cancelled");

        try
        {
            await VerifyPublicationsAsync(current, cancellationToken).ConfigureAwait(false);
            if (current.State == MediaJobState.Published)
                return found;
            if (current.Disc is not null)
                return await RunReviewedDiscAsync(current, operation, cancellationToken).ConfigureAwait(false);
            if (current.PendingPublication is not null)
                current = await ReconcilePublicationAsync(current, cancellationToken).ConfigureAwait(false);
            if (current.Published.Length == 1)
                return new Outcome<MediaJob>.Success(await SaveJobAsync(current with { State = MediaJobState.Published, Diagnostic = null },
                    cancellationToken).ConfigureAwait(false));
            var runtime = Require(await worker.InspectRuntimeAsync(cancellationToken).ConfigureAwait(false));
            if (!SameRuntime(current.Runtime, runtime))
                throw new MediaWorkException("media-runtime-changed");

            current = await SaveJobAsync(current with { State = MediaJobState.Running, Diagnostic = null }, cancellationToken)
                .ConfigureAwait(false);
            if (current.Conversion is { } conversion)
                current = await ExecuteConversionAsync(current, conversion, operation, cancellationToken).ConfigureAwait(false);
            else
                throw new MediaWorkException("media-reviewed-source-invalid");

            current = await SaveJobAsync(current with { State = MediaJobState.Published }, cancellationToken).ConfigureAwait(false);
            return new Outcome<MediaJob>.Success(current);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return await StopJobAsync(current.JobId, MediaJobState.Cancelled, null, operation.Progress?.TrackNumber).ConfigureAwait(false);
        }
        catch (MediaWorkException failure)
        {
            logger.LogWarning("Media job {JobId} interrupted with {MediaCode}.", current.JobId, failure.Code);
            return await StopJobAsync(current.JobId, MediaJobState.Interrupted, failure.Code, operation.Progress?.TrackNumber).ConfigureAwait(false);
        }
        catch (Exception error) when (IsMediaFileError(error))
        {
            logger.LogWarning(error, "Media job {JobId} was interrupted.", current.JobId);
            return await StopJobAsync(current.JobId, MediaJobState.Interrupted, "media-file-operation-failed", operation.Progress?.TrackNumber)
                .ConfigureAwait(false);
        }
    }

    /// <summary>Persists a terminal or recoverable interruption without dropping previously accepted effects.</summary>
    private async Task<Outcome<MediaJob>> StopJobAsync(Guid id, MediaJobState state, string? diagnostic, int? attemptedTrack)
    {
        try
        {
            var actual = Require(await ReadJobAsync(id, CancellationToken.None).ConfigureAwait(false));
            if (actual.State is MediaJobState.Published or MediaJobState.Cancelled)
                return new Outcome<MediaJob>.Success(actual);
            var unacknowledged = actual.Disc is null ? null : actual.PendingPublication;
            actual = await RecoverCommittedPublicationOnStopAsync(actual, CancellationToken.None).ConfigureAwait(false);
            var incomplete = attemptedTrack is { } track &&
                !actual.Published.Any(item => item.Tags.TrackNumber == track) &&
                !actual.StagedDiscFiles.Any(item => item.Output.Tags.TrackNumber == track) &&
                actual.PendingPublication?.Output.Tags.TrackNumber != track;
            var result = await SaveJobAsync(actual with { State = state, Diagnostic = diagnostic,
                InterruptedDiscTrack = incomplete ? attemptedTrack : actual.InterruptedDiscTrack }, CancellationToken.None)
                .ConfigureAwait(false);
            if (result.PendingPublication is null)
                await CleanupCommittedDiscStageAsync(result.JobId, unacknowledged).ConfigureAwait(false);
            return new Outcome<MediaJob>.Success(result);
        }
        catch (Exception error) when (error is MediaWorkException || IsMediaFileError(error))
        {
            logger.LogWarning(error, "Could not record the interruption of media job {JobId}.", id);
            return new Outcome<MediaJob>.DependencyFailure("media-job-checkpoint-unavailable", true);
        }
    }

    /// <summary>Accounts for a completed file effect before either caller records the stopped job.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc settles optical receipts with the terminal checkpoint and never initiates another publication on stop.</remarks>
    private async Task<MediaJob> RecoverCommittedPublicationOnStopAsync(MediaJob job, CancellationToken cancellationToken)
    {
        if (job.PendingPublication is not { } pending)
            return job;
        if (job.Disc is null)
            return !File.Exists(pending.StagedPath) && File.Exists(pending.Output.Path)
                ? await ReconcilePublicationAsync(job, cancellationToken).ConfigureAwait(false)
                : job;
        if (!job.DiscPublicationApproved)
            return job;

        return await ObserveDiscFinalAsync(job, pending, stopping: true, cancellationToken).ConfigureAwait(false) ?? job;
    }

    /// <summary>Serializes cross-process execution for a job using its desktop-local lock file.</summary>
    private FileStream AcquireJobLease(Guid id)
    {
        Directory.CreateDirectory(jobDirectory);
        return new FileStream(Path.Combine(jobDirectory, $"{id:N}.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    /// <summary>Persists the next revision using the job's current owning state.</summary>
    private async Task<MediaJob> SaveJobAsync(MediaJob job, CancellationToken cancellationToken)
    {
        var next = job with { Revision = checked(job.Revision + 1) };
        if (!Require(await repository.AdvanceAsync(next, job.Revision, cancellationToken).ConfigureAwait(false)))
            throw new MediaWorkException("media-job-revision-changed");
        return next;
    }

    /// <summary>Converts internal typed processing outcomes to the single recovery path.</summary>
    private static T Require<T>(Outcome<T> result) => result switch
    {
        Outcome<T>.Success success => success.Value,
        Outcome<T>.DependencyFailure dependency => throw new MediaWorkException(dependency.Code),
        Outcome<T>.Conflict conflict => throw new MediaWorkException(conflict.Code),
        Outcome<T>.Invalid invalid => throw new MediaWorkException(invalid.Issues.FirstOrDefault()?.Code ?? "media-job-invalid"),
        Outcome<T>.Cancelled => throw new OperationCanceledException(),
        _ => throw new InvalidOperationException("Unexpected media worker outcome.")
    };

    /// <summary>Recognizes recoverable host failures in owned local media I/O.</summary>
    private static bool IsMediaFileError(Exception error) => error is IOException or UnauthorizedAccessException
        or NotSupportedException or System.Security.SecurityException or System.Text.Json.JsonException;

    /// <summary>Records a stable processing failure without discarding verifiable prior publications.</summary>
    private sealed class MediaWorkException(string code) : Exception(code)
    {
        public string Code => Message;
    }

    /// <summary>Owns the cancellation, progress and terminal receipt of one executing local job.</summary>
    /// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract tracks worker reports independently from verified file counts.</remarks>
    private sealed class RunningMediaJob(Guid jobId, CancellationToken cancellationToken) : IDisposable, IProgress<MediaWorkerProgress>
    {
        private readonly CancellationTokenSource source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        private MediaJobProgress? progress;

        public CancellationToken Token => source.Token;
        public MediaJobProgress? Progress => Volatile.Read(ref progress);
        public TaskCompletionSource<Outcome<MediaJob>> Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void BeginFile(int? trackNumber, int verifiedFiles) =>
            Volatile.Write(ref progress, new MediaJobProgress(jobId, trackNumber, verifiedFiles, null));

        public void Report(MediaWorkerProgress value)
        {
            var current = Progress;
            if (current is not null && value.Fraction is >= 0 and <= 1 &&
                (current.Fraction is null || value.Fraction > current.Fraction))
                Volatile.Write(ref progress, current with { Fraction = value.Fraction });
        }

        public void ConfirmFile(int verifiedFiles)
        {
            if (Progress is { } current)
                Volatile.Write(ref progress, current with { VerifiedFiles = verifiedFiles, Fraction = 1 });
        }

        public async Task CancelAsync()
        {
            try { await source.CancelAsync().ConfigureAwait(false); }
            catch (ObjectDisposedException) when (Finished.Task.IsCompleted) { }
        }

        public void Dispose() => source.Dispose();
    }
}
