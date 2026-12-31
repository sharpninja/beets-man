using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.MediaJobs;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaJobs;
using BeetsMan.Desktop.Application.MetadataProviders;
using BeetsMan.MediaSetup;
using BeetsMan.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Supplies portable physical-sector and provider inputs at the approved production ports.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind preserve the independent capture and publication oracles.</remarks>
public sealed partial class ReviewedDiscRipBindingTests
{
    private sealed class OpticalHarness : IDisposable
    {
        internal static readonly Guid Listener = Guid.Parse("094f528b-33ab-4566-aaf7-1ac5d902decd");
        internal static readonly MediaEncoding Encoding = new("flac", false, "flac", "compression", 5);
        internal static readonly MediaImportTarget ImportTarget = new(
            Guid.Parse("432eba3b-7f78-41ac-919d-bac62d118921"), Guid.Parse("b9e9cfeb-7029-42f7-a3da-6034fdc80d6d"));
        private static readonly RequestContext Request = new(Guid.Parse("d058924b-058e-4696-bf03-b234df439399"), null);
        private readonly string root = Directory.CreateTempSubdirectory("beets-optical-binding-").FullName;
        private LiteDbDesktopPlaylistStore store = null!;
        private RequestDispatcher dispatcher = null!;

        internal OpticalHarness(string platform)
        {
            Disc = new(platform == "Linux" ? "/dev/sr0" : "D:");
            Worker = new();
            Disc.ObserveDispose = () => Worker.Timeline.Add(("optical-dispose", null));
            NativeRoot = Directory.CreateDirectory(Path.Combine(root, "native")).FullName;
            OpenStore(allowCreate: true);
        }

        internal PortableDisc Disc { get; }
        internal ObservedWorker Worker { get; }
        internal ReviewProvider Metadata { get; } = new();
        internal string NativeRoot { get; }
        internal string StateRoot => root;
        internal string ScreenOutput => Path.Combine(root, "screen-output");
        internal IRequestDispatcher Routes => dispatcher;

        internal async Task<MediaJob> Review(ReviewedDiscRipAssertions.Tag[] tags, DiscMetadataSelection? metadata = null)
        {
            var intent = new ReviewAudioDiscRip(Disc.DeviceId, Disc.Layout.LayoutDigest, [.. tags.Select(track =>
                new DiscTrackAssignment(track.Number, Path.Combine(root, "publishing", ReviewedDiscRipAssertions.FileName(track)), ConvertTags(track)))],
                Encoding, ImportTarget, metadata);
            var result = Success(await Send(intent));
            Worker.ReadProgress = () => Query(new GetMediaJobProgress(result.JobId));
            return result;
        }

        internal Task<Outcome<T>> Query<T>(IQuery<T> query) =>
            dispatcher.QueryAsync(query, Request, TestContext.Current.CancellationToken);

        internal Task<Outcome<T>> Send<T>(ICommand<T> command) =>
            dispatcher.SendAsync(command, new CommandContext(Request, Guid.NewGuid()), TestContext.Current.CancellationToken);

        internal void Reopen()
        {
            store.Dispose();
            OpenStore(allowCreate: false);
        }

        internal Task VerifyFile(MediaJob review, MediaPublishedFile file, ReviewedDiscRipAssertions.Tag tags,
            string expectedPcm, string? stagedPath = null) =>
            VerifyReviewedDiscFileAsync(Worker.Real, review, file, tags, expectedPcm, stagedPath);

        private void OpenStore(bool allowCreate)
        {
            store = LiteDbDesktopPlaylistStore.Open(Path.Combine(root, "desktop.db"), allowCreate, standalone: true);
            var builder = new RequestDispatcher.Builder();
            new MediaJobCoordinator(Disc, Worker, store, Metadata, root, NullLogger.Instance, new NativeDiscPublicationFiles()).Register(builder);
            dispatcher = builder.Build(typeof(ReviewAudioDiscRip), typeof(RunReviewedMediaJob), typeof(PublishVerifiedDiscTracks),
                typeof(PrepareMediaJobImport), typeof(GetMediaJobProgress));
        }

