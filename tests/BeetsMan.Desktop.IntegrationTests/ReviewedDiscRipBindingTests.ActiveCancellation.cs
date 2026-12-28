using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.MediaJobs;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaJobs;
using BeetsMan.Testing;
using Xunit;
using static BeetsMan.Testing.ReviewedDiscRipRecoveryAssertions;

namespace BeetsMan.Desktop.Tests;

public sealed partial class ReviewedDiscRipBindingTests
{
    /// <summary>Cancels a real active approved run on either side of the native rename under controlled observation.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind preserve the committed first output and the other verified private track.</remarks>
    /// <remarks>2026-12-16: TEST-MEDIAWORKFLOW-001#ac-mock-then-bind exposes early completion before the requested pause with its actual operation outcome.</remarks>
    /// <remarks>2026-12-28: Allow native encoding to reach the same observed checkpoint before testing cancellation for TEST-MEDIAWORKFLOW-001#ac-mock-then-bind.</remarks>
    [Theory]
    [InlineData(nameof(CancelBoundary.BeforeRename))]
    [InlineData(nameof(CancelBoundary.RenamedPrivateRetained))]
    [InlineData(nameof(CancelBoundary.RenamedPrivateRemoved))]
    public async Task ActiveOpticalCancelSettlesExactNativeCheckpoint(string checkpoint)
    {
        var boundary = Enum.Parse<CancelBoundary>(checkpoint);
        using var fixture = new PublicationCollisionFixture();
        using var pause = new OpticalCancellationPause(fixture, boundary);
        var review = await fixture.ReviewDiscAsync(ApprovedTags());
        var run = Task.Run(() => fixture.Send(new RunReviewedMediaJob(review.JobId, review.Revision)),
            TestContext.Current.CancellationToken);
        try
        {
            var first = await Task.WhenAny(pause.Arrived.Task, run)
                .WaitAsync(TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);
            if (first == run && !pause.Arrived.Task.IsCompleted)
                Assert.Fail($"The optical run completed before {boundary}: {await run}");
            var activeToken = fixture.Worker.WriteOperationToken;
            Assert.True(activeToken.CanBeCanceled);
            Assert.False(activeToken.IsCancellationRequested);
            var prepared = await ReadSettlementCheckpointAsync(fixture, review.JobId);
            var tokenRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = activeToken.Register(() => tokenRequested.TrySetResult());
            var staleRejected = await ExpectStaleCancelAsync(fixture, prepared.Job) && !activeToken.IsCancellationRequested;
            var cancelling = fixture.Send(new CancelMediaJob(prepared.Job.JobId, prepared.Job.Revision));
            await tokenRequested.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.False(run.IsCompleted);
            pause.Release();
            var terminal = Success(await cancelling);
            var fromRun = Success(await run);
            Assert.Equal((terminal.JobId, terminal.Revision, terminal.State), (fromRun.JobId, fromRun.Revision, fromRun.State));
            await VerifyReopenedSettlementAsync(fixture, prepared, terminal, active: true, activeToken.IsCancellationRequested,
                staleRejected, boundary);
        }
        finally
        {
            pause.Release();
            await run;
        }
    }

    /// <summary>Verifies the same three native checkpoints after an unrelated operation has already stopped.</summary>
    /// <remarks>2026-12-16: TEST-MEDIAWORKFLOW-001#ac-mock-then-bind removes the private copy after its read handle closes and before the owned final receipt.</remarks>
    [Theory]
    [InlineData(nameof(CancelBoundary.BeforeRename))]
    [InlineData(nameof(CancelBoundary.RenamedPrivateRetained))]
    [InlineData(nameof(CancelBoundary.RenamedPrivateRemoved))]
    public async Task IdleOpticalCancelSettlesExactNativeCheckpoint(string checkpoint)
    {
        var boundary = Enum.Parse<CancelBoundary>(checkpoint);
        using var fixture = new PublicationCollisionFixture();
        var ready = await fixture.CaptureAllBeforeReservationAsync(ApprovedTags());
        await fixture.PublishToCheckpointAsync(ready, boundary switch
        {
            CancelBoundary.BeforeRename => "after-transfer-checkpoint",
            CancelBoundary.RenamedPrivateRetained => "immediately-after-rename",
            _ => "after-rename"
        });
        fixture.ClearCheckpointInterruption();
        var prepared = await ReadSettlementCheckpointAsync(fixture, ready.JobId);
        var staleRejected = await ExpectStaleCancelAsync(fixture, prepared.Job);
        var terminal = Success(await fixture.Send(new CancelMediaJob(prepared.Job.JobId, prepared.Job.Revision)));
        await VerifyReopenedSettlementAsync(fixture, prepared, terminal, active: false,
            fixture.Worker.WriteOperationToken.IsCancellationRequested, staleRejected, boundary);
    }

