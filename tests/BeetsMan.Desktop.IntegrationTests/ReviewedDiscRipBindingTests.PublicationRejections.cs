using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeetsMan.Desktop.Adapters.MediaJobs;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaJobs;
using BeetsMan.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using CollisionKind = BeetsMan.Testing.ReviewedDiscRipRecoveryAssertions.Conflict;
using PublicationBoundary = BeetsMan.Testing.ReviewedDiscRipRecoveryAssertions.Destination;

namespace BeetsMan.Desktop.Tests;

public sealed partial class ReviewedDiscRipBindingTests
{
    private const string JobMarker = "beetsman_test_job";
    private const string ApprovalMarker = "beetsman_test_approval";
    private const string ByteMarker = "beetsman_test_payload";
    private const string OriginalBytesMarker = "reviewed-payload";
    private const string ForeignBytesMarker = "replaced-payload";
    private static readonly Guid CollisionJob = Guid.Parse("6ee08357-e215-4c4e-9533-0e26b056925c");
    private static readonly Guid CollisionApproval = ReviewedDiscRipAssertions.OriginalId;
    private static readonly Guid CompetingJob = Guid.Parse("c83c958f-6e22-4ef3-bf7c-fd41d403367e");
    private static readonly Guid CompetingApproval = Guid.Parse("9fcf18ce-50d0-49b8-a542-d37ca1df67fb");

    /// <summary>Reopens each existing optical collision through actual owner, renderer and producer command boundaries.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc, TR-MEDIAWORKFLOW-ARCH-001#ac-contract and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind keep the accepted collision oracle.</remarks>
    [Theory]
    [InlineData("PublishedReplay", "Job", "before-rename")]
    [InlineData("PublishedReplay", "Approval", "before-rename")]
    [InlineData("PublishedReplay", "Bytes", "before-rename")]
    [InlineData("PublishedReplay", "Job", "after-rename")]
    [InlineData("PublishedReplay", "Approval", "after-rename")]
    [InlineData("PublishedReplay", "Bytes", "after-rename")]
    [InlineData("PublishedHandoff", "Job", "acknowledged")]
    [InlineData("PublishedHandoff", "Approval", "acknowledged")]
    [InlineData("PublishedHandoff", "Bytes", "acknowledged")]
    public async Task ReopenedOpticalPublicationRejectsWrongJobApprovalOrBytes(string destination, string collision, string interruption)
    {
        var boundary = Enum.Parse<PublicationBoundary>(destination);
        var kind = Enum.Parse<CollisionKind>(collision);
        var token = TestContext.Current.CancellationToken;
        using var fixture = new PublicationCollisionFixture();
        var reviewedTags = ApprovedTags();
        var stopped = await fixture.CapturePartialAsync(reviewedTags);
        Assert.Equal("disc-source-changed", stopped.Diagnostic);
        Assert.Empty(stopped.Published);
        var stage = Assert.Single(stopped.StagedDiscFiles);
        await VerifyPrivateStageAsync(fixture.Worker.Real, stopped, stage, fixture.StateDirectory, reviewedTags[0], fixture.Disc.SourceDigests[0]);
        var reviewedBytes = await File.ReadAllBytesAsync(stage.StagedPath, token);
        await File.WriteAllBytesAsync(fixture.ReviewWitness, reviewedBytes, token);
        Assert.False(File.Exists(stage.Output.Path));

        await fixture.PublishToCheckpointAsync(stopped, interruption);
        fixture.Reopen();
        var current = await fixture.ReadAsync(CollisionJob);
        var retainsStage = string.Equals(interruption, "before-rename", StringComparison.Ordinal);
        Assert.Equal(retainsStage, File.Exists(stage.StagedPath));
        if (boundary == PublicationBoundary.PublishedReplay)
        {
            Assert.True(current.DiscPublicationApproved);
            Assert.Equal(stage.Output.Sha256, current.PendingPublication?.Output.Sha256);
            Assert.Equal(stage.StagedPath, current.PendingPublication?.StagedPath);
            Assert.Empty(current.Published);
        }
        else
        {
            Assert.Equal(MediaJobState.Published, current.State);
            Assert.Null(current.PendingPublication);
            Assert.Equal(stage.Output.Sha256, Assert.Single(current.Published).Sha256);
        }
        if (!retainsStage)
            Assert.Equal(reviewedBytes, await File.ReadAllBytesAsync(stage.Output.Path, token));

        var occupyingBytes = CompetingBytes(reviewedBytes, kind);
        await File.WriteAllBytesAsync(stage.Output.Path, occupyingBytes, token);
        var witnessPath = retainsStage ? stage.StagedPath : fixture.ReviewWitness;
        var before = await fixture.ObserveAsync(current.Runtime, witnessPath, stage.Output.Path);
        Assert.Equal(stage.Output.Sha256, before.Staged.FileSha256);
        var beforeState = JsonSerializer.Serialize(current);
        var lastWriteTime = File.GetLastWriteTimeUtc(stage.Output.Path);
        var discRanges = fixture.Disc.Ranges.ToArray();
        var encodes = fixture.Worker.Requests.ToArray();

        var rejection = await fixture.RejectAsync(boundary, kind, current,
            retainsStage ? "media-publication-collision" : "media-publication-changed");
        fixture.Reopen();
        var after = await fixture.ReadAsync(CollisionJob);
        Assert.Equal(beforeState, JsonSerializer.Serialize(after));
        Assert.Equal(retainsStage, File.Exists(stage.StagedPath));
        Assert.Equal(lastWriteTime, File.GetLastWriteTimeUtc(stage.Output.Path));
        Assert.Equal(reviewedBytes, await File.ReadAllBytesAsync(fixture.ReviewWitness, token));
        Assert.Equal(occupyingBytes, await File.ReadAllBytesAsync(stage.Output.Path, token));
        Assert.Equal(discRanges, fixture.Disc.Ranges);
        Assert.Equal(encodes, fixture.Worker.Requests);
        Assert.Equal(0, fixture.RejectedWriteAttempts);

        // The shared oracle names its pre-publication witness Staged. After a real rename it is historical, not a live stage.
        var afterFiles = retainsStage
            ? await fixture.ObserveAsync(after.Runtime, stage.StagedPath, stage.Output.Path)
            : before with { Published = [await fixture.ObservePublishedAsync(after.Runtime, stage.Output.Path)] };
        ReviewedDiscRipRecoveryAssertions.VerifyCollision(new(ToWitness(current, before.Staged), ToWitness(after, afterFiles.Staged),
            before, afterFiles, false, [rejection]), boundary, kind, reviewedTags[0], fixture.Disc.SourceDigests[0]);
    }