        public void Dispose()
        {
            store?.Dispose();
            Directory.Delete(root, recursive: true);
        }

        /// <summary>Disposes the screen fixture and lets a transient Windows file handle drain.</summary>
        /// <remarks>2026-12-30: Verify cleanup after the joined CD job for TEST-MEDIAWORKFLOW-001#ac-mounted-disc-job-lifetime.</remarks>
        internal async Task DisposeScreenAsync()
        {
            store?.Dispose();
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                try
                {
                    Directory.Delete(root, recursive: true);
                    return;
                }
                catch (IOException error) when (OperatingSystem.IsWindows() &&
                    (error.HResult & 0xffff) is 32 or 33 && elapsed.Elapsed < TimeSpan.FromSeconds(5))
                {
                    await Task.Delay(100).ConfigureAwait(false);
                }
            }
        }
    }

    private static async Task VerifyReviewedDiscFileAsync(IMediaFileWorker worker, MediaJob review, MediaPublishedFile file, ReviewedDiscRipAssertions.Tag tags,
        string expectedPcm, string? stagedPath = null)
    {
        var path = stagedPath ?? file.Path;
        Assert.True(File.Exists(path));
        var observed = Success(await worker.InspectFileAsync(review.Runtime, path, TestContext.Current.CancellationToken));
        var stream = Assert.Single(observed.Streams);
        Assert.Equal(("flac", MediaStreamKind.Audio, 2), (stream.Codec, stream.Kind, stream.Channels));
        Assert.Equal(file.Sha256, observed.Sha256);
        var audioDigest = Success(await worker.ReadAudioDigestAsync(review.Runtime, path, stream.Index, decoded: true, TestContext.Current.CancellationToken));
        var actualTags = observed.Tags;
        var actual = new ReviewedDiscRipAssertions.ReviewedOutput(
            new(actualTags.TrackNumber!.Value, actualTags.Title!, actualTags.Artist!, actualTags.Album!, actualTags.AlbumArtist!),
            Path.GetFileName(file.Path), audioDigest, ReviewedDiscRipAssertions.FileState.Published);
        Assert.True(ReviewedDiscRipAssertions.MatchesReviewedOutput(actual, tags, expectedPcm));
    }

    private sealed class ReviewProvider : IMetadataLookup
    {
        internal List<LookupMetadata> Requests { get; } = [];
        internal bool Partial { get; set; }

        public Task<Outcome<MetadataLookupResult>> LookupAsync(LookupMetadata query, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Requests.Add(query);
            var original = Candidate(false);
            ImmutableArray<MetadataCandidate> candidates = Partial ? [original with { Tracks = [original.Tracks[0]] }] : [original, Candidate(true)];
            return Task.FromResult<Outcome<MetadataLookupResult>>(new Outcome<MetadataLookupResult>.Success(new(query.Subject,
                new(MetadataProviderPreferences.MusicBrainz, "MusicBrainz", MetadataCapability.DiscId), MetadataCapability.DiscId,
                MetadataLookupStatus.MatchForReview, candidates, [])));
        }

        private static MetadataCandidate Candidate(bool reissue)
        {
            var tags = ApprovedTags(reissue);
            return new((reissue ? ReviewedDiscRipAssertions.ReissueId : ReviewedDiscRipAssertions.OriginalId).ToString("D"),
                tags[0].Album, tags[0].Artist, tags[0].Album, tags[0].AlbumArtist,
                [.. tags.Select(track => new MetadataTrackCandidate(track.Number, track.Title, track.Artist))]);
        }
    }

    private sealed class PortableDisc(string deviceId) : IAudioDiscReader
    {
        private const int SectorBytes = 2352;
        private readonly byte[][] trackPcm = [CreatePcm(1), CreatePcm(2)];
        internal string DeviceId { get; } = deviceId;
        internal AudioDiscLayout Layout { get; } = new([new(1, 150, true), new(2, 154, true)], 158);
        internal string Fault { get; set; } = "";
        internal List<(int, int)> Ranges { get; } = [];
        internal int Opened { get; private set; }
        internal int DisposeCalls { get; private set; }
        internal Action? ObserveDispose { get; set; }
        internal string[] SourceDigests => [.. trackPcm.Select(bytes => Convert.ToHexString(SHA256.HashData(bytes)))];

        public ValueTask<ImmutableArray<AudioDiscDevice>> ListAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult<ImmutableArray<AudioDiscDevice>>([new(DeviceId, "Portable CD drive")]);

        public ValueTask<Outcome<IAudioDiscSession>> OpenAsync(string selected, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.Equals(DeviceId, selected, StringComparison.Ordinal) || Fault == "missing-disc")
                return ValueTask.FromResult<Outcome<IAudioDiscSession>>(new Outcome<IAudioDiscSession>.DependencyFailure("disc-unavailable", true));
            Opened++;
            return ValueTask.FromResult<Outcome<IAudioDiscSession>>(new Outcome<IAudioDiscSession>.Success(new Session(this)));
        }

        private ValueTask<Outcome<ReadOnlyMemory<byte>>> Read(int sector, int count)
        {
            Ranges.Add((sector, count));
            if (Fault == "interrupt" && sector >= 154)
                return ValueTask.FromResult<Outcome<ReadOnlyMemory<byte>>>(new Outcome<ReadOnlyMemory<byte>>.Conflict("disc-source-changed", null));
            var trackIndex = sector < 154 ? 0 : 1;
            var start = trackIndex == 0 ? 150 : 154;
            if (Fault == "unsafe-range" || sector < start || count <= 0 || sector + count > start + 4)
                return ValueTask.FromResult<Outcome<ReadOnlyMemory<byte>>>(new Outcome<ReadOnlyMemory<byte>>.Invalid([new("optical-read-out-of-scope")]));
            return ValueTask.FromResult<Outcome<ReadOnlyMemory<byte>>>(new Outcome<ReadOnlyMemory<byte>>.Success(
                trackPcm[trackIndex].AsMemory((sector - start) * SectorBytes, count * SectorBytes)));
        }

        private sealed class Session(PortableDisc disc) : IAudioDiscSession
        {
            public AudioDiscLayout Layout => disc.Layout;
            public ValueTask<Outcome<ReadOnlyMemory<byte>>> ReadAudioAsync(int firstSector, int sectorCount, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return disc.Read(firstSector, sectorCount);
            }

            public ValueTask DisposeAsync()
            {
                disc.DisposeCalls++;
                disc.ObserveDispose?.Invoke();
                return ValueTask.CompletedTask;
            }
        }

        private static byte[] CreatePcm(int track)
        {
            var pcm = new byte[4 * SectorBytes];
            for (var index = 0; index < pcm.Length / sizeof(short); index++)
            {
                var sample = checked((short)((index * (track == 1 ? 17 : 31) + 19 * track) % 12_000 - 6_000));
                BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(index * sizeof(short)), sample);
            }
            return pcm;
        }
    }

    private sealed class ObservedWorker : IMediaFileWorker
    {
        private readonly RuntimeProbe probe = new();
        internal CancellationToken WriteOperationToken { get; private set; }
        internal ObservedWorker()
        {
            Real = new FfmpegMediaFileWorker(new FfmpegRuntimeDiscovery(probe), Candidates(), NullLogger.Instance);
        }

        internal IMediaFileWorker Real { get; }
        internal string Fault { get; set; } = "";
        internal string DiscoveryFault { get => probe.Fault; set => probe.Fault = value; }
        internal int SessionsOpened { get; private set; }
        internal int SessionsDisposed { get; private set; }
        internal List<MediaWorkerRequest> Requests { get; } = [];
        internal List<(string Point, MediaJobProgress? Progress)> Timeline { get; } = [];
        internal Func<Task<Outcome<MediaJobProgress?>>>? ReadProgress { get; set; }

        public Task<Outcome<MediaRuntime>> InspectRuntimeAsync(CancellationToken token) => Real.InspectRuntimeAsync(token);

        public async Task<Outcome<IMediaWriteSession>> OpenWriteSessionAsync(MediaRuntime runtime, CancellationToken cancellationToken)
        {
            WriteOperationToken = cancellationToken;
            var opened = await Real.OpenWriteSessionAsync(runtime, cancellationToken);
            if (opened is not Outcome<IMediaWriteSession>.Success success)
                return opened;
            SessionsOpened++;
            await RecordAsync("encoder-open");
            return new Outcome<IMediaWriteSession>.Success(new ObservedSession(success.Value, this));
        }

        public async Task<Outcome<MediaFileFacts>> InspectFileAsync(MediaRuntime runtime, string path, CancellationToken cancellationToken)
        {
            var observed = await Real.InspectFileAsync(runtime, path, cancellationToken);
            if (path.EndsWith(".part", StringComparison.Ordinal))
                await RecordAsync("staged-tags-readback");
            return observed;
        }

        public async Task<Outcome<string>> ReadAudioDigestAsync(MediaRuntime runtime, string path, int stream, bool decoded,
            CancellationToken token)
        {
            var observed = await Real.ReadAudioDigestAsync(runtime, path, stream, decoded, token);
            await RecordAsync(path.EndsWith(".part", StringComparison.Ordinal) ? "staged-audio-readback" : "source-audio-readback");
            return observed;
        }

        public Task<Outcome<string>> ReadTranscodeReferenceAsync(MediaRuntime runtime, MediaWorkerRequest approved, string referencePath,
            CancellationToken token) => Real.ReadTranscodeReferenceAsync(runtime, approved, referencePath, token);

        private async Task RecordAsync(string point)
        {
            var actual = ReadProgress is { } query ? Success(await query()) : null;
            Timeline.Add((point, actual));
        }

        private static string[] Candidates()
        {
            var path = Environment.GetEnvironmentVariable("PATH");
            if (OperatingSystem.IsWindows())
                return FfmpegInstallLayout.WindowsPathCandidates(path).ToArray();
            return (path ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(Path.IsPathFullyQualified).Select(directory => Path.Combine(directory, "ffmpeg")).ToArray();
        }

        private sealed class ObservedSession(IMediaWriteSession real, ObservedWorker observer) : IMediaWriteSession
        {
            public async Task<Outcome<MediaWorkerWriteResult>> WriteAsync(MediaWorkerRequest request, IProgress<MediaWorkerProgress> progress,
                CancellationToken cancellationToken)
            {
                observer.Requests.Add(request);
                if (observer.Fault == "wrong-tags")
                    request = request with { Tags = request.Tags with { Artist = "Unreviewed artist" } };
                var alternate = request.InputPath + ".changed.wav";
                if (observer.Fault == "wrong-audio")
                {
                    var wrong = await File.ReadAllBytesAsync(request.InputPath, cancellationToken);
                    wrong[44] ^= 0x40;
                    await File.WriteAllBytesAsync(alternate, wrong, cancellationToken);
                    request = request with { InputPath = alternate };
                }
                try
                {
                    var result = await real.WriteAsync(request, progress, cancellationToken);
                    if (observer.Fault == "missing-staged")
                        File.Delete(request.StagedPath);
                    await observer.RecordAsync("encoder-write");
                    return result;
                }
                finally
                {
                    if (observer.Fault == "wrong-audio")
                        File.Delete(alternate);
                }
            }

            public async ValueTask DisposeAsync()
            {
                await observer.RecordAsync("encoder-dispose");
                observer.SessionsDisposed++;
                await real.DisposeAsync();
            }
        }
    }

    private sealed class RuntimeProbe : IFfmpegCapabilityProbe
    {
        private readonly FfmpegProcessProbe real = new();
        internal string Fault { get; set; } = "";

        public async Task<FfmpegCapabilityReport?> ProbeAsync(string executablePath, CancellationToken token)
        {
            var found = await real.ProbeAsync(executablePath, token);
            if (Fault == "runtime" || found is null)
                return null;
            return Fault == "encoder"
                ? found with { Encoders = [.. found.Encoders.Where(name => !string.Equals(name, "flac", StringComparison.Ordinal))] }
                : found;
        }
    }

    private static MediaTags ConvertTags(ReviewedDiscRipAssertions.Tag tags) =>
        new(tags.Title, tags.Artist, tags.Album, tags.AlbumArtist, tags.Number);
}