    /// <summary>Migrates the exact eligible old staged file during an incomplete run without approving publication.</summary>
    /// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind read the private owner and destination independently after reopening.</remarks>
    [Fact]
    public async Task OpticalLegacyStageMigratesWhilePublicationRemainsUnapproved()
    {
        using var fixture = new PublicationCollisionFixture();
        var tags = ApprovedTags();
        var firstAttempt = await fixture.CapturePartialAsync(tags);
        var first = Assert.Single(firstAttempt.StagedDiscFiles);
        var token = TestContext.Current.CancellationToken;
        var legacy = Path.Combine(fixture.PublishedDirectory, Path.GetFileName(first.StagedPath));
        var originalBytes = await File.ReadAllBytesAsync(first.StagedPath, token);
        var originalDigests = fixture.Disc.SourceDigests;
        File.Move(first.StagedPath, legacy);
        await fixture.RewriteCheckpointAsync(firstAttempt, firstAttempt with
        {
            Revision = firstAttempt.Revision + 1,
            StagedDiscFiles = [first with { StagedPath = legacy }]
        });
        fixture.Reopen();
        var old = await fixture.ReadAsync(firstAttempt.JobId);
        Assert.False(old.DiscPublicationApproved);
        Assert.Equal(legacy, Assert.Single(old.StagedDiscFiles).StagedPath);
        Assert.Equal(legacy, Assert.Single(Directory.EnumerateFileSystemEntries(fixture.PublishedDirectory)));
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(legacy, token));