    private static ReviewedDiscRipRecoveryAssertions.Job ToWitness(MediaJob job, ReviewedDiscRipRecoveryAssertions.OwnedFile stage) =>
        new(job.JobId, Guid.Parse(Assert.IsType<DiscMetadataSelection>(job.Disc?.Metadata).CandidateId), job.State.ToString(),
            job.Published.IsEmpty ? null : stage, null);

    private static byte[] CompetingBytes(byte[] source, CollisionKind kind)
    {
        var (before, after) = kind switch
        {
            CollisionKind.Job => (CollisionJob.ToString("D"), CompetingJob.ToString("D")),
            CollisionKind.Approval => (CollisionApproval.ToString("D"), CompetingApproval.ToString("D")),
            _ => (OriginalBytesMarker, ForeignBytesMarker)
        };
        var expected = Encoding.ASCII.GetBytes(before);
        var replacement = Encoding.ASCII.GetBytes(after);
        var bytes = source.ToArray();
        var offset = bytes.AsSpan().IndexOf(expected);
        Assert.True(offset >= 0 && replacement.Length == expected.Length, "Find the independently encoded fixture marker in the FLAC bytes.");
        Assert.Equal(-1, bytes.AsSpan(offset + expected.Length).IndexOf(expected));
        replacement.CopyTo(bytes, offset);
        return bytes;
    }

