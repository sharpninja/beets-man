using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaJobs;
using BeetsMan.Desktop.Application.MetadataProviders;
using BeetsMan.Testing;
using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Runs the reviewed optical scenarios against the actual dispatcher, durable job repository, and FFmpeg.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind bind portable sectors; physical and native intake owners are separate.</remarks>
[Trait("Category", "NativeDesktop")]
public sealed partial class ReviewedDiscRipBindingTests
{
    [Theory]
    [InlineData("Linux", "Original")]
    [InlineData("Windows", "Original")]
    [InlineData("Linux", "Reissue")]
    [InlineData("Windows", "Reissue")]
    [InlineData("Linux", "Partial")]
    [InlineData("Windows", "Partial")]
    public async Task RipDiscWithReviewedCompilationTags(string platform, string route)
    {
        using var harness = new OpticalHarness(platform);
        harness.Metadata.Partial = route == "Partial";
        var before = harness.Disc.SourceDigests;
        var listed = Success(await harness.Query(new GetAudioDiscDevices()));
        Assert.Equal(harness.Disc.DeviceId, Assert.Single(listed).DeviceId);
        var layout = Success(await harness.Query(new InspectAudioDisc(harness.Disc.DeviceId)));
        Assert.Equal(harness.Disc.Layout.LayoutDigest, layout.LayoutDigest);
        Assert.Equal(new[] { (1, 150), (2, 154) }, layout.Tracks.Select(track => (track.Number, track.StartSector)));
        Assert.Equal(158, layout.LeadOutSector);

        var selected = Success(await harness.Query(new IdentifyAudioDisc(harness.Disc.DeviceId, layout.LayoutDigest, OpticalHarness.Listener)));
        Assert.Equal(new MetadataLookupSubject(OpticalHarness.Listener, MetadataConsumer.DiscIdentification, layout.LayoutDigest),
            Assert.Single(harness.Metadata.Requests).Subject);
        Assert.Equal("XE5kLqf_bEqP_T6w0Va98iZ..go-", harness.Metadata.Requests[0].Facts.DiscId);
        Assert.Equal(route == "Partial" ? 1 : 2, selected.Candidates.Length);
        if (route == "Partial")
            Assert.Equal(1, Assert.Single(Assert.Single(selected.Candidates).Tracks).Number);
        var tags = ApprovedTags(route == "Reissue");
        var release = route == "Reissue" ? ReviewedDiscRipAssertions.ReissueId : ReviewedDiscRipAssertions.OriginalId;
        var chosenCandidate = Assert.Single(selected.Candidates, candidate => string.Equals(candidate.Id, release.ToString("D"), StringComparison.Ordinal));
        var provenance = new DiscMetadataSelection(selected.Provider.Id, chosenCandidate.Id);
        var review = await harness.Review(tags, provenance);
        Assert.Equal(MediaJobState.Reviewed, review.State);
        Assert.Equal(OpticalHarness.Encoding, review.Encoding);
        Assert.Equal(provenance, review.Disc!.Metadata);
        Assert.Empty(review.Published);
        Assert.Empty(harness.Disc.Ranges);
        Assert.Empty(harness.Worker.Requests);
        Assert.All(review.Disc!.Tracks, track => Assert.False(File.Exists(track.DestinationPath)));

        harness.Reopen();
        var reopened = Success(await harness.Query(new GetMediaJob(review.JobId)));
        Assert.Equal(provenance, reopened.Disc!.Metadata);
        var done = Success(await harness.Send(new RunReviewedMediaJob(reopened.JobId, reopened.Revision)));
        Assert.Equal(MediaJobState.Published, done.State);
        Assert.Equal(review.JobId, done.JobId);
        Assert.Equal(provenance, done.Disc!.Metadata);
        Assert.Empty(done.StagedDiscFiles);
        Assert.Equal(new[] { (150, 4), (154, 4) }, harness.Disc.Ranges);
        Assert.All(harness.Worker.Requests, request => Assert.Equal(4d / 75d, request.DurationSeconds));
        Assert.Equal(before, harness.Disc.SourceDigests);
        Assert.Equal(2, done.Published.Length);
        for (var index = 0; index < tags.Length; index++)
            await harness.VerifyFile(done, done.Published[index], tags[index], before[index]);
        Assert.Null(Success(await harness.Query(new GetMediaJobProgress(done.JobId))));
        Assert.Equal(harness.Disc.Opened, harness.Disc.DisposeCalls);

        var intake = Success(await harness.Send(new PrepareMediaJobImport(done.JobId, done.Revision)));
        Assert.Equal(OpticalHarness.ImportTarget, intake.Target);
        Assert.Equal(done.Published, intake.Files);
        Assert.Empty(Directory.GetFiles(harness.NativeRoot));
    }

