using System.Security.Cryptography;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaJobs;
using BeetsMan.Testing;
using Xunit;

namespace BeetsMan.Desktop.Tests;

public sealed partial class ReviewedDiscRipBindingTests
{
    /// <summary>Compares the complete durable output, including the metadata dictionary by its values after reopen.</summary>
    private static void VerifyStoredPublication(MediaPublishedFile expected, MediaPublishedFile actual)
    {
        Assert.Equal((expected.Path, expected.Sha256), (actual.Path, actual.Sha256));
        Assert.Equal(expected.Tags with { Additional = null }, actual.Tags with { Additional = null });
        Assert.Equal(expected.Tags.Additional?.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray(),
            actual.Tags.Additional?.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray());
    }

    /// <summary>Checks the durable stage, verified media and destination transfer as separate persisted values.</summary>
    private static void VerifyStoredCheckpoint(PendingMediaPublication expected, PendingMediaPublication actual)
    {
        Assert.Equal(expected.StagedPath, actual.StagedPath);
        Assert.Equal(expected.DiscTransfer, actual.DiscTransfer);
        VerifyStoredPublication(expected.Output, actual.Output);
    }

    /// <summary>Checks the same interrupted-stage oracle against actual directory contents and reopened media.</summary>
    private static async Task VerifyPrivateStageAsync(IMediaFileWorker worker, MediaJob job, PendingMediaPublication staged,
        string stateDirectory, ReviewedDiscRipAssertions.Tag tags, string expectedPcm)
    {
        var token = TestContext.Current.CancellationToken;
        var destination = Path.GetDirectoryName(staged.Output.Path)!;
        var entries = Directory.Exists(destination)
            ? Directory.EnumerateFileSystemEntries(destination, "*", SearchOption.AllDirectories).ToArray() : [];
        var privateDirectory = Path.Combine(stateDirectory, "media-jobs", job.JobId.ToString("N"));
        var current = Success(await worker.InspectFileAsync(job.Runtime, staged.StagedPath, token));
        var audio = Success(await worker.ReadAudioDigestAsync(job.Runtime, staged.StagedPath, Assert.Single(current.Streams).Index,
            decoded: true, token));
        var actual = current.Tags;
        var digest = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(staged.StagedPath, token)));
        ReviewedDiscRipRecoveryAssertions.VerifyUnapprovedStaging(new(entries,
            string.Equals(Path.GetDirectoryName(staged.StagedPath), privateDirectory, StringComparison.Ordinal), digest, audio,
            new(actual.TrackNumber!.Value, actual.Title!, actual.Artist!, actual.Album!, actual.AlbumArtist!)),
            tags, staged.Output.Sha256, expectedPcm);
    }

    /// <summary>Recovers the owned effect across volumes before copy, just before rename, and after rename.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind retain exact bytes and publication admission through interruption.</remarks>
    [Theory]
    [InlineData("before-rename")]
    [InlineData("after-transfer-checkpoint")]
    [InlineData("after-rename")]
    public async Task OpticalTransferReopensAfterEachPublicationCheckpoint(string boundary)
    {
        var secondaryVolume = Environment.GetEnvironmentVariable("BEETSMAN_TEST_OPTICAL_SECOND_VOLUME");
        using var fixture = new PublicationCollisionFixture(secondaryVolume);
        var tags = ApprovedTags();
        var interrupted = await fixture.CapturePartialAsync(tags);
        var stage = Assert.Single(interrupted.StagedDiscFiles);
        var token = TestContext.Current.CancellationToken;
        var bytes = await File.ReadAllBytesAsync(stage.StagedPath, token);
        await VerifyPrivateStageAsync(fixture.Worker.Real, interrupted, stage, fixture.StateDirectory, tags[0], fixture.Disc.SourceDigests[0]);

        await fixture.PublishToCheckpointAsync(interrupted, boundary);
        fixture.Reopen();
        var reopened = await fixture.ReadAsync(interrupted.JobId);
        Assert.True(reopened.DiscPublicationApproved);
        Assert.Empty(reopened.Published);
        var pending = Assert.IsType<PendingMediaPublication>(reopened.PendingPublication);
        Assert.Equal(stage.StagedPath, pending.StagedPath);
        VerifyStoredPublication(stage.Output, pending.Output);
        var copyInPlace = boundary == "after-transfer-checkpoint";
        var alreadyMoved = boundary == "after-rename";
        Assert.Equal(alreadyMoved, File.Exists(stage.Output.Path));
        if (boundary == "before-rename")
        {
            Assert.Null(pending.DiscTransfer);
            Assert.Empty(Directory.EnumerateFileSystemEntries(fixture.PublishedDirectory));
        }
        else
        {
            var transfer = Assert.IsType<DiscPublicationTransfer>(pending.DiscTransfer);
            Assert.Equal(fixture.PublishedDirectory, Path.GetDirectoryName(transfer.Path));
            Assert.False(File.Exists(transfer.Path));
            Assert.Equal((transfer.Path, transfer.BirthIdentity, stage.Output.Sha256), fixture.CapturedCandidate);
            if (copyInPlace)
            {
                Assert.Equal(bytes, await File.ReadAllBytesAsync(stage.StagedPath, token));
                Assert.Empty(Directory.EnumerateFileSystemEntries(fixture.PublishedDirectory));
            }
            else
            {
                Assert.Equal(bytes, await File.ReadAllBytesAsync(stage.Output.Path, token));
                Assert.Equal(stage.Output.Path, Assert.Single(Directory.EnumerateFileSystemEntries(fixture.PublishedDirectory)));
            }
        }

        var outcome = Success(await fixture.Send(new PublishVerifiedDiscTracks(reopened.JobId, reopened.Revision)));
        Assert.Equal(MediaJobState.Published, outcome.State);
        VerifyStoredPublication(stage.Output, Assert.Single(outcome.Published));
        Assert.Equal(stage.Output.Path, Assert.Single(Directory.EnumerateFileSystemEntries(fixture.PublishedDirectory)));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(stage.Output.Path, token));
        Assert.False(File.Exists(stage.StagedPath));
        fixture.Reopen();
        var replay = Success(await fixture.Send(new PublishVerifiedDiscTracks(outcome.JobId, outcome.Revision)));
        Assert.Equal(outcome.Revision, replay.Revision);
        VerifyStoredPublication(Assert.Single(outcome.Published), Assert.Single(replay.Published));
        var handoff = Success(await fixture.Send(new PrepareMediaJobImport(replay.JobId, replay.Revision)));
        VerifyStoredPublication(Assert.Single(replay.Published), Assert.Single(handoff.Files));
        Assert.Single(fixture.Worker.Requests);
    }

    /// <summary>Rejects a competing final file with identical bytes on each side of the owned rename.</summary>
    /// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract requires durable ownership in addition to byte equality.</remarks>
    [Theory]
    [InlineData("after-transfer-checkpoint", "media-publication-collision")]
    [InlineData("after-rename", "media-publication-changed")]
    public async Task OpticalTransferRejectsSameByteCompetingFinal(string boundary, string expectedCode)
    {
        using var fixture = new PublicationCollisionFixture();
        var interrupted = await fixture.CapturePartialAsync(ApprovedTags());
        var stage = Assert.Single(interrupted.StagedDiscFiles);
        var token = TestContext.Current.CancellationToken;
        var bytes = await File.ReadAllBytesAsync(stage.StagedPath, token);
        await fixture.PublishToCheckpointAsync(interrupted, boundary);
        fixture.Reopen();
        var pending = await fixture.ReadAsync(interrupted.JobId);
        var transfer = Assert.IsType<DiscPublicationTransfer>(pending.PendingPublication?.DiscTransfer);
        var alreadyMoved = File.Exists(stage.Output.Path);
        var witness = Path.ChangeExtension(fixture.ReviewWitness, ".original");
        if (alreadyMoved)
            File.Move(stage.Output.Path, witness);
        await using (var newOwner = new FileStream(stage.Output.Path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await newOwner.WriteAsync(bytes, token);

        var rejection = Assert.IsType<Outcome<MediaJob>.Conflict>(
            await fixture.Send(new PublishVerifiedDiscTracks(pending.JobId, pending.Revision)));
        Assert.Equal(expectedCode, rejection.Code);
        var after = await fixture.ReadAsync(pending.JobId);
        Assert.Equal(pending.Revision, after.Revision);
        VerifyStoredCheckpoint(pending.PendingPublication!, Assert.IsType<PendingMediaPublication>(after.PendingPublication));
        Assert.Empty(after.Published);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(stage.Output.Path, token));
        if (alreadyMoved)
        {
            Assert.Equal(bytes, await File.ReadAllBytesAsync(witness, token));
            Assert.False(File.Exists(transfer.Path));
        }
        else
        {
            Assert.False(File.Exists(transfer.Path));
            Assert.Equal((transfer.Path, transfer.BirthIdentity, stage.Output.Sha256), fixture.CapturedCandidate);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(stage.StagedPath, token));
        }
    }

    /// <summary>Plants a competing final path after application prechecks and lets the native rename resolve the race.</summary>
    [Fact]
    public async Task OpticalTransferDoesNotReplaceFinalCreatedAtNativeRenameBoundary()
    {
        using var fixture = new PublicationCollisionFixture();
        var staged = await fixture.CapturePartialAsync(ApprovedTags());
        var entry = Assert.Single(staged.StagedDiscFiles);
        var token = TestContext.Current.CancellationToken;
        var verified = await File.ReadAllBytesAsync(entry.StagedPath, token);
        var conflicting = new byte[] { 3, 9, 44, 12 };
        fixture.BeforeNativeMove = final =>
        {
            Assert.Equal(entry.Output.Path, final);
            using var created = new FileStream(final, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            created.Write(conflicting);
        };

        var result = Assert.IsType<Outcome<MediaJob>.Conflict>(
            await fixture.Send(new PublishVerifiedDiscTracks(staged.JobId, staged.Revision)));
        Assert.Equal("media-publication-collision", result.Code);
        fixture.Reopen();
        var after = await fixture.ReadAsync(staged.JobId);
        Assert.Empty(after.Published);
        var checkpoint = Assert.IsType<PendingMediaPublication>(after.PendingPublication);
        var transfer = Assert.IsType<DiscPublicationTransfer>(checkpoint.DiscTransfer);
        Assert.Equal(conflicting, await File.ReadAllBytesAsync(entry.Output.Path, token));
        Assert.False(File.Exists(transfer.Path));
        Assert.Equal((transfer.Path, transfer.BirthIdentity, entry.Output.Sha256), fixture.CapturedCandidate);
        Assert.Equal(verified, await File.ReadAllBytesAsync(entry.StagedPath, token));
        Assert.Empty(await fixture.ObserveNativeAsync(after.Runtime));
    }

    /// <summary>Uses real native rename and durable state when Cancel follows an immediate post-rename interruption.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind retain the existing staged file at the exact lost acknowledgment.</remarks>
    [Fact]
    public async Task CancelAfterOwnedRenameRecognizesPublishedFile()
    {
        using var fixture = new PublicationCollisionFixture();
        var stopped = await fixture.CapturePartialAsync(ApprovedTags());
        var stage = Assert.Single(stopped.StagedDiscFiles);
        var token = TestContext.Current.CancellationToken;
        var bytes = await File.ReadAllBytesAsync(stage.StagedPath, token);
        await fixture.PublishToCheckpointAsync(stopped, "immediately-after-rename");
        fixture.Reopen();
        var interrupted = await fixture.ReadAsync(stopped.JobId);
        Assert.Empty(interrupted.Published);
        var pending = Assert.IsType<PendingMediaPublication>(interrupted.PendingPublication);
        var transfer = Assert.IsType<DiscPublicationTransfer>(pending.DiscTransfer);
        var placements = await fixture.ObserveAsync(interrupted.Runtime, stage.StagedPath, stage.Output.Path);
        var privateCopy = File.Exists(stage.StagedPath);
        var consumed = !File.Exists(transfer.Path);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(stage.StagedPath, token));
        Assert.Equal(stage.Output.Path, Assert.Single(Directory.EnumerateFileSystemEntries(fixture.PublishedDirectory)));

        var stale = Assert.IsType<Outcome<MediaJob>.Conflict>(
            await fixture.Send(new CancelMediaJob(interrupted.JobId, interrupted.Revision - 1)));
        Assert.Equal(("media-job-revision-changed", (long?)interrupted.Revision), (stale.Code, stale.ActualRevision));
        Assert.True(File.Exists(stage.StagedPath));

        var result = Success(await fixture.Send(new CancelMediaJob(interrupted.JobId, interrupted.Revision)));
        fixture.Reopen();
        var reopened = await fixture.ReadAsync(result.JobId);
        Assert.Equal((result.Revision, MediaJobState.Cancelled), (reopened.Revision, reopened.State));
        Assert.Null(reopened.PendingPublication);
        VerifyStoredPublication(stage.Output, Assert.Single(reopened.Published));
        var final = await fixture.ObservePublishedAsync(reopened.Runtime, stage.Output.Path);
        var acknowledged = await fixture.ObservePublishedAsync(reopened.Runtime, Assert.Single(reopened.Published).Path);
        var native = await fixture.ObserveNativeAsync(reopened.Runtime);
        ReviewedDiscRipRecoveryAssertions.VerifyCancelAfterOwnedRename(new(privateCopy, consumed,
            reopened.State.ToString().ToLowerInvariant(), acknowledged, [final], native), placements.Staged);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(stage.Output.Path, token));
        Assert.False(File.Exists(stage.StagedPath));
        Assert.Single(fixture.Worker.Requests);
    }

    /// <summary>Refuses to acknowledge an old interrupted final file whose ownership exists only as a byte match.</summary>
    [Fact]
    public async Task OpticalAmbiguousLegacyPublicationRetainsOriginalEvidence()
    {
        using var fixture = new PublicationCollisionFixture();
        var stopped = await fixture.CapturePartialAsync(ApprovedTags());
        var stage = Assert.Single(stopped.StagedDiscFiles);
        var token = TestContext.Current.CancellationToken;
        var bytes = await File.ReadAllBytesAsync(stage.StagedPath, token);
        var oldStagePath = Path.Combine(fixture.PublishedDirectory, Path.GetFileName(stage.StagedPath));
        File.Move(stage.StagedPath, stage.Output.Path);
        await fixture.RewriteCheckpointAsync(stopped, stopped with
        {
            Revision = stopped.Revision + 1,
            DiscPublicationApproved = true,
            PendingPublication = stage with { StagedPath = oldStagePath },
            StagedDiscFiles = []
        });

        fixture.Reopen();
        var preceding = await fixture.ReadAsync(stopped.JobId);
        var resume = Assert.IsType<Outcome<MediaJob>.Conflict>(
            await fixture.Send(new PublishVerifiedDiscTracks(preceding.JobId, preceding.Revision)));
        Assert.Equal("media-publication-changed", resume.Code);
        var cancel = Assert.IsType<Outcome<MediaJob>.DependencyFailure>(
            await fixture.Send(new CancelMediaJob(preceding.JobId, preceding.Revision)));
        Assert.Equal("media-publication-changed", cancel.Code);
        var current = await fixture.ReadAsync(preceding.JobId);
        Assert.Equal(preceding.Revision, current.Revision);
        VerifyStoredCheckpoint(preceding.PendingPublication!, Assert.IsType<PendingMediaPublication>(current.PendingPublication));
        Assert.Empty(current.Published);
        Assert.False(File.Exists(oldStagePath));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(stage.Output.Path, token));
    }

    /// <summary>Recovers the previous staged-path shape while preserving unowned same-byte files.</summary>
    /// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract accepts a verified generated legacy path or refuses the competing path without edits.</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OpticalLegacyStageRequiresAnOwnedPath(bool owned)
    {
        using var fixture = new PublicationCollisionFixture();
        var original = await fixture.CapturePartialAsync(ApprovedTags());
        var stage = Assert.Single(original.StagedDiscFiles);
        var token = TestContext.Current.CancellationToken;
        var bytes = await File.ReadAllBytesAsync(stage.StagedPath, token);
        var legacy = Path.Combine(fixture.PublishedDirectory, owned ? Path.GetFileName(stage.StagedPath) : "unowned.part");
        File.Move(stage.StagedPath, legacy);
        await fixture.RewriteCheckpointAsync(original, original with
        {
            Revision = original.Revision + 1,
            StagedDiscFiles = [stage with { StagedPath = legacy }]
        });
        fixture.Reopen();
        var reopened = await fixture.ReadAsync(original.JobId);
        Assert.Equal(legacy, Assert.Single(reopened.StagedDiscFiles).StagedPath);
        var reply = await fixture.Send(new PublishVerifiedDiscTracks(reopened.JobId, reopened.Revision));
        if (owned)
        {
            var published = Success(reply);
            VerifyStoredPublication(stage.Output, Assert.Single(published.Published));
            Assert.False(File.Exists(legacy));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(stage.Output.Path, token));
        }
        else
        {
            Assert.Equal("media-verified-stage-out-of-scope", Assert.IsType<Outcome<MediaJob>.Conflict>(reply).Code);
            var unchanged = await fixture.ReadAsync(original.JobId);
            Assert.Equal(reopened.Revision, unchanged.Revision);
            Assert.False(unchanged.DiscPublicationApproved);
            Assert.Empty(unchanged.Published);
            Assert.Equal(legacy, Assert.Single(Directory.EnumerateFileSystemEntries(fixture.PublishedDirectory)));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(legacy, token));
        }
    }
}
