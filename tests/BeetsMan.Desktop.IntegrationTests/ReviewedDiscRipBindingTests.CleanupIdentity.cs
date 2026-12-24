using System.ComponentModel;
using System.Runtime.InteropServices;
using BeetsMan.Desktop.Adapters.MediaJobs;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaJobs;
using Xunit;
using static BeetsMan.Testing.ReviewedDiscRipRecoveryAssertions;

namespace BeetsMan.Desktop.Tests;

public sealed partial class ReviewedDiscRipBindingTests
{
    private const string HardLinkIdentityMessage = "The reviewed audio file is shared through another hard link.";
    private static readonly byte[] UnrelatedCleanupBytes = [72, 174, 4, 12];

    /// <summary>Reopens a committed real optical job after the native owner refuses to remove its multiply linked private stage.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind use a fixture-owned hard link to exercise the actual native InvalidDataException.</remarks>
    [Theory]
    [InlineData("active-cancel", "cancelled")]
    [InlineData("idle-cancel", "cancelled")]
    [InlineData("resume", "published")]
    public async Task NativeOpticalCleanupIdentityRejectionPreservesTerminalAndDraft(string route, string terminal)
    {
        using var fixture = new PublicationCollisionFixture();
        var observer = Path.Combine(fixture.StateDirectory, "observer");
        var alias = Path.Combine(observer, "private-stage-witness.flac");
        var unrelated = Path.Combine(observer, "unrelated.bin");
        File.WriteAllBytes(unrelated, UnrelatedCleanupBytes);
        var unrelatedDigest = await DiskDigestAsync(unrelated);
        void AddIndependentHardLink(string _)
        {
            var stage = fixture.StagedAtCommit;
            MakeFixtureHardLink(stage, alias);
            using var witness = Assert.IsType<FileStream>(new NativeDiscPublicationFiles().OpenExisting(stage));
            var rejection = Assert.Throws<InvalidDataException>(() => new NativeDiscPublicationFiles().ReadIdentity(witness));
            Assert.Equal(HardLinkIdentityMessage, rejection.Message);
        }

        NativeCleanupTrial trial;
        if (route == "active-cancel")
            trial = await ObserveActiveCleanupIdentityAsync(fixture, AddIndependentHardLink);
        else
        {
            var interrupted = await fixture.CapturePartialAsync(ApprovedTags());
            fixture.AfterNativeMove = AddIndependentHardLink;
            await fixture.PublishToCheckpointAsync(interrupted, "immediately-after-rename");
            fixture.AfterNativeMove = null;
            fixture.Reopen();
            var prepared = await ReadCleanupIdentityTrialAsync(fixture, interrupted.JobId);
            Assert.True(await ExpectStaleCancelAsync(fixture, prepared.Job));
            var result = route == "resume"
                ? await ObserveCleanupCommandAsync(fixture.Send(new RunReviewedMediaJob(prepared.Job.JobId, prepared.Job.Revision)))
                : await ObserveCleanupCommandAsync(fixture.Send(new CancelMediaJob(prepared.Job.JobId, prepared.Job.Revision)));
            trial = new(prepared, result);
        }

        fixture.Reopen();
        var current = await fixture.ReadAsync(trial.Prepared.Job.JobId);
        var pending = trial.Prepared.Pending;
        var authorship = Assert.IsType<DiscPublicationTransfer>(pending.DiscTransfer);
        var expected = new OpticalDestination(OutputReceipt(pending.Output), authorship.BirthIdentity);
        var importTarget = Assert.IsType<MediaImportTarget>(trial.Prepared.Job.ImportTarget);
        var actualDraft = await fixture.Send(new PrepareMediaJobImport(current.JobId, current.Revision));
        (OpticalCleanupDraft? observedDraft, string? draftFailure) = actualDraft switch
        {
            Outcome<MediaImportDraft>.Success prepared => (
                new OpticalCleanupDraft(OutputReceipt(Assert.Single(prepared.Value.Files)),
                    prepared.Value.Target.LibraryId, prepared.Value.Target.LocalCatalogId), (string?)null),
            Outcome<MediaImportDraft>.Invalid invalid => (null, Assert.Single(invalid.Issues).Code),
            _ => throw new InvalidOperationException("Unexpected import draft outcome.")
        };
        var expectedDraft = route == "resume" ? new OpticalCleanupDraft(expected.File, importTarget.LibraryId, importTarget.LocalCatalogId) : null;
        var committed = current.Published.Select(OutputReceipt).ToArray();
        var observation = new OpticalCleanupIdentityObservation(trial.CommandCompleted, current.State.ToString().ToLowerInvariant(),
            ObserveNativeDestination(pending.Output.Path), committed, current.PendingPublication is not null,
            fixture.NativeRenames - trial.Prepared.NativeRenames, fixture.WarnedHardLinkCleanup, observedDraft, draftFailure,
            await DiskDigestAsync(pending.StagedPath), await DiskDigestAsync(alias), await DiskDigestAsync(unrelated));
        VerifyOpticalCleanupIdentityRejection(observation, terminal, expected, expectedDraft, unrelatedDigest);
        VerifyStoredPublication(pending.Output, Assert.Single(current.Published));
        if (route == "resume")
        {
            var import = Assert.IsType<Outcome<MediaImportDraft>.Success>(actualDraft).Value;
            Assert.Equal(current.JobId, import.JobId);
            Assert.Equal(current.Revision, import.JobRevision);
            VerifyStoredPublication(pending.Output, Assert.Single(import.Files));
            var replay = Success(await fixture.Send(new RunReviewedMediaJob(current.JobId, current.Revision)));
            Assert.Equal(current.Revision, replay.Revision);
        }
        else
        {
            var replay = Success(await fixture.Send(new CancelMediaJob(current.JobId, current.Revision)));
            Assert.Equal(current.Revision, replay.Revision);
        }
        Assert.Equal(trial.Prepared.NativeRenames, fixture.NativeRenames);
        Assert.Empty(await fixture.ObserveNativeAsync(current.Runtime));
    }