    [Theory]
    [InlineData("missing-disc", "disc-unavailable", 0)]
    [InlineData("unsafe-range", "optical-read-out-of-scope", 0)]
    [InlineData("missing-staged", "media-file-inspection-failed", 1)]
    [InlineData("wrong-tags", "media-staged-output-does-not-match-review", 1)]
    [InlineData("wrong-audio", "media-staged-audio-does-not-match-review", 1)]
    public async Task InvalidDiscReadOrStagedOutputCannotPublish(string scenario, string reason, int encoderOpens)
    {
        using var harness = new OpticalHarness("Linux");
        var before = harness.Disc.SourceDigests;
        var review = await harness.Review(ApprovedTags());
        harness.Disc.Fault = scenario;
        harness.Worker.Fault = scenario;
        var blocked = Success(await harness.Send(new RunReviewedMediaJob(review.JobId, review.Revision)));
        Assert.Equal(MediaJobState.Interrupted, blocked.State);
        Assert.Equal(reason, blocked.Diagnostic);
        Assert.Empty(blocked.StagedDiscFiles);
        Assert.Empty(blocked.Published);
        Assert.All(review.Disc!.Tracks, track => Assert.False(File.Exists(track.DestinationPath)));
        Assert.IsType<Outcome<MediaImportDraft>.Invalid>(await harness.Send(new PrepareMediaJobImport(blocked.JobId, blocked.Revision)));
        Assert.Equal(harness.Disc.Opened, harness.Disc.DisposeCalls);
        Assert.Equal(encoderOpens, harness.Worker.SessionsOpened);
        Assert.Equal(encoderOpens, harness.Worker.SessionsDisposed);
        Assert.Equal(before, harness.Disc.SourceDigests);
    }

    [Theory]
    [InlineData("success", 2, true)]
    [InlineData("interrupt", 1, true)]
    [InlineData("wrong-tags", 0, true)]
    [InlineData("wrong-audio", 0, true)]
    [InlineData("missing-disc", 0, false)]
    [InlineData("unsafe-range", 0, false)]
    public async Task OpticalProgressFollowsVerifiedReadback(string scenario, int accepted, bool encoder)
    {
        using var harness = new OpticalHarness("Linux");
        var review = await harness.Review(ApprovedTags());
        harness.Worker.Timeline.Clear();
        harness.Disc.Fault = scenario;
        harness.Worker.Fault = scenario;
        var done = Success(await harness.Send(new RunReviewedMediaJob(review.JobId, review.Revision)));
        var observed = harness.Worker.Timeline;
        var currentPrior = 0;
        foreach (var (point, progress) in observed)
        {
            if (point == "optical-dispose")
            {
                Assert.Null(progress);
                continue;
            }
            Assert.NotNull(progress);
            Assert.Equal(review.JobId, progress.JobId);
            Assert.NotNull(progress.TrackNumber);
            if (point == "encoder-dispose")
            {
                Assert.InRange(progress.VerifiedFiles, currentPrior, currentPrior + 1);
                currentPrior = progress.VerifiedFiles;
            }
            else
            {
                Assert.Equal(currentPrior, progress.VerifiedFiles);
            }
        }
        Assert.Equal(accepted, currentPrior);
        Assert.Equal(accepted, done.Published.Length + done.StagedDiscFiles.Length);
        var expected = new List<string>();
        if (encoder)
        {
            string[] readback = scenario == "wrong-tags"
                ? new[] { "encoder-open", "encoder-write", "staged-tags-readback", "encoder-dispose" }
                : ["encoder-open", "encoder-write", "staged-tags-readback", "source-audio-readback", "staged-audio-readback", "encoder-dispose"];
            expected.AddRange(readback);
            if (scenario == "success")
                expected.AddRange(readback);
        }
        if (scenario != "missing-disc")
            expected.Add("optical-dispose");
        Assert.Equal(expected, observed.Select(entry => entry.Point));
        Assert.Equal(harness.Worker.SessionsOpened, harness.Worker.SessionsDisposed);
        Assert.Equal(harness.Disc.Opened, harness.Disc.DisposeCalls);
        Assert.Null(Success(await harness.Query(new GetMediaJobProgress(review.JobId))));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InterruptedRipReopensAndReusesPublishedOutput(bool cancel) => VerifyInterruptedRipAsync(keepVerified: true, cancel);

    [Fact]
    public Task InterruptedRipRetriesWithoutRecapturingVerifiedTrack() => VerifyInterruptedRipAsync(keepVerified: false, cancel: false);

    private static async Task VerifyInterruptedRipAsync(bool keepVerified, bool cancel, string platform = "Linux")
    {
        using var harness = new OpticalHarness(platform);
        var expectedDrive = platform == "Linux" ? "/dev/sr0" : "D:";
        var tags = ApprovedTags();
        var sourceDigests = harness.Disc.SourceDigests;
        var provenance = new DiscMetadataSelection(MetadataProviderPreferences.MusicBrainz, ReviewedDiscRipAssertions.OriginalId.ToString("D"));
        var original = await harness.Review(tags, provenance);
        Assert.Equal(expectedDrive, original.Disc!.DeviceId);
        Assert.Equal(harness.Disc.Layout.LayoutDigest, original.Disc.DiscLayoutDigest);
        Assert.Equal(provenance, original.Disc.Metadata);
        harness.Disc.Fault = "interrupt";
        var interrupted = Success(await harness.Send(new RunReviewedMediaJob(original.JobId, original.Revision)));
        Assert.Equal((MediaJobState.Interrupted, "disc-source-changed", 2),
            (interrupted.State, interrupted.Diagnostic, interrupted.InterruptedDiscTrack));
        Assert.Equal((original.JobId, original.Encoding), (interrupted.JobId, interrupted.Encoding));
        Assert.Equal((expectedDrive, original.Disc.DiscLayoutDigest, provenance),
            (interrupted.Disc!.DeviceId, interrupted.Disc.DiscLayoutDigest, interrupted.Disc.Metadata));
        Assert.Equal(original.Disc.Tracks.ToArray(), interrupted.Disc.Tracks.ToArray());
        Assert.Equal(new[] { (150, 4), (154, 4) }, harness.Disc.Ranges);
        Assert.Equal(sourceDigests, harness.Disc.SourceDigests);
        Assert.False(interrupted.DiscPublicationApproved);
        Assert.Empty(interrupted.Published);
        Assert.Null(interrupted.PendingPublication);
        var privateFile = Assert.Single(interrupted.StagedDiscFiles);
        Assert.Equal(original.Disc.Tracks[0].DestinationPath, privateFile.Output.Path);
        await VerifyPrivateStageAsync(harness.Worker.Real, interrupted, privateFile, harness.StateRoot, tags[0], sourceDigests[0]);
        Assert.All(original.Disc.Tracks, track => Assert.False(File.Exists(track.DestinationPath)));
        var acceptedWorker = Assert.Single(harness.Worker.Requests);
        Assert.Equal(ConvertTags(tags[0]), acceptedWorker.Tags);
        Assert.Equal(privateFile.StagedPath, Assert.Single(Directory.GetFiles(Path.GetDirectoryName(privateFile.StagedPath)!)));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(acceptedWorker.InputPath)!, $"{original.JobId:N}-track-*.wav"));
        await harness.VerifyFile(interrupted, privateFile.Output, tags[0], sourceDigests[0], privateFile.StagedPath);
        Assert.IsType<Outcome<MediaImportDraft>.Invalid>(await harness.Send(new PrepareMediaJobImport(interrupted.JobId, interrupted.Revision)));
        Assert.Empty(Directory.GetFiles(harness.NativeRoot));