        var interrupted = Success(await fixture.Send(new RunReviewedMediaJob(old.JobId, old.Revision)));
        Assert.Equal((MediaJobState.Interrupted, "disc-source-changed", 2),
            (interrupted.State, interrupted.Diagnostic, interrupted.InterruptedDiscTrack));
        fixture.Reopen();
        var reopened = await fixture.ReadAsync(interrupted.JobId);
        Assert.Equal(interrupted.Revision, reopened.Revision);
        Assert.False(reopened.DiscPublicationApproved);
        Assert.Empty(reopened.Published);
        Assert.Null(reopened.PendingPublication);
        var privateStage = Assert.Single(reopened.StagedDiscFiles);
        Assert.Equal(first.StagedPath, privateStage.StagedPath);
        VerifyStoredPublication(first.Output, privateStage.Output);
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(privateStage.StagedPath, token));
        Assert.False(File.Exists(legacy));
        Assert.Empty(Directory.EnumerateFileSystemEntries(fixture.PublishedDirectory));
        await VerifyPrivateStageAsync(fixture.Worker.Real, reopened, privateStage, fixture.StateDirectory, tags[0], originalDigests[0]);
        var import = Assert.IsType<Outcome<MediaImportDraft>.Invalid>(
            await fixture.Send(new PrepareMediaJobImport(reopened.JobId, reopened.Revision)));
        Assert.Equal("media-import-unavailable", Assert.Single(import.Issues).Code);
        Assert.Equal(new[] { (150, 4), (154, 4), (154, 4) }, fixture.Disc.Ranges);
        Assert.Equal(originalDigests, fixture.Disc.SourceDigests);
        Assert.Single(fixture.Worker.Requests);
        Assert.Empty(await fixture.ObserveNativeAsync(reopened.Runtime));
    }

    private sealed record PreparedOpticalSettlement(MediaJob Job, PendingMediaPublication Pending,
        DiscPublicationTransfer Transfer, PendingMediaPublication Remaining, int Writes, bool HasPrivate, bool HasTransfer);

    private static async Task<PreparedOpticalSettlement> ReadSettlementCheckpointAsync(PublicationCollisionFixture fixture, Guid jobId)
    {
        var job = await fixture.ReadAsync(jobId);
        Assert.True(job.DiscPublicationApproved);
        Assert.Empty(job.Published);
        var pending = Assert.IsType<PendingMediaPublication>(job.PendingPublication);
        var approved = Assert.IsType<DiscPublicationTransfer>(pending.DiscTransfer);
        var other = Assert.Single(job.StagedDiscFiles);
        Assert.Equal((1, 2), (pending.Output.Tags.TrackNumber, other.Output.Tags.TrackNumber));
        Assert.NotEqual(pending.Output.Path, other.Output.Path);
        Assert.Null(other.DiscTransfer);
        return new(job, pending, approved, other, fixture.RepositoryWrites, File.Exists(pending.StagedPath), File.Exists(approved.Path));
    }

    private static async Task<bool> ExpectStaleCancelAsync(PublicationCollisionFixture fixture, MediaJob ready)
    {
        var result = Assert.IsType<Outcome<MediaJob>.Conflict>(await fixture.Send(new CancelMediaJob(ready.JobId, ready.Revision - 1)));
        return (result.Code, result.ActualRevision) == ("media-job-revision-changed", ready.Revision);
    }

    private static async Task VerifyReopenedSettlementAsync(PublicationCollisionFixture fixture, PreparedOpticalSettlement prepared,
        MediaJob terminal, bool active, bool signalled, bool staleRejected, CancelBoundary boundary)
    {
        Assert.Equal(prepared.Job.JobId, terminal.JobId);
        var writes = fixture.RepositoryWrites - prepared.Writes;
        fixture.Reopen();
        var reopened = await fixture.ReadAsync(terminal.JobId);
        Assert.Equal((terminal.JobId, terminal.Revision, terminal.State), (reopened.JobId, reopened.Revision, reopened.State));
        var replayed = Success(await fixture.Send(new CancelMediaJob(reopened.JobId, reopened.Revision)));
        var published = reopened.Published.Select(OutputReceipt).ToArray();
        var directoryEntries = Directory.GetFileSystemEntries(fixture.PublishedDirectory).Select(Path.GetFileName)
            .Select(name => name!).Order(StringComparer.Ordinal).ToArray();
        var native = await fixture.ObserveNativeAsync(reopened.Runtime);
        var retained = Assert.Single(reopened.StagedDiscFiles);
        Assert.Equal(prepared.Remaining.StagedPath, retained.StagedPath);
        VerifyStoredPublication(prepared.Remaining.Output, retained.Output);
        Assert.Equal(prepared.Remaining.Output.Sha256, await DiskDigestAsync(retained.StagedPath));
        OpticalDestination[] actualFinals = [];
        if (File.Exists(prepared.Pending.Output.Path))
        {
            var output = prepared.Pending.Output.Path;
            await using var input = Assert.IsType<FileStream>(new NativeDiscPublicationFiles().OpenExisting(output));
            var identity = new NativeDiscPublicationFiles().ReadIdentity(input);
            var observed = await fixture.ObservePublishedAsync(reopened.Runtime, output);
            Assert.Equal((prepared.Pending.Output.Tags.Title, prepared.Pending.Output.Tags.TrackNumber), (observed.Tags.Title, (int?)observed.Tags.Number));
            actualFinals = [new(new(Path.GetFileName(output), await DiskDigestAsync(output)), identity)];
        }
        if (reopened.PendingPublication is { } pending && boundary == CancelBoundary.BeforeRename)
        {
            VerifyStoredCheckpoint(prepared.Pending, pending);
            if (OperatingSystem.IsLinux())
                Assert.False(File.Exists(prepared.Transfer.Path));
            else if (File.Exists(prepared.Transfer.Path))
                Assert.Equal(pending.Output.Sha256, await DiskDigestAsync(prepared.Transfer.Path));
            Assert.Equal(pending.Output.Sha256, await DiskDigestAsync(pending.StagedPath));
        }

        VerifyOpticalSettlement(new(signalled, staleRejected, reopened.State.ToString().ToLowerInvariant(),
                prepared.Job.Revision, reopened.Revision, replayed.Revision, writes + fixture.RepositoryWrites,
                prepared.HasPrivate, prepared.HasTransfer, File.Exists(prepared.Pending.StagedPath),
                reopened.PendingPublication is not null, fixture.NativeRenames, published, actualFinals,
                directoryEntries, [OutputReceipt(retained.Output)], native.Select(file => file.Tags.Title).ToArray()),
            active, boundary, new(OutputReceipt(prepared.Pending.Output), prepared.Transfer.BirthIdentity),
            OutputReceipt(prepared.Remaining.Output), namedReservationAtPause: active && !OperatingSystem.IsLinux());
    }

    private static OpticalFileReceipt OutputReceipt(MediaPublishedFile file) => new(Path.GetFileName(file.Path), file.Sha256);

    private static async Task<string> DiskDigestAsync(string path) =>
        Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken)));

    private sealed class OpticalCancellationPause : IDisposable
    {
        private readonly PublicationCollisionFixture fixture;
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int paused;
        internal TaskCompletionSource Arrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <remarks>2026-12-16: TEST-MEDIAWORKFLOW-001#ac-mock-then-bind places private removal after native handles close and before receipt persistence.</remarks>
        internal OpticalCancellationPause(PublicationCollisionFixture fixture, CancelBoundary boundary, Action<string>? afterCommit = null)
        {
            this.fixture = fixture;
            if (boundary == CancelBoundary.BeforeRename)
                fixture.BeforeNativeMove = _ => Pause();
            else if (boundary == CancelBoundary.RenamedPrivateRemoved)
                fixture.BeforePublicationReceipt = path =>
                {
                    afterCommit?.Invoke(path);
                    File.Delete(fixture.StagedAtCommit);
                    Pause();
                };
            else
                fixture.AfterNativeMove = path =>
                {
                    afterCommit?.Invoke(path);
                    Pause();
                };
        }

        internal void Release() => released.TrySetResult();

        private void Pause()
        {
            if (Interlocked.Exchange(ref paused, 1) != 0)
                return;
            Arrived.TrySetResult();
            released.Task.WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
        }

        public void Dispose()
        {
            Release();
            fixture.BeforeNativeMove = null;
            fixture.AfterNativeMove = null;
            fixture.BeforePublicationReceipt = null;
        }
    }
}