    private sealed class PublicationCollisionFixture : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("beets-optical-publication-collision-");
        private readonly string native;
        private readonly string publishing;
        private readonly bool separateTempRoot;
        private readonly ObservedPublicationFiles publicationFiles = new();
        private readonly PublicationTestLogger publicationLog = new();
        private LiteDbDesktopPlaylistStore store = null!;
        private PublicationRepository owner = null!;
        private RequestDispatcher routes = null!;

        internal PublicationCollisionFixture(string? secondVolume = null)
        {
            native = root.CreateSubdirectory("native").FullName;
            separateTempRoot = secondVolume is not null;
            publishing = secondVolume is null
                ? root.CreateSubdirectory("publishing").FullName
                : Directory.CreateDirectory(Path.Combine(secondVolume, $"beets-optical-destination-{Guid.NewGuid():N}")).FullName;
            ReviewWitness = Path.Combine(root.CreateSubdirectory("observer").FullName, "reviewed.flac");
            OpenStore(allowCreate: true);
        }

        internal PortableDisc Disc { get; } = new("/dev/sr0");
        internal ObservedWorker Worker { get; } = new();
        internal string ReviewWitness { get; }
        internal string StateDirectory => root.FullName;
        internal string PublishedDirectory => publishing;
        internal int RejectedWriteAttempts { get; private set; }
        internal Action<string>? BeforeNativeMove { set => publicationFiles.BeforeMove = value; }
        internal Action<string>? AfterNativeMove { set => publicationFiles.AfterMove = value; }
        internal Action<string>? BeforePublicationReceipt { set => owner.BeforePublicationReceipt = value; }
        internal int NativeRenames => publicationFiles.CompletedMoves;
        internal int RepositoryWrites => owner.WriteAttempts;
        internal (string Reservation, string Birth, string Digest)? CapturedCandidate => publicationFiles.CapturedCandidate;
        internal Action<IDiscPublicationCandidate, string, string>? InspectProtectedCommit { set => publicationFiles.InspectCandidate = value; }
        internal Action? BeforeCandidateCreate { set => publicationFiles.BeforeCreate = value; }
        internal Action<string>? BeforePrivateCleanup { set => publicationFiles.BeforeRemove = value; }
        internal int LoggedWarnings => publicationLog.Messages.Count;
        internal bool WarnedHardLinkCleanup => publicationLog.WarnedHardLinkCleanup;
        internal bool HasCleanupWarning => publicationLog.Messages.Any(message => message.Contains("after publication", StringComparison.Ordinal));
        internal string StagedAtCommit => owner.OrphanedStage ?? throw new InvalidOperationException("The fixture has no pending optical stage.");
        internal void ClearCheckpointInterruption() => owner.Interruption = "";

        internal async Task<MediaJob> CapturePartialAsync(ReviewedDiscRipAssertions.Tag[] tags)
        {
            var review = await ReviewDiscAsync(tags);
            Disc.Fault = "interrupt";
            return Success(await Send(new RunReviewedMediaJob(review.JobId, review.Revision)));
        }

        internal async Task<MediaJob> CaptureAllBeforeReservationAsync(ReviewedDiscRipAssertions.Tag[] tags)
        {
            var review = await ReviewDiscAsync(tags);
            owner.Interruption = "before-first-reservation";
            var result = Success(await Send(new RunReviewedMediaJob(review.JobId, review.Revision)));
            Assert.True(result.DiscPublicationApproved);
            Assert.Null(result.PendingPublication);
            Assert.Equal(2, result.StagedDiscFiles.Length);
            owner.Interruption = "";
            return result;
        }

