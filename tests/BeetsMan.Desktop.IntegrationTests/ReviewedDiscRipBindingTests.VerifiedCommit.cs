using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.MediaJobs;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaJobs;
using Xunit;
using static BeetsMan.Testing.ReviewedDiscRipRecoveryAssertions;

namespace BeetsMan.Desktop.Tests;

public sealed partial class ReviewedDiscRipBindingTests
{
    private static readonly byte[] RetiredForeignContents = [23, 83, 7, 16, 54];

    /// <summary>Observes the same held verified object entering native commit and the first independent destination bytes.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind bind the exact candidate through its native effect.</remarks>
    /// <remarks>2026-12-16: TEST-MEDIAWORKFLOW-001#ac-mock-then-bind observes the first Windows name with a read-only handle that shares the existing write and delete access.</remarks>
    [Fact]
    public async Task OpticalNativeCommitUsesExactProtectedObject()
    {
        using var fixture = new PublicationCollisionFixture();
        var ready = await fixture.CapturePartialAsync(ApprovedTags());
        var staged = Assert.Single(ready.StagedDiscFiles);
        var bytes = await File.ReadAllBytesAsync(staged.StagedPath, TestContext.Current.CancellationToken);
        OpticalDestination? candidate = null;
        OpticalDestination? firstVisible = null;
        string? reservation = null;
        var held = false;
        fixture.InspectProtectedCommit = (file, destination, former) =>
        {
            Assert.Equal(staged.Output.Path, destination);
            Assert.False(File.Exists(destination));
            held = !file.Content.SafeFileHandle.IsClosed;
            file.Content.Position = 0;
            candidate = new(new(Path.GetFileName(destination), Convert.ToHexString(SHA256.HashData(file.Content))), file.ReadIdentity());
            reservation = former;
            if (OperatingSystem.IsLinux())
            {
                Assert.False(File.Exists(former));
                File.WriteAllBytes(former, RetiredForeignContents);
            }
        };
        fixture.AfterNativeMove = destination =>
        {
            Assert.Equal(staged.Output.Path, destination);
            if (!OperatingSystem.IsWindows())
            {
                firstVisible = ObserveNativeDestination(destination);
                return;
            }

            const FileShare compatibleShare = FileShare.ReadWrite | FileShare.Delete;
            using var witness = File.Open(destination, FileMode.Open, FileAccess.Read, compatibleShare);
            var deniedWrite = Assert.Throws<IOException>(() =>
            {
                using var outsider = File.Open(destination, FileMode.Open, FileAccess.Write, compatibleShare);
            });
            Assert.Equal(unchecked((int)0x80070020), deniedWrite.HResult);
            var identity = new NativeDiscPublicationFiles().ReadIdentity(witness);
            firstVisible = new(new(Path.GetFileName(destination), Convert.ToHexString(SHA256.HashData(witness))), identity);
        };
        var accepted = Success(await fixture.Send(new PublishVerifiedDiscTracks(ready.JobId, ready.Revision)));
        var protectedObject = Assert.IsType<OpticalDestination>(candidate);
        var visible = Assert.IsType<OpticalDestination>(firstVisible);
        var receipt = OutputReceipt(staged.Output);
        Assert.Equal((receipt, fixture.CapturedCandidate!.Value.Birth), (protectedObject.File, protectedObject.BirthIdentity));
        VerifyOpticalCommit(new(protectedObject.BirthIdentity, protectedObject.File.Sha256, held, [visible],
            ObserveNativeDestination(staged.Output.Path), fixture.NativeRenames), protectedObject, incumbent: null, publishes: true);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(staged.Output.Path, TestContext.Current.CancellationToken));
        VerifyStoredPublication(staged.Output, Assert.Single(accepted.Published));
        if (OperatingSystem.IsLinux())
            Assert.Equal(RetiredForeignContents, File.ReadAllBytes(reservation!));
    }

    /// <summary>Reads a committed output first on restart and Cancel, independently of old names and cleanup errors.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind bind final identity, retained job state, and real destination bytes.</remarks>
    [Theory]
    [InlineData("resume", true, false)]
    [InlineData("idle-cancel", true, false)]
    [InlineData("active-cancel", true, false)]
    [InlineData("resume", false, true)]
    [InlineData("idle-cancel", false, true)]
    [InlineData("active-cancel", false, true)]
    [InlineData("resume", true, true)]
    [InlineData("idle-cancel", true, true)]
    [InlineData("active-cancel", true, true)]
    public async Task OpticalNativeRecoveryPreservesOwnedFinalAndFormerName(string route, bool retiredReused, bool cleanupFault)
    {
        using var fixture = new PublicationCollisionFixture();
        if (cleanupFault)
            fixture.BeforePrivateCleanup = _ => throw new IOException("Fixture cannot remove the retained private bytes yet.");
        void RepurposeRetiredReservation(string _)
        {
            if (!retiredReused)
                return;
            var reservation = fixture.CapturedCandidate!.Value.Reservation;
            File.WriteAllBytes(reservation, RetiredForeignContents);
        }

        PreparedRecovery details;
        if (string.Equals(route, "active-cancel", StringComparison.Ordinal))
            details = await CancelOwnedCommitWhileActiveAsync(fixture, retiredReused, RepurposeRetiredReservation);
        else
        {
            var original = await fixture.CapturePartialAsync(ApprovedTags());
            fixture.AfterNativeMove = RepurposeRetiredReservation;
            await fixture.PublishToCheckpointAsync(original, "immediately-after-rename");
            fixture.AfterNativeMove = null;
            fixture.Reopen();
            var running = await fixture.ReadAsync(original.JobId);
            var pending = Assert.IsType<PendingMediaPublication>(running.PendingPublication);
            var former = Assert.IsType<DiscPublicationTransfer>(pending.DiscTransfer);
            var occupant = retiredReused ? ObserveNativeDestination(former.Path) : null;
            var count = fixture.NativeRenames;
            Assert.True(await ExpectStaleCancelAsync(fixture, running));
            var outcome = string.Equals(route, "resume", StringComparison.Ordinal)
                ? await fixture.Send(new PublishVerifiedDiscTracks(running.JobId, running.Revision))
                : await fixture.Send(new CancelMediaJob(running.JobId, running.Revision));
            details = new(pending, occupant, count, Success(outcome));
        }

        var finalTransfer = Assert.IsType<DiscPublicationTransfer>(details.Pending.DiscTransfer);
        var final = details.Pending.Output;
        fixture.Reopen();
        var reopened = await fixture.ReadAsync(details.Completed.JobId);
        var expectedPhase = string.Equals(route, "resume", StringComparison.Ordinal) ? MediaJobState.Published : MediaJobState.Cancelled;
        Assert.Equal(expectedPhase, reopened.State);
        var location = retiredReused ? ObserveNativeDestination(finalTransfer.Path) : null;
        if (retiredReused)
            Assert.Equal(RetiredForeignContents, File.ReadAllBytes(finalTransfer.Path));
        else
            Assert.False(File.Exists(finalTransfer.Path));
        var accepted = reopened.Published.Select(OutputReceipt).ToArray();
        VerifyOwnedOpticalRecovery(new(ObserveNativeDestination(final.Path), details.RetiredBefore, location, cleanupFault,
            fixture.NativeRenames - details.BaselineRenames, accepted.Length, reopened.PendingPublication is not null,
            accepted, fixture.HasCleanupWarning), new(OutputReceipt(final), finalTransfer.BirthIdentity));
        VerifyStoredPublication(final, Assert.Single(reopened.Published));
        Assert.Equal(cleanupFault, File.Exists(details.Pending.StagedPath));
        if (cleanupFault)
            Assert.Equal(final.Sha256, await DiskDigestAsync(details.Pending.StagedPath));

        if (expectedPhase == MediaJobState.Published)
        {
            var import = Success(await fixture.Send(new PrepareMediaJobImport(reopened.JobId, reopened.Revision)));
            VerifyStoredPublication(final, Assert.Single(import.Files));
        }
        else
        {
            var again = Success(await fixture.Send(new CancelMediaJob(reopened.JobId, reopened.Revision)));
            Assert.Equal(reopened.Revision, again.Revision);
        }
    }

    /// <summary>Verifies the actual coordinator's typed outcome for unavailable creation and unavailable native commit.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpticalUnavailableNativePrimitiveLeavesCapturePrivate(bool unavailableAtCommit)
    {
        using var fixture = new PublicationCollisionFixture();
        var initial = await fixture.CapturePartialAsync(ApprovedTags());
        var stage = Assert.Single(initial.StagedDiscFiles);
        await fixture.PublishToCheckpointAsync(initial, "before-rename");
        fixture.Reopen();
        var resumable = await fixture.ReadAsync(initial.JobId);
        if (unavailableAtCommit)
            fixture.InspectProtectedCommit = (_, _, _) => throw new PlatformNotSupportedException("Fixture commit is unavailable.");
        else
            fixture.BeforeCandidateCreate = () => throw new PlatformNotSupportedException("Fixture candidate creation is unavailable.");

        var stopped = Success(await fixture.Send(new RunReviewedMediaJob(resumable.JobId, resumable.Revision)));
        fixture.Reopen();
        var stored = await fixture.ReadAsync(stopped.JobId);
        var retained = Assert.IsType<PendingMediaPublication>(stored.PendingPublication);
        var prepared = await fixture.Send(new PrepareMediaJobImport(stored.JobId, stored.Revision));
        Assert.IsType<Outcome<MediaImportDraft>.Invalid>(prepared);
        Assert.Equal(stage.StagedPath, retained.StagedPath);
        VerifyUnsupportedOpticalPublication(new(stored.Diagnostic!, stored.State == MediaJobState.Interrupted,
            new(Path.GetFileName(stage.Output.Path), await DiskDigestAsync(retained.StagedPath)),
            Directory.GetFileSystemEntries(fixture.PublishedDirectory).Length, stored.Published.Length,
            prepared is Outcome<MediaImportDraft>.Success), OutputReceipt(stage.Output));
        Assert.True(fixture.LoggedWarnings > 0);

        fixture.BeforeCandidateCreate = null;
        fixture.InspectProtectedCommit = null;
        var retried = Success(await fixture.Send(new RunReviewedMediaJob(stored.JobId, stored.Revision)));
        Assert.Equal(MediaJobState.Published, retried.State);
        VerifyStoredPublication(stage.Output, Assert.Single(retried.Published));
        Assert.Single(fixture.Worker.Requests);
    }

    /// <summary>Reopens a named legacy reservation as a last source only after exact ownership and bytes agree.</summary>
    /// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract binds compatibility to a fresh protected candidate.</remarks>
    [Theory]
    [InlineData("matching")]
    [InlineData("wrong-identity")]
    [InlineData("wrong-bytes")]
    public async Task OpticalLegacyNamedRecoveryRequiresExactIndependentEvidence(string condition)
    {
        using var fixture = new PublicationCollisionFixture();
        var initial = await fixture.CapturePartialAsync(ApprovedTags());
        var stage = Assert.Single(initial.StagedDiscFiles);
        var legacy = Path.Combine(fixture.PublishedDirectory, $".beetsman-publication-{initial.JobId:N}-{Guid.NewGuid():N}.part");
        File.Move(stage.StagedPath, legacy, overwrite: false);
        var before = ObserveNativeDestination(legacy);
        var trusted = condition == "wrong-identity" ? "foreign-file-identity" : before.BirthIdentity;
        if (condition == "wrong-bytes")
            File.WriteAllBytes(legacy, RetiredForeignContents);
        await fixture.RewriteCheckpointAsync(initial, initial with
        {
            Revision = initial.Revision + 1,
            DiscPublicationApproved = true,
            PendingPublication = stage with { DiscTransfer = new(legacy, trusted) },
            StagedDiscFiles = []
        });
        fixture.Reopen();
        var preserved = ObserveNativeDestination(legacy);
        var run = await fixture.Send(new PublishVerifiedDiscTracks(initial.JobId, initial.Revision + 1));
        if (condition == "matching")
        {
            var published = Success(run);
            VerifyStoredPublication(stage.Output, Assert.Single(published.Published));
            var destination = ObserveNativeDestination(stage.Output.Path);
            Assert.NotEqual(before.BirthIdentity, destination.BirthIdentity);
            Assert.Equal(stage.Output.Sha256, destination.File.Sha256);
            Assert.Equal(1, fixture.NativeRenames);
        }
        else
        {
            Assert.Equal("media-verified-stage-changed", Assert.IsType<Outcome<MediaJob>.Conflict>(run).Code);
            Assert.False(File.Exists(stage.Output.Path));
            Assert.Equal(0, fixture.NativeRenames);
        }
        Assert.Equal(preserved, ObserveNativeDestination(legacy));
    }

    private sealed record PreparedRecovery(PendingMediaPublication Pending, OpticalDestination? RetiredBefore,
        int BaselineRenames, MediaJob Completed);

    private static async Task<PreparedRecovery> CancelOwnedCommitWhileActiveAsync(PublicationCollisionFixture fixture, bool retiredReused,
        Action<string> observeCommit)
    {
        using var pause = new OpticalCancellationPause(fixture, CancelBoundary.RenamedPrivateRetained, observeCommit);
        var review = await fixture.ReviewDiscAsync(ApprovedTags());
        var token = TestContext.Current.CancellationToken;
        var run = Task.Run(() => fixture.Send(new RunReviewedMediaJob(review.JobId, review.Revision)), token);
        try
        {
            await pause.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(20), token);
            var preparing = await ReadSettlementCheckpointAsync(fixture, review.JobId);
            var occupant = retiredReused ? ObserveNativeDestination(preparing.Transfer.Path) : null;
            var moves = fixture.NativeRenames;
            var signalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = fixture.Worker.WriteOperationToken.Register(() => signalled.TrySetResult());
            Assert.True(await ExpectStaleCancelAsync(fixture, preparing.Job));
            Assert.False(fixture.Worker.WriteOperationToken.IsCancellationRequested);
            var cancel = fixture.Send(new CancelMediaJob(preparing.Job.JobId, preparing.Job.Revision));
            await signalled.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            pause.Release();
            var stopped = Success(await cancel);
            Assert.Equal(stopped.Revision, Success(await run).Revision);
            Assert.Single(stopped.StagedDiscFiles);
            return new(preparing.Pending, occupant, moves, stopped);
        }
        finally
        {
            pause.Release();
            await run;
        }
    }

    private static OpticalDestination ObserveNativeDestination(string path)
    {
        var files = new NativeDiscPublicationFiles();
        using var input = Assert.IsType<FileStream>(files.OpenExisting(path));
        var identity = files.ReadIdentity(input);
        return new(new(Path.GetFileName(path), Convert.ToHexString(SHA256.HashData(input))), identity);
    }
}
