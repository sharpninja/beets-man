using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Application.MediaJobs;

public sealed partial class MediaJobCoordinator
{
    private IDiscPublicationFiles OpticalFiles =>
        discPublication ?? throw new MediaWorkException("media-publication-unavailable");

    /// <summary>Creates the local job's private spool independently of any output destination.</summary>
    private string PrivateDiscDirectory(Guid jobId)
    {
        var directory = DiscDirectoryPath(jobId);
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(directory);
        else
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0 ||
            !OperatingSystem.IsWindows() && (File.GetUnixFileMode(directory) & (UnixFileMode)0x3F) != 0)
            throw new MediaWorkException("media-verified-stage-out-of-scope");
        return directory;
    }

    /// <summary>Protects the application-owned spool from selection as a user publication path.</summary>
    private bool IsManagedJobPath(string path)
    {
        var relative = Path.GetRelativePath(jobDirectory, path);
        return !Path.IsPathRooted(relative) && !string.Equals(relative, "..", StringComparison.Ordinal) &&
            !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
    }

    /// <summary>Derives the job spool without creating files or directories.</summary>
    private string DiscDirectoryPath(Guid jobId) => Path.Combine(jobDirectory, jobId.ToString("N"));

    /// <summary>Accepts only the named job's own private stage or its explicitly supported former location.</summary>
    private bool IsDiscStagePath(Guid jobId, PendingMediaPublication stage)
    {
        if (!TryLocalPath(stage.StagedPath, out var path) || !PathEquals(path, stage.StagedPath) ||
            !IsOwnedDiscPart(path, $".beetsman-{jobId:N}-"))
            return false;
        var parent = Path.GetDirectoryName(path)!;
        return PathEquals(parent, DiscDirectoryPath(jobId)) ||
            (stage.DiscTransfer is null && PathEquals(parent, Path.GetDirectoryName(stage.Output.Path)!));
    }

    /// <summary>Limits recovery and cleanup to an exact generated basename within the separately checked directory.</summary>
    private static bool IsOwnedDiscPart(string path, string prefix)
    {
        var name = Path.GetFileName(path);
        const string suffix = ".part";
        return name.Length == prefix.Length + 32 + suffix.Length && name.StartsWith(prefix, StringComparison.Ordinal) &&
            name.EndsWith(suffix, StringComparison.Ordinal) &&
            Guid.TryParseExact(name.AsSpan(prefix.Length, 32), "N", out _);
    }

    /// <summary>Moves recorded legacy stages out of the destination without issuing an approved publication.</summary>
    private async Task<MediaJob> MoveLegacyDiscStagesAsync(MediaJob job, CancellationToken cancellationToken)
    {
        var staged = job.StagedDiscFiles;
        var pending = job.PendingPublication;
        for (var index = 0; index < staged.Length; index++)
        {
            var migrated = await MoveLegacyDiscStageAsync(job.JobId, staged[index], cancellationToken).ConfigureAwait(false);
            if (migrated != staged[index])
                staged = staged.SetItem(index, migrated);
        }
        if (pending is not null)
            pending = await MoveLegacyDiscStageAsync(job.JobId, pending, cancellationToken).ConfigureAwait(false);
        if (staged == job.StagedDiscFiles && pending == job.PendingPublication)
            return job;
        return await SaveJobAsync(job with { StagedDiscFiles = staged, PendingPublication = pending }, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Preserves or recovers an exact legacy file in the private spool, then removes only the witnessed old entry.</summary>
    private async Task<PendingMediaPublication> MoveLegacyDiscStageAsync(Guid jobId, PendingMediaPublication stage,
        CancellationToken cancellationToken)
    {
        var privatePath = Path.Combine(DiscDirectoryPath(jobId), Path.GetFileName(stage.StagedPath));
        if (PathEquals(stage.StagedPath, privatePath))
            return stage;
        var legacy = stage.StagedPath;
        if (!File.Exists(legacy) && !File.Exists(privatePath))
            return stage;
        var legacyIdentity = File.Exists(legacy)
            ? await ReadDiscStageIdentityAsync(legacy, stage.Output.Sha256, cancellationToken).ConfigureAwait(false)
            : null;
        if (!File.Exists(privatePath))
        {
            var attempt = Path.Combine(PrivateDiscDirectory(jobId), $"{Guid.NewGuid():N}.migration");
            try
            {
                _ = await CopyDiscStageAsync(legacy, attempt, stage.Output.Sha256, cancellationToken).ConfigureAwait(false);
                File.Move(attempt, privatePath, overwrite: false);
            }
            finally
            {
                DeleteScratch(attempt);
            }
        }
        await ReadDiscStageIdentityAsync(privatePath, stage.Output.Sha256, cancellationToken).ConfigureAwait(false);
        if (legacyIdentity is not null && !OpticalFiles.TryRemoveOwned(legacy, legacyIdentity))
            throw new MediaWorkException("media-verified-stage-changed");
        return stage with { StagedPath = privatePath };
    }

    /// <summary>Recognizes the exact final first or commits a fresh protected candidate from retained approved bytes.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc never relies on a transfer pathname for native commit.</remarks>
    private async Task<MediaJob> ReconcileDiscPublicationAsync(MediaJob job, PendingMediaPublication pending,
        CancellationToken cancellationToken)
    {
        if (!job.DiscPublicationApproved)
            throw new MediaWorkException("disc-publication-approval-required");
        var observed = await ObserveDiscFinalAsync(job, pending, stopping: false, cancellationToken).ConfigureAwait(false);
        if (observed is null)
        {
            try
            {
                job = await CommitDiscCandidateAsync(job, pending, cancellationToken).ConfigureAwait(false);
            }
            catch (PlatformNotSupportedException error)
            {
                logger.LogWarning(error, "The destination cannot commit protected optical output for job {JobId}.", job.JobId);
                throw new MediaWorkException("media-protected-publication-unavailable");
            }
            pending = job.PendingPublication!;
            observed = await ObserveDiscFinalAsync(job, pending, stopping: false, cancellationToken).ConfigureAwait(false) ??
                throw new MediaWorkException("media-publication-changed");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var accepted = await SaveJobAsync(observed, cancellationToken).ConfigureAwait(false);
        await CleanupCommittedDiscStageAsync(job.JobId, pending).ConfigureAwait(false);
        return accepted;
    }

    /// <summary>Copies the independently approved bytes to one protected native object and commits that same object after journaling.</summary>
    private async Task<MediaJob> CommitDiscCandidateAsync(MediaJob job, PendingMediaPublication pending,
        CancellationToken cancellationToken)
    {
        var output = pending.Output;
        var directory = Path.GetDirectoryName(output.Path)!;
        Directory.CreateDirectory(directory);
        var reservation = Path.Combine(directory, $".beetsman-publication-{job.JobId:N}-{Guid.NewGuid():N}.part");
        await using var input = OpenCandidateSource(job.JobId, pending);
        using var candidate = OpticalFiles.CreateCandidate(output.Path, reservation);
        await input.CopyToAsync(candidate.Content, cancellationToken).ConfigureAwait(false);
        await candidate.Content.FlushAsync(cancellationToken).ConfigureAwait(false);
        candidate.Content.Flush(flushToDisk: true);
        candidate.Content.Position = 0;
        if (!await MatchesDiscDigestAsync(candidate.Content, output.Sha256, cancellationToken).ConfigureAwait(false))
            throw new MediaWorkException("media-verified-stage-changed");

        var transfer = new DiscPublicationTransfer(reservation, candidate.ReadIdentity());
        var stagedJob = await SaveJobAsync(job with { PendingPublication = pending with { DiscTransfer = transfer } },
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!candidate.TryCommitNoReplace(cancellationToken))
            throw new MediaWorkException("media-publication-collision");
        return stagedJob;
    }

    /// <summary>Reads a private stage or the exact named reservation persisted by an older implementation.</summary>
    private FileStream OpenCandidateSource(Guid jobId, PendingMediaPublication pending)
    {
        if (!IsDiscStagePath(jobId, pending))
            throw new MediaWorkException("media-verified-stage-out-of-scope");
        if (OpticalFiles.OpenExisting(pending.StagedPath) is { } privateCopy)
            return privateCopy;
        if (pending.DiscTransfer is not { } legacy)
            throw new MediaWorkException("media-publication-changed");

        VerifyDiscPublicationScope(jobId, pending, legacy);
        var retained = OpticalFiles.OpenExisting(legacy.Path);
        if (retained is null)
            throw new MediaWorkException("media-publication-changed");
        try
        {
            if (!string.Equals(OpticalFiles.ReadIdentity(retained), legacy.BirthIdentity, StringComparison.Ordinal))
                throw new MediaWorkException("media-verified-stage-changed");
            return retained;
        }
        catch
        {
            retained.Dispose();
            throw;
        }
    }

    /// <summary>Verifies that the approved reservation and private stage are in this job's exact locations.</summary>
    private void VerifyDiscPublicationScope(Guid jobId, PendingMediaPublication pending, DiscPublicationTransfer transfer)
    {
        if (!IsDiscStagePath(jobId, pending) ||
            !PathEquals(Path.GetDirectoryName(transfer.Path)!, Path.GetDirectoryName(pending.Output.Path)!) ||
            !IsOwnedDiscPart(transfer.Path, $".beetsman-publication-{jobId:N}-"))
            throw new MediaWorkException("media-verified-stage-out-of-scope");
    }

    /// <summary>Reads the final object's identity and content independently of any former reservation path.</summary>
    private async Task<MediaJob?> ObserveDiscFinalAsync(MediaJob job, PendingMediaPublication pending, bool stopping,
        CancellationToken cancellationToken)
    {
        var output = pending.Output;
        if (Directory.Exists(output.Path))
        {
            if (stopping)
                return null;
            throw new MediaWorkException("media-publication-collision");
        }
        await using var final = OpticalFiles.OpenExisting(output.Path);
        if (final is null)
            return null;
        if (pending.DiscTransfer is { } expected)
        {
            VerifyDiscPublicationScope(job.JobId, pending, expected);
            if (string.Equals(OpticalFiles.ReadIdentity(final), expected.BirthIdentity, StringComparison.Ordinal))
            {
                if (!await MatchesDiscDigestAsync(final, output.Sha256, cancellationToken).ConfigureAwait(false))
                    throw new MediaWorkException("media-publication-changed");
                return job with { PendingPublication = null, Published = job.Published.Add(output) };
            }
        }

        if (File.Exists(pending.StagedPath))
        {
            if (stopping)
                return null;
            throw new MediaWorkException("media-publication-collision");
        }
        throw new MediaWorkException("media-publication-changed");
    }

    /// <summary>Attempts optional private cleanup only after the exact native receipt is durable.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc keeps the accepted receipt when native ownership verification refuses optional cleanup.</remarks>
    private async Task CleanupCommittedDiscStageAsync(Guid id, PendingMediaPublication? pending)
    {
        if (pending is null || !PathEquals(Path.GetDirectoryName(pending.StagedPath)!, DiscDirectoryPath(id)) ||
            !File.Exists(pending.StagedPath))
            return;
        try
        {
            var stageIdentity = await ReadDiscStageIdentityAsync(pending.StagedPath, pending.Output.Sha256,
                CancellationToken.None).ConfigureAwait(false);
            if (!OpticalFiles.TryRemoveOwned(pending.StagedPath, stageIdentity))
                logger.LogWarning("Could not remove private optical stage {StagingPath} after publication.", pending.StagedPath);
        }
        catch (Exception error) when (error is MediaWorkException or InvalidDataException || IsMediaFileError(error))
        {
            logger.LogWarning(error, "Could not remove private optical stage {StagingPath} after publication.", pending.StagedPath);
        }
    }

    /// <summary>Copies the retained bytes from one verified read handle into an exclusively created file.</summary>
    private async Task<string> CopyDiscStageAsync(string source, string destination, string sha256, CancellationToken cancellationToken)
    {
        await using var input = OpticalFiles.OpenExisting(source) ??
            throw new MediaWorkException("media-verified-stage-changed");
        if (!await MatchesDiscDigestAsync(input, sha256, cancellationToken).ConfigureAwait(false))
            throw new MediaWorkException("media-verified-stage-changed");
        input.Position = 0;
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, Options = FileOptions.Asynchronous
        };
        string? identity = null;
        try
        {
            await using var copy = new FileStream(destination, options);
            identity = OpticalFiles.ReadIdentity(copy);
            await input.CopyToAsync(copy, cancellationToken).ConfigureAwait(false);
            await copy.FlushAsync(cancellationToken).ConfigureAwait(false);
            copy.Flush(flushToDisk: true);
            return identity;
        }
        catch
        {
            if (identity is not null)
                RemoveAbandonedDiscCopy(destination, identity);
            throw;
        }
    }

    /// <summary>Attempts to remove an incomplete exclusively created copy without touching a competing entry.</summary>
    private void RemoveAbandonedDiscCopy(string path, string identity)
    {
        try { _ = OpticalFiles.TryRemoveOwned(path, identity); }
        catch (Exception error) when (IsMediaFileError(error))
        {
            logger.LogWarning(error, "Could not remove the owned optical copy {StagingPath}.", path);
        }
    }

    /// <summary>Reads the retained stage digest and file birth identity from the same independently opened handle.</summary>
    private async Task<string> ReadDiscStageIdentityAsync(string path, string sha256, CancellationToken cancellationToken)
    {
        await using var file = OpticalFiles.OpenExisting(path) ?? throw new MediaWorkException("media-verified-stage-changed");
        if (!await MatchesDiscDigestAsync(file, sha256, cancellationToken).ConfigureAwait(false))
            throw new MediaWorkException("media-verified-stage-changed");
        return OpticalFiles.ReadIdentity(file);
    }

    /// <summary>Calculates the complete byte digest from the already scoped handle.</summary>
    private static async Task<bool> MatchesDiscDigestAsync(FileStream file, string sha256, CancellationToken cancellationToken) =>
        string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false)),
            sha256, StringComparison.Ordinal);
}