        internal async Task<MediaJob> ReviewDiscAsync(ReviewedDiscRipAssertions.Tag[] tags)
        {
            // These metadata fields belong to the two test-owned fixtures. They do not define a codec or product tag contract.
            var markers = ImmutableDictionary<string, string>.Empty
                .Add(JobMarker, CollisionJob.ToString("D"))
                .Add(ApprovalMarker, CollisionApproval.ToString("D"))
                .Add(ByteMarker, OriginalBytesMarker);
            var assignments = tags.Select(tag => new DiscTrackAssignment(tag.Number,
                Path.Combine(publishing, ReviewedDiscRipAssertions.FileName(tag)), ConvertTags(tag) with { Additional = markers }));
            return Success(await Send(new ReviewAudioDiscRip(Disc.DeviceId, Disc.Layout.LayoutDigest, [.. assignments],
                OpticalHarness.Encoding, OpticalHarness.ImportTarget, new("musicbrainz", CollisionApproval.ToString("D"))), CollisionJob));
        }

        internal async Task PublishToCheckpointAsync(MediaJob stopped, string interruption)
        {
            owner.Interruption = interruption;
            publicationFiles.InterruptAfterRename = string.Equals(interruption, "immediately-after-rename", StringComparison.Ordinal);
            var reply = await Send(new PublishVerifiedDiscTracks(stopped.JobId, stopped.Revision), CollisionApproval);
            if (string.Equals(interruption, "acknowledged", StringComparison.Ordinal))
                Assert.Equal(MediaJobState.Published, Success(reply).State);
            else
                Assert.Equal("media-publication-unavailable", Assert.IsType<Outcome<MediaJob>.DependencyFailure>(reply).Code);
        }

        internal async Task<string> RejectAsync(PublicationBoundary boundary, CollisionKind kind, MediaJob current, string expectedCode)
        {
            var job = kind == CollisionKind.Job ? CompetingJob : current.JobId;
            var revision = kind == CollisionKind.Approval ? current.Revision - 1 : current.Revision;
            if (boundary == PublicationBoundary.PublishedReplay)
            {
                await VerifyStaleScopeAsync(new PublishVerifiedDiscTracks(job, revision), kind, current.Revision);
                var replay = await Send(new PublishVerifiedDiscTracks(current.JobId, current.Revision));
                Assert.Equal(expectedCode, Assert.IsType<Outcome<MediaJob>.Conflict>(replay).Code);
            }
            else
            {
                await VerifyStaleScopeAsync(new PrepareMediaJobImport(job, revision), kind, current.Revision);
                var handoff = await Send(new PrepareMediaJobImport(current.JobId, current.Revision));
                Assert.Equal(expectedCode, Assert.IsType<Outcome<MediaImportDraft>.Conflict>(handoff).Code);
            }
            RejectedWriteAttempts = owner.WriteAttempts;
            return boundary == PublicationBoundary.PublishedReplay ? "refuse:published-collision" : "refuse:published-identity";
        }

        private async Task VerifyStaleScopeAsync<T>(ICommand<T> command, CollisionKind kind, long revision)
        {
            if (kind == CollisionKind.Job)
            {
                var reply = Assert.IsType<Outcome<T>.Invalid>(await Send(command));
                Assert.Equal("media-job-not-found", Assert.Single(reply.Issues).Code);
            }
            else if (kind == CollisionKind.Approval)
            {
                var reply = Assert.IsType<Outcome<T>.Conflict>(await Send(command));
                Assert.Equal(("media-job-revision-changed", (long?)revision), (reply.Code, reply.ActualRevision));
            }
        }

        internal async Task<ReviewedDiscRipRecoveryAssertions.Placement> ObserveAsync(MediaRuntime runtime, string witnessedStage, string target)
        {
            var staged = await ObserveFileAsync(runtime, witnessedStage);
            return new(staged, [await ObservePublishedAsync(runtime, target)], []);
        }

        internal Task<ReviewedDiscRipRecoveryAssertions.OwnedFile[]> ObserveNativeAsync(MediaRuntime runtime) =>
            Task.WhenAll(Directory.EnumerateFiles(native, "*", SearchOption.AllDirectories)
                .Select(path => ObserveFileAsync(runtime, path)));

        internal Task<ReviewedDiscRipRecoveryAssertions.OwnedFile> ObservePublishedAsync(MediaRuntime runtime, string target)
        {
            Assert.Empty(Directory.EnumerateFiles(native, "*", SearchOption.AllDirectories));
            return ObserveFileAsync(runtime, target);
        }

