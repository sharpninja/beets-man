using System.Collections.Immutable;
using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.MediaJobs;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaJobs;
using BeetsMan.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BeetsMan.Desktop.Tests;

public sealed partial class ReviewedDiscRipBindingTests
{
    /// <summary>Runs disc review, active cancellation, a fresh verified rip, and native intake preparation.</summary>
    /// <remarks>2026-12-28: Bind the same publication checks to a mounted CD-DA image for FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind.</remarks>
    [Fact]
    public async Task ReviewedDiscCancellationAndPublicationMatchSourceSectors()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-optical-reviewed-drive-");
        try
        {
            var device = Environment.GetEnvironmentVariable("BEETSMAN_TEST_VIRTUAL_CD_DEVICE");
            var source = Environment.GetEnvironmentVariable("BEETSMAN_TEST_VIRTUAL_CD_BIN");
            var actualDrive = device is not null || source is not null;
            if (actualDrive)
            {
                Assert.True(OperatingSystem.IsLinux());
                Assert.NotNull(device);
                Assert.NotNull(source);
                Assert.True(Path.IsPathFullyQualified(source));
            }
            var portable = new PortableDisc("fixture-cd");
            var drive = device ?? portable.DeviceId;
            var reader = new ObservedDiscRead(actualDrive ? new LinuxAudioDiscReader() : portable);
            var worker = new ObservedWorker();
            var metadata = new ReviewProvider();
            using var store = LiteDbDesktopPlaylistStore.Open(Path.Combine(root.FullName, "desktop.db"), true, standalone: true);
            var routes = new RequestDispatcher.Builder();
            new MediaJobCoordinator(reader, worker, store, metadata, root.FullName, NullLogger.Instance,
                new NativeDiscPublicationFiles()).Register(routes);
            var router = routes.Build();
            var request = new RequestContext(Guid.NewGuid(), OpticalHarness.Listener);
            var devices = Success(await router.QueryAsync(new GetAudioDiscDevices(), request, token));
            _ = Assert.Single(devices, item => string.Equals(item.DeviceId, drive, StringComparison.Ordinal));
            var layout = Success(await router.QueryAsync(new InspectAudioDisc(drive), request, token));
            Assert.All(layout.Tracks, track => Assert.True(track.IsAudio));
            Assert.Equal(actualDrive ? 1 : 2, layout.Tracks.Length);
            string[] expected;
            if (source is not null)
            {
                await using var file = File.OpenRead(source);
                Assert.Equal(file.Length, (layout.LeadOutSector - layout.Tracks[0].StartSector) * 2352L);
                expected = [Convert.ToHexString(await SHA256.HashDataAsync(file, token))];
            }
            else
            {
                expected = portable.SourceDigests;
            }

            var tags = ApprovedTags().Take(layout.Tracks.Length).ToArray();
            var output = root.CreateSubdirectory("publishing");
            var review = new ReviewAudioDiscRip(drive, layout.LayoutDigest, [.. tags.Select(tag =>
                new DiscTrackAssignment(tag.Number, Path.Combine(output.FullName, ReviewedDiscRipAssertions.FileName(tag)), ConvertTags(tag)))],
                OpticalHarness.Encoding, OpticalHarness.ImportTarget);
            var reviewed = Success(await Send(review));
            Assert.Empty(output.EnumerateFileSystemInfos());
            reader.ArmPause();
            var capturing = Send(new RunReviewedMediaJob(reviewed.JobId, reviewed.Revision));
            try
            {
                await reader.FirstAudio.WaitAsync(TimeSpan.FromSeconds(30), token);
                var running = Success(await router.QueryAsync(new GetMediaJob(reviewed.JobId), request, token));
                Assert.Equal(MediaJobState.Running, running.State);
                Assert.Empty(running.Published);
                var cancelled = Success(await Send(new CancelMediaJob(running.JobId, running.Revision)));
                var settled = Success(await capturing);
                Assert.Equal(MediaJobState.Cancelled, cancelled.State);
                Assert.Equal(cancelled.Revision, settled.Revision);
                Assert.Empty(cancelled.Published);
                Assert.Empty(output.EnumerateFileSystemInfos());
            }
            finally
            {
                reader.Release();
                await capturing;
            }

            var retry = Success(await Send(review));
            Assert.NotEqual(reviewed.JobId, retry.JobId);
            var published = Success(await Send(new RunReviewedMediaJob(retry.JobId, retry.Revision)));
            Assert.Equal(MediaJobState.Published, published.State);
            Assert.Equal(tags.Length, published.Published.Length);
            foreach (var file in published.Published)
            {
                var index = Array.FindIndex(tags, tag => tag.Number == file.Tags.TrackNumber);
                Assert.True(index >= 0);
                await VerifyReviewedDiscFileAsync(worker.Real, published, file, tags[index], expected[index]);
            }
            var intake = Success(await Send(new PrepareMediaJobImport(published.JobId, published.Revision)));
            Assert.Equal(OpticalHarness.ImportTarget, intake.Target);
            Assert.True(published.Published.SequenceEqual(intake.Files));
            Assert.Equal(reader.Opened, reader.Closed);
            Assert.Empty(metadata.Requests);
            if (source is not null)
            {
                await using var file = File.OpenRead(source);
                Assert.Equal(expected[0], Convert.ToHexString(await SHA256.HashDataAsync(file, token)));
                TestContext.Current.TestOutputHelper?.WriteLine(
                    $"Mounted CD-DA {drive}; {layout.Tracks.Length} track, {file.Length / 2352} sectors, layout {layout.LayoutDigest}, decoded PCM {expected[0]}, reviewed tags and intake matched.");
            }

            Task<Outcome<T>> Send<T>(ICommand<T> command) => router.SendAsync(command, new(request, Guid.NewGuid()), token);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    /// <summary>Pauses after reading the first real block so the application can cancel the active run.</summary>
    /// <remarks>2026-12-28: Keep media access in the actual drive adapter for TEST-MEDIAWORKFLOW-001#ac-mock-then-bind.</remarks>
    private sealed class ObservedDiscRead(IAudioDiscReader reader) : IAudioDiscReader
    {
        private readonly TaskCompletionSource firstAudio = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int pause;

        internal int Opened { get; private set; }
        internal int Closed { get; private set; }
        internal Task FirstAudio => firstAudio.Task;
        internal void ArmPause() => Interlocked.Exchange(ref pause, 1);
        internal void Release() => release.TrySetResult();

        /// <inheritdoc />
        public ValueTask<ImmutableArray<AudioDiscDevice>> ListAsync(CancellationToken token) => reader.ListAsync(token);

        /// <inheritdoc />
        public async ValueTask<Outcome<IAudioDiscSession>> OpenAsync(string deviceId, CancellationToken token)
        {
            var opened = await reader.OpenAsync(deviceId, token);
            if (opened is not Outcome<IAudioDiscSession>.Success { Value: var session })
                return opened;
            Opened++;
            return new Outcome<IAudioDiscSession>.Success(new Session(session, this));
        }

        private sealed class Session(IAudioDiscSession inner, ObservedDiscRead owner) : IAudioDiscSession
        {
            /// <inheritdoc />
            public AudioDiscLayout Layout => inner.Layout;

            /// <inheritdoc />
            public async ValueTask<Outcome<ReadOnlyMemory<byte>>> ReadAudioAsync(int firstSector, int sectorCount, CancellationToken token)
            {
                var result = await inner.ReadAudioAsync(firstSector, sectorCount, token);
                if (result is Outcome<ReadOnlyMemory<byte>>.Success && Interlocked.Exchange(ref owner.pause, 0) == 1)
                {
                    owner.firstAudio.TrySetResult();
                    await owner.release.Task.WaitAsync(token);
                }
                return result;
            }

            /// <inheritdoc />
            public async ValueTask DisposeAsync()
            {
                await inner.DisposeAsync();
                owner.Closed++;
            }
        }
    }
}