    private sealed record CleanupIdentityCheckpoint(MediaJob Job, PendingMediaPublication Pending, int NativeRenames);
    private sealed record NativeCleanupTrial(CleanupIdentityCheckpoint Prepared, bool CommandCompleted);

    private static async Task<CleanupIdentityCheckpoint> ReadCleanupIdentityTrialAsync(PublicationCollisionFixture fixture, Guid jobId)
    {
        var current = await fixture.ReadAsync(jobId);
        var staged = Assert.IsType<PendingMediaPublication>(current.PendingPublication);
        Assert.True(current.DiscPublicationApproved);
        Assert.Empty(current.Published);
        Assert.Equal(1, fixture.NativeRenames);
        return new(current, staged, fixture.NativeRenames);
    }

    private static async Task<NativeCleanupTrial> ObserveActiveCleanupIdentityAsync(PublicationCollisionFixture fixture,
        Action<string> afterCommit)
    {
        using var pause = new OpticalCancellationPause(fixture, CancelBoundary.RenamedPrivateRetained, afterCommit);
        var review = await fixture.ReviewDiscAsync(ApprovedTags());
        var token = TestContext.Current.CancellationToken;
        var run = Task.Run(() => ObserveCleanupCommandAsync(fixture.Send(new RunReviewedMediaJob(review.JobId, review.Revision))), token);
        try
        {
            await pause.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(20), token);
            var prepared = await ReadCleanupIdentityTrialAsync(fixture, review.JobId);
            var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var signal = fixture.Worker.WriteOperationToken.Register(() => observed.TrySetResult());
            Assert.True(await ExpectStaleCancelAsync(fixture, prepared.Job));
            Assert.False(fixture.Worker.WriteOperationToken.IsCancellationRequested);
            var cancel = ObserveCleanupCommandAsync(fixture.Send(new CancelMediaJob(prepared.Job.JobId, prepared.Job.Revision)));
            await observed.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            pause.Release();
            var result = await cancel;
            Assert.Equal(result, await run);
            return new(prepared, result);
        }
        finally
        {
            pause.Release();
            await run;
        }
    }

    private static async Task<bool> ObserveCleanupCommandAsync(Task<Outcome<MediaJob>> reply)
    {
        try { return await reply is Outcome<MediaJob>.Success; }
        catch (InvalidDataException error) when (error.Message == HardLinkIdentityMessage) { return false; }
    }

    /// <summary>Creates a second directory entry only for the test fixture's private media file.</summary>
    private static void MakeFixtureHardLink(string source, string alias)
    {
        bool linked;
        if (OperatingSystem.IsWindows())
            linked = CreateFixtureHardLinkWindows(alias, source, IntPtr.Zero);
        else if (OperatingSystem.IsLinux())
            linked = CreateFixtureHardLinkLinux(source, alias) == 0;
        else
            throw new PlatformNotSupportedException("The native optical fixture requires Windows or Linux.");
        if (!linked)
            throw new IOException("Could not create the fixture-owned hard link.", new Win32Exception(Marshal.GetLastPInvokeError()));
    }

    [DllImport("libc", EntryPoint = "link", ExactSpelling = true, SetLastError = true)]
    private static extern int CreateFixtureHardLinkLinux([MarshalAs(UnmanagedType.LPUTF8Str)] string source,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string alias);

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateFixtureHardLinkWindows(string alias, string source, IntPtr securityAttributes);
}