        private async Task<ReviewedDiscRipRecoveryAssertions.OwnedFile> ObserveFileAsync(MediaRuntime runtime, string path)
        {
            var token = TestContext.Current.CancellationToken;
            var observed = Success(await Worker.Real.InspectFileAsync(runtime, path, token));
            var tags = observed.Tags;
            var extra = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(tags.Additional);
            var signal = Success(await Worker.Real.ReadAudioDigestAsync(runtime, path, Assert.Single(observed.Streams).Index, decoded: true, token));
            return new(Guid.Parse(extra[JobMarker]), Guid.Parse(extra[ApprovalMarker]),
                new(tags.TrackNumber!.Value, tags.Title!, tags.Artist!, tags.Album!, tags.AlbumArtist!), signal, observed.Sha256);
        }

        internal async Task RewriteCheckpointAsync(MediaJob before, MediaJob after)
        {
            Assert.Equal(before.Revision + 1, after.Revision);
            Assert.True(Success(await ((IMediaJobRepository)store).AdvanceAsync(after, before.Revision,
                TestContext.Current.CancellationToken)));
        }

        internal async Task<MediaJob> ReadAsync(Guid job) =>
            Assert.IsType<MediaJob>(Success(await ((IMediaJobRepository)store).ReadAsync(job, TestContext.Current.CancellationToken)));

        internal void Reopen()
        {
            store.Dispose();
            OpenStore(allowCreate: false);
        }

        private void OpenStore(bool allowCreate)
        {
            store = LiteDbDesktopPlaylistStore.Open(Path.Combine(root.FullName, "desktop.db"), allowCreate, standalone: true);
            owner = new(store);
            var builder = new RequestDispatcher.Builder();
            new MediaJobCoordinator(Disc, Worker, owner, new ReviewProvider(), root.FullName, publicationLog, publicationFiles).Register(builder);
            routes = builder.Build(typeof(ReviewAudioDiscRip), typeof(RunReviewedMediaJob), typeof(PublishVerifiedDiscTracks), typeof(PrepareMediaJobImport), typeof(CancelMediaJob));
        }

        internal Task<Outcome<T>> Send<T>(ICommand<T> command, Guid? operationId = null) =>
            routes.SendAsync(command, new(new(Guid.NewGuid(), OpticalHarness.Listener), operationId ?? Guid.NewGuid()),
                TestContext.Current.CancellationToken);