        harness.Reopen();
        var stored = Success(await harness.Query(new GetMediaJob(interrupted.JobId)));
        Assert.Equal(interrupted.Revision, stored.Revision);
        Assert.Equal(original.Disc.DiscLayoutDigest, stored.Disc!.DiscLayoutDigest);
        Assert.Equal(provenance, stored.Disc.Metadata);
        Assert.Equal(2, stored.InterruptedDiscTrack);
        Assert.False(stored.DiscPublicationApproved);
        Assert.Empty(stored.Published);
        Assert.Equal(privateFile, Assert.Single(stored.StagedDiscFiles));
        await VerifyPrivateStageAsync(harness.Worker.Real, stored, privateFile, harness.StateRoot, tags[0], sourceDigests[0]);
        var before = harness.Disc.Ranges.ToArray();
        harness.Disc.Fault = "";
        var result = keepVerified
            ? Success(await harness.Send(new PublishVerifiedDiscTracks(stored.JobId, stored.Revision)))
            : Success(await harness.Send(new RunReviewedMediaJob(stored.JobId, stored.Revision)));
        Assert.Equal(original.JobId, result.JobId);
        Assert.Equal(MediaJobState.Published, result.State);
        Assert.True(result.DiscPublicationApproved);
        Assert.Equal(provenance, result.Disc!.Metadata);
        Assert.Equal(keepVerified ? 1 : 2, result.Published.Length);
        Assert.Equal(privateFile.Output, result.Published[0]);
        Assert.Empty(result.StagedDiscFiles);
        Assert.Null(result.PendingPublication);
        Assert.False(File.Exists(privateFile.StagedPath));
        if (keepVerified)
        {
            Assert.Equal(before, harness.Disc.Ranges);
            Assert.False(File.Exists(original.Disc.Tracks[1].DestinationPath));
            Assert.Single(harness.Worker.Requests);
        }
        else
            Assert.Equal(before.Append((154, 4)), harness.Disc.Ranges);
        await harness.VerifyFile(result, result.Published[0], tags[0], sourceDigests[0]);
        var fileBeforeCancel = await File.ReadAllBytesAsync(result.Published[0].Path, TestContext.Current.CancellationToken);
        if (cancel)
        {
            var cancelled = Success(await harness.Send(new CancelMediaJob(result.JobId, result.Revision)));
            Assert.Equal(result.Revision, cancelled.Revision);
            Assert.Empty(Directory.GetFiles(harness.NativeRoot));
        }
        harness.Reopen();
        var intake = Success(await harness.Send(new PrepareMediaJobImport(result.JobId, result.Revision)));
        Assert.Equal(result.Published, intake.Files);
        Assert.Equal(fileBeforeCancel, await File.ReadAllBytesAsync(intake.Files[0].Path, TestContext.Current.CancellationToken));
        Assert.Equal(sourceDigests, harness.Disc.SourceDigests);
        Assert.Empty(Directory.GetFiles(harness.NativeRoot));
    }

    [Theory]
    [InlineData("runtime", "media-runtime-unavailable")]
    [InlineData("encoder", "media-encoder-unavailable")]
    public async Task RipDiscWithReviewedCompilationTagsRetainsEncoderRetry(string fault, string reason)
    {
        using var harness = new OpticalHarness("Linux");
        harness.Worker.DiscoveryFault = fault;
        var interrupted = await harness.Review(ApprovedTags());
        Assert.Equal(MediaJobState.Interrupted, interrupted.State);
        Assert.Equal(reason, interrupted.Diagnostic);
        Assert.True(interrupted.DiscRuntimeUnbound);
        Assert.Equal(OpticalHarness.Encoding, interrupted.Encoding);
        Assert.Empty(harness.Disc.Ranges);
        Assert.Empty(harness.Worker.Requests);
        harness.Reopen();
        harness.Worker.DiscoveryFault = "";
        var resumed = Success(await harness.Send(new RunReviewedMediaJob(interrupted.JobId, interrupted.Revision)));
        Assert.Equal(interrupted.JobId, resumed.JobId);
        Assert.Equal(interrupted.Encoding, resumed.Encoding);
        Assert.Equal(MediaJobState.Published, resumed.State);
        Assert.False(resumed.DiscRuntimeUnbound);
        Assert.Equal(2, resumed.Published.Length);
    }

    [Fact]
    public async Task InterruptedRipRejectsConflictingPublishedOutput()
    {
        using var harness = new OpticalHarness("Linux");
        var review = await harness.Review(ApprovedTags());
        harness.Disc.Fault = "interrupt";
        var stopped = Success(await harness.Send(new RunReviewedMediaJob(review.JobId, review.Revision)));
        var verified = Assert.Single(stopped.StagedDiscFiles);
        var staged = await File.ReadAllBytesAsync(verified.StagedPath, TestContext.Current.CancellationToken);
        var occupied = staged.Append((byte)64).ToArray();
        Directory.CreateDirectory(Path.GetDirectoryName(verified.Output.Path)!);
        await File.WriteAllBytesAsync(verified.Output.Path, occupied, TestContext.Current.CancellationToken);
        harness.Reopen();
        var outcome = Assert.IsType<Outcome<MediaJob>.Conflict>(
            await harness.Send(new PublishVerifiedDiscTracks(stopped.JobId, stopped.Revision)));
        Assert.Equal("media-publication-collision", outcome.Code);
        var retained = Success(await harness.Query(new GetMediaJob(stopped.JobId)));
        Assert.Equal(stopped.Revision, retained.Revision);
        Assert.Empty(retained.Published);
        Assert.Equal(verified, Assert.Single(retained.StagedDiscFiles));
        Assert.Equal(staged, await File.ReadAllBytesAsync(verified.StagedPath, TestContext.Current.CancellationToken));
        Assert.Equal(occupied, await File.ReadAllBytesAsync(verified.Output.Path, TestContext.Current.CancellationToken));
        Assert.Empty(Directory.GetFiles(harness.NativeRoot));
    }

    private static ReviewedDiscRipAssertions.Tag[] ApprovedTags(bool reissue = false)
    {
        var album = reissue ? "Open Water (Reissue)" : "Open Water";
        return
        [
            new(1, "Night Drive", ReviewedDiscRipAssertions.Artist, album, ReviewedDiscRipAssertions.Artist),
            new(2, reissue ? "Full Tide (Reissue Mix)" : "Full Tide", ReviewedDiscRipAssertions.Guest, album, ReviewedDiscRipAssertions.Artist)
        ];
    }

    private static T Success<T>(Outcome<T> outcome) => Assert.IsType<Outcome<T>.Success>(outcome).Value;
}
