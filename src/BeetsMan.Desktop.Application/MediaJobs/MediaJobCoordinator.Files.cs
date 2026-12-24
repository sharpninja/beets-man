using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Application.MediaJobs;

public sealed partial class MediaJobCoordinator
{
    /// <summary>Rechecks the reviewed source and processes its exact private copy.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-convert-extract verifies the original and the selected audio across the worker lifetime.</remarks>
    private async Task<MediaJob> ExecuteConversionAsync(MediaJob job, ReviewedMediaConversion conversion,
        RunningMediaJob operation, CancellationToken cancellationToken)
    {
        if (job.Published.Any(file => PathEquals(file.Path, conversion.DestinationPath)))
            return job;
        if (File.Exists(conversion.DestinationPath) || Directory.Exists(conversion.DestinationPath))
            throw new MediaWorkException("media-output-already-exists");

        var source = Require(await worker.InspectFileAsync(job.Runtime, conversion.Source.FullPath, cancellationToken).ConfigureAwait(false));
        if (!PathEquals(source.FullPath, conversion.Source.FullPath) ||
            !string.Equals(source.Sha256, conversion.Source.Sha256, StringComparison.Ordinal) ||
            !source.Streams.Contains(conversion.SelectedStream))
            throw new MediaWorkException("media-source-changed");

        var snapshot = Path.Combine(jobDirectory, $"{job.JobId:N}-{Guid.NewGuid():N}{Path.GetExtension(source.FullPath)}");
        try
        {
            await using (var original = new FileStream(source.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65_536,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var copy = new FileStream(snapshot, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65_536,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
                await original.CopyToAsync(copy, cancellationToken).ConfigureAwait(false);
            if (!await MatchesFileAsync(snapshot, source.Sha256, cancellationToken).ConfigureAwait(false))
                throw new MediaWorkException("media-source-changed");

            var request = new MediaWorkerRequest(snapshot, conversion.SelectedStream.Index, string.Empty, job.Encoding,
                conversion.Source.Tags, conversion.SelectedStream.Language, source.DurationSeconds);
            operation.BeginFile(null, job.Published.Length);
            job = await VerifyAndStageAsync(job, request, conversion.DestinationPath, conversion.SelectedStream.Codec,
                conversion.Source, operation, cancellationToken).ConfigureAwait(false);
            return await ReconcilePublicationAsync(job, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            DeleteScratch(snapshot);
        }
    }

    /// <summary>Verifies actual staged tags, mapping, container and signal before recording a publishable file.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc, ac-convert-extract and TR-MEDIAWORKFLOW-ARCH-001#ac-contract retain verified effects and dispose the scoped worker before terminal state.</remarks>
    private async Task<MediaJob> VerifyAndStageAsync(MediaJob job, MediaWorkerRequest request, string destination,
        string sourceCodec, MediaFileFacts? original, RunningMediaJob operation, CancellationToken cancellationToken)
    {
        var directory = job.Disc is null ? Path.GetDirectoryName(destination)! : PrivateDiscDirectory(job.JobId);
        if (job.Disc is null)
            Directory.CreateDirectory(directory);
        var staged = Path.Combine(directory, $".beetsman-{job.JobId:N}-{Guid.NewGuid():N}.part");
        var reference = Path.Combine(jobDirectory, $"{job.JobId:N}-{Guid.NewGuid():N}.reference");
        var verifiedStage = false;
        try
        {
            request = request with { StagedPath = staged };
            await using var session = Require(await worker.OpenWriteSessionAsync(job.Runtime, cancellationToken).ConfigureAwait(false));
            var written = Require(await session.WriteAsync(request, operation, cancellationToken).ConfigureAwait(false));
            if (written.MappedInputStream != request.InputStream)
                throw new MediaWorkException("media-worker-stream-mismatch");

            var actual = await VerifyStageAsync(job.Runtime, request, sourceCodec, reference, cancellationToken).ConfigureAwait(false);
            if (original is not null && !await MatchesFileAsync(original.FullPath, original.Sha256, cancellationToken).ConfigureAwait(false))
                throw new MediaWorkException("media-source-changed");

            var verified = new PendingMediaPublication(staged, new(destination, actual.Sha256, request.Tags));
            job = job.Disc is null ? job with { PendingPublication = verified } :
                job with { StagedDiscFiles = job.StagedDiscFiles.Add(verified) };
            job = await SaveJobAsync(job, cancellationToken).ConfigureAwait(false);
            verifiedStage = true;
            operation.ConfirmFile(job.Published.Length + job.StagedDiscFiles.Length + (job.PendingPublication is null ? 0 : 1));
            return job;
        }
        finally
        {
            if (!verifiedStage)
                DeleteScratch(staged);
            DeleteScratch(reference);
        }
    }

    /// <summary>Checks the actual output with readbacks that do not trust the writer's mapping, tags or audio.</summary>
    /// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract compares the selected signal and verifies the exact staged path.</remarks>
    private async Task<MediaFileFacts> VerifyStageAsync(MediaRuntime runtime, MediaWorkerRequest request, string sourceCodec,
        string reference, CancellationToken cancellationToken)
    {
        var encoding = request.Encoding;
        var actual = Require(await worker.InspectFileAsync(runtime, request.StagedPath, cancellationToken).ConfigureAwait(false));
        var expectedCodec = encoding.CopyStream ? sourceCodec : runtime.Encodings.First(choice =>
            string.Equals(choice.Container, encoding.Container, StringComparison.Ordinal) &&
            string.Equals(choice.Encoder, encoding.Encoder, StringComparison.Ordinal)).Codec;
        if (!PathEquals(actual.FullPath, request.StagedPath) || actual.Streams.Length != 1 ||
            actual.Streams[0].Kind != MediaStreamKind.Audio || !string.Equals(actual.Streams[0].Codec, expectedCodec, StringComparison.Ordinal) ||
            !actual.Container.Split(',').Contains(encoding.Container, StringComparer.Ordinal) || !MatchesTags(request.Tags, actual.Tags) ||
            (request.Language is not null && string.Equals(encoding.Container, "m4a", StringComparison.Ordinal) &&
                !string.Equals(request.Language, actual.Streams[0].Language, StringComparison.OrdinalIgnoreCase)))
            throw new MediaWorkException("media-staged-output-does-not-match-review");

        var lossless = expectedCodec is "flac" or "pcm_s16le";
        var expectedAudio = encoding.CopyStream || lossless
            ? Require(await worker.ReadAudioDigestAsync(runtime, request.InputPath, request.InputStream,
                decoded: !encoding.CopyStream, cancellationToken).ConfigureAwait(false))
            : Require(await worker.ReadTranscodeReferenceAsync(runtime, request, reference, cancellationToken).ConfigureAwait(false));
        var observedAudio = Require(await worker.ReadAudioDigestAsync(runtime, request.StagedPath, actual.Streams[0].Index,
            decoded: !encoding.CopyStream, cancellationToken).ConfigureAwait(false));
        if (!string.Equals(expectedAudio, observedAudio, StringComparison.Ordinal))
            throw new MediaWorkException("media-staged-audio-does-not-match-review");
        return actual;
    }

    /// <summary>Finishes or independently recognizes a previously reserved exact file effect.</summary>
    private async Task<MediaJob> ReconcilePublicationAsync(MediaJob job, CancellationToken cancellationToken)
    {
        if (job.PendingPublication is not { } pending)
            return job;
        if (job.Disc is not null)
            return await ReconcileDiscPublicationAsync(job, pending, cancellationToken).ConfigureAwait(false);
        var output = pending.Output;
        var hasStage = File.Exists(pending.StagedPath);
        if (hasStage)
        {
            if (File.Exists(output.Path) || Directory.Exists(output.Path))
                throw new MediaWorkException("media-publication-collision");
            if (!await MatchesFileAsync(pending.StagedPath, output.Sha256, cancellationToken).ConfigureAwait(false))
                throw new MediaWorkException("media-verified-stage-changed");
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(pending.StagedPath, output.Path, overwrite: false);
        }
        if (!File.Exists(output.Path) || !await MatchesFileAsync(output.Path, output.Sha256, cancellationToken).ConfigureAwait(false))
            throw new MediaWorkException("media-publication-changed");

        return await SaveJobAsync(job with { PendingPublication = null, Published = job.Published.Add(output) }, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Verifies the bytes of every previous publication without editing or repeating it.</summary>
    private static async Task VerifyPublicationsAsync(MediaJob job, CancellationToken cancellationToken)
    {
        foreach (var published in job.Published)
            if (!File.Exists(published.Path) || !await MatchesFileAsync(published.Path, published.Sha256, cancellationToken).ConfigureAwait(false))
                throw new MediaWorkException("media-publication-changed");
    }

    /// <summary>Checks the approved descriptive tags independently of the worker's claimed result.</summary>
    private static bool MatchesTags(MediaTags expected, MediaTags actual)
    {
        if (expected.Title != actual.Title || expected.Artist != actual.Artist || expected.Album != actual.Album ||
            expected.AlbumArtist != actual.AlbumArtist || expected.TrackNumber != actual.TrackNumber)
            return false;
        return expected.Additional is null || expected.Additional.All(pair =>
            actual.Additional?.TryGetValue(pair.Key, out var observed) == true && string.Equals(pair.Value, observed, StringComparison.Ordinal));
    }

    /// <summary>Reopens an actual file and compares its complete content digest.</summary>
    private static async Task<bool> MatchesFileAsync(string path, string expected, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        var observed = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
        return string.Equals(observed, expected, StringComparison.Ordinal);
    }

    /// <summary>Removes only a unique private processing file and records recoverable cleanup errors.</summary>
    private void DeleteScratch(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (IsMediaFileError(error))
        {
            logger.LogWarning(error, "Could not remove private media processing output {StagingPath}.", path);
        }
    }
}