        public void Dispose()
        {
            store.Dispose();
            if (separateTempRoot)
                Directory.Delete(publishing, recursive: true);
            root.Delete(recursive: true);
        }
    }

    private sealed class PublicationTestLogger : Microsoft.Extensions.Logging.ILogger
    {
        internal List<string> Messages { get; } = [];
        internal bool WarnedHardLinkCleanup { get; private set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel != Microsoft.Extensions.Logging.LogLevel.Warning)
                return;
            var message = formatter(state, exception);
            Messages.Add(message);
            if (exception is InvalidDataException { Message: HardLinkIdentityMessage } &&
                message.Contains("after publication", StringComparison.Ordinal))
                WarnedHardLinkCleanup = true;
        }
    }

    private sealed class ObservedPublicationFiles : IDiscPublicationFiles
    {
        private readonly NativeDiscPublicationFiles actual = new();
        internal bool InterruptAfterRename { get; set; }
        internal Action<string>? BeforeMove { get; set; }
        internal Action<string>? AfterMove { get; set; }
        internal Action<string>? BeforeRemove { get; set; }
        internal Action? BeforeCreate { get; set; }
        internal Action<IDiscPublicationCandidate, string, string>? InspectCandidate { get; set; }
        internal (string Reservation, string Birth, string Digest)? CapturedCandidate { get; private set; }
        private int completedMoves;
        internal int CompletedMoves => Volatile.Read(ref completedMoves);

        public FileStream? OpenExisting(string path) => actual.OpenExisting(path);

        public string ReadIdentity(FileStream file) => actual.ReadIdentity(file);

        public bool TryRemoveOwned(string path, string expectedIdentity)
        {
            BeforeRemove?.Invoke(path);
            return actual.TryRemoveOwned(path, expectedIdentity);
        }

        public IDiscPublicationCandidate CreateCandidate(string destination, string reservation)
        {
            BeforeCreate?.Invoke();
            return new ObservedCandidate(this, actual.CreateCandidate(destination, reservation), destination, reservation);
        }

        private sealed class ObservedCandidate(ObservedPublicationFiles observation, IDiscPublicationCandidate actual,
            string destination, string reservation) : IDiscPublicationCandidate
        {
            public FileStream Content => actual.Content;
            public string ReadIdentity()
            {
                var birth = actual.ReadIdentity();
                var file = actual.Content;
                var position = file.Position;
                file.Position = 0;
                var digest = Convert.ToHexString(SHA256.HashData(file));
                file.Position = position;
                observation.CapturedCandidate = (reservation, birth, digest);
                return birth;
            }

            public bool TryCommitNoReplace(CancellationToken cancellationToken)
            {
                observation.InspectCandidate?.Invoke(actual, destination, reservation);
                observation.BeforeMove?.Invoke(destination);
                var moved = actual.TryCommitNoReplace(cancellationToken);
                if (moved)
                {
                    Interlocked.Increment(ref observation.completedMoves);
                    observation.AfterMove?.Invoke(destination);
                }
                if (moved && observation.InterruptAfterRename)
                {
                    observation.InterruptAfterRename = false;
                    throw new IOException("Fixture interrupted immediately after the native commit.");
                }
                return moved;
            }

            public void Dispose() => actual.Dispose();
        }
    }

    private sealed class PublicationRepository(IMediaJobRepository durable) : IMediaJobRepository
    {
        internal string Interruption { get; set; } = "";
        internal Action<string>? BeforePublicationReceipt { get; set; }
        internal int WriteAttempts { get; private set; }
        internal string? OrphanedStage { get; private set; }

        public Task<Outcome<MediaJob?>> ReadAsync(Guid jobId, CancellationToken cancellationToken) => durable.ReadAsync(jobId, cancellationToken);

        public Task<Outcome<ImmutableArray<MediaJob>>> ListAsync(CancellationToken cancellationToken) => durable.ListAsync(cancellationToken);

        public Task<Outcome<bool>> AddAsync(MediaJob job, CancellationToken cancellationToken) => durable.AddAsync(job, cancellationToken);

        /// <remarks>2026-12-16: TEST-MEDIAWORKFLOW-001#ac-mock-then-bind observes the first owned output after native handles close and before the durable receipt.</remarks>
        public async Task<Outcome<bool>> AdvanceAsync(MediaJob job, long expectedRevision, CancellationToken cancellationToken)
        {
            WriteAttempts++;
            if (job.PendingPublication is { } prepared)
                OrphanedStage = prepared.StagedPath;
            if (Interruption == "before-first-reservation" && job.PendingPublication is not null)
                throw new IOException("Fixture stops after full capture approval but before a publication reservation.");
            if (job.PendingPublication is null && !job.Published.IsEmpty)
            {
                var observe = BeforePublicationReceipt;
                BeforePublicationReceipt = null;
                observe?.Invoke(job.Published[^1].Path);
                if (string.Equals(Interruption, "after-rename", StringComparison.Ordinal))
                {
                    File.Delete(OrphanedStage ?? throw new InvalidOperationException("The fixture has no private stage to discard."));
                    throw new IOException("Fixture loses the publication acknowledgment after commit.");
                }
            }
            var outcome = await durable.AdvanceAsync(job, expectedRevision, cancellationToken);
            if (job.PendingPublication is { } pending && outcome is Outcome<bool>.Success { Value: true } &&
                (string.Equals(Interruption, "before-rename", StringComparison.Ordinal) && pending.DiscTransfer is null ||
                    string.Equals(Interruption, "after-transfer-checkpoint", StringComparison.Ordinal) && pending.DiscTransfer is not null))
                throw new IOException("Fixture stops after durable reservation and before rename.");
            return outcome;
        }
    }
}
