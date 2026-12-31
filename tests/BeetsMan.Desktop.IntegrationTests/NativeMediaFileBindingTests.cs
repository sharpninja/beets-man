using System.Collections.Immutable;
using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.MediaJobs;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaJobs;
using BeetsMan.Desktop.Application.MetadataProviders;
using BeetsMan.Desktop.Tests;
using BeetsMan.MediaSetup;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Binds local media processing to actual subprocesses, files, CQRS and the desktop LiteDB repository.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-runtime-capabilities, ac-convert-extract and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind verify the installed executable and readbacks.</remarks>
[Trait("Category", "NativeDesktop")]
[Collection(RemoteControlTestApp.CollectionName)]
public sealed partial class NativeMediaFileBindingTests
{
    /// <summary>Verifies original bytes and tags across a real lossless transcode and a reopened job.</summary>
    [Fact]
    public async Task TranscodePreservesSourceAndDecodedAudio()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new Fixture();
        var tool = Accepted(await fixture.Worker.InspectRuntimeAsync(token).ConfigureAwait(true));
        var input = fixture.PathFor("source.wav");
        var output = fixture.PathFor("output.flac");
        await Fixture.GenerateAsync(tool.Executable, ["-f", "lavfi", "-i", "sine=frequency=441:sample_rate=44100",
            "-t", "0.3", "-metadata", "title=Night Drive", "-metadata", "artist=Aster and the Coast",
            "-c:a", "pcm_s16le", input], token).ConfigureAwait(true);
        var original = await File.ReadAllBytesAsync(input, token).ConfigureAwait(true);

        MediaJob completed;
        using (var store = fixture.OpenStore())
        {
            var routes = fixture.Routes(store);
            var reviewed = Accepted(await routes.SendAsync(new ReviewMediaConversion(MediaConversionMode.AudioTranscode,
                input, 0, output, new("flac", false, "flac", "compression", 5), null), Fixture.Command(), token).ConfigureAwait(true));
            Assert.False(File.Exists(output));
            completed = Accepted(await routes.SendAsync(new RunReviewedMediaJob(reviewed.JobId, reviewed.Revision),
                Fixture.Command(), token).ConfigureAwait(true));
            Assert.Equal(MediaJobState.Published, completed.State);
            Assert.Null(completed.ImportTarget);
        }

        using var reopened = fixture.OpenStore();
        var readback = Accepted(await fixture.Routes(reopened).QueryAsync(new GetMediaJobs(), Fixture.Request(), token).ConfigureAwait(true));
        var persisted = Assert.Single(readback);
        Assert.Equal((completed.JobId, completed.Revision, MediaJobState.Published),
            (persisted.JobId, persisted.Revision, persisted.State));
        var published = Assert.Single(persisted.Published);
        Assert.Equal(output, published.Path);
        Assert.Equal("Night Drive", published.Tags.Title);
        Assert.Equal("Aster and the Coast", published.Tags.Artist);
        Assert.Equal(original, await File.ReadAllBytesAsync(input, token).ConfigureAwait(true));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(output, token).ConfigureAwait(true))), published.Sha256);
        var inputDigest = Accepted(await fixture.Worker.ReadAudioDigestAsync(tool, input, 0, true, token).ConfigureAwait(true));
        var outputDigest = Accepted(await fixture.Worker.ReadAudioDigestAsync(tool, output, 0, true, token).ConfigureAwait(true));
        Assert.Equal(inputDigest, outputDigest);
    }

    /// <summary>Verifies Ogg Opus stream metadata and the actual encoded signal before publishing.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-runtime-capabilities ensures advertised Opus output uses its reported container and tag location.</remarks>
    [Fact]
    public async Task AdvertisedOpusOutputKeepsReviewedTags()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new Fixture();
        var tool = Accepted(await fixture.Worker.InspectRuntimeAsync(token).ConfigureAwait(true));
        var input = fixture.PathFor("source-tagged.wav");
        var output = fixture.PathFor("output.opus");
        await Fixture.GenerateAsync(tool.Executable, ["-f", "lavfi", "-i", "sine=frequency=663:sample_rate=44100", "-t", "0.2",
            "-metadata", "title=Tide", "-metadata", "artist=Aster", "-c:a", "pcm_s16le", input], token).ConfigureAwait(true);
        using var store = fixture.OpenStore();
        var routes = fixture.Routes(store);
        var job = Accepted(await routes.SendAsync(new ReviewMediaConversion(MediaConversionMode.AudioTranscode, input, 0,
            output, new("opus", false, "libopus", "bitrate-kbps", 96), null), Fixture.Command(), token).ConfigureAwait(true));
        var result = Accepted(await routes.SendAsync(new RunReviewedMediaJob(job.JobId, job.Revision), Fixture.Command(), token).ConfigureAwait(true));
        Assert.Equal(MediaJobState.Published, result.State);
        var actual = Accepted(await fixture.Worker.InspectFileAsync(tool, output, token).ConfigureAwait(true));
        Assert.Equal(("Tide", "Aster", "opus"), (actual.Tags.Title, actual.Tags.Artist, Assert.Single(actual.Streams).Codec));
    }

    /// <summary>Copies only the selected video audio stream and verifies both separate import choices.</summary>
    /// <remarks>2026-12-31: FR-MEDIAWORKFLOW-001#ac-convert-extract and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind verify both native M4A tags and an additional reviewed field after extraction.</remarks>
    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task ExtractionPreservesTheSelectedEncodedStream(bool? import)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new Fixture();
        var tool = Accepted(await fixture.Worker.InspectRuntimeAsync(token).ConfigureAwait(true));
        var input = fixture.PathFor("source.mkv");
        var output = fixture.PathFor("output.m4a");
        await Fixture.GenerateAsync(tool.Executable, ["-f", "lavfi", "-i", "color=size=32x32:rate=15",
            "-f", "lavfi", "-i", "sine=frequency=500:sample_rate=44100",
            "-f", "lavfi", "-i", "sine=frequency=900:sample_rate=44100",
            "-map", "0:v:0", "-map", "1:a:0", "-map", "2:a:0", "-t", "0.3", "-c:v", "mpeg4", "-c:a", "aac",
            "-metadata", "title=Open Water", "-metadata", "fixture_note=Reviewed extraction note",
            "-metadata:s:a:0", "language=fra", "-metadata:s:a:1", "language=eng", input],
            token).ConfigureAwait(true);
        var original = await File.ReadAllBytesAsync(input, token).ConfigureAwait(true);

        using var store = fixture.OpenStore();
        var routes = fixture.Routes(store);
        var library = new MediaImportTarget(Guid.NewGuid(), Guid.NewGuid());
        var reviewed = Accepted(await routes.SendAsync(new ReviewMediaConversion(MediaConversionMode.VideoAudioExtraction,
            input, 2, output, new("m4a", true, null, null, null), library, import), Fixture.Command(), token).ConfigureAwait(true));
        Assert.False(File.Exists(output));
        var done = Accepted(await routes.SendAsync(new RunReviewedMediaJob(reviewed.JobId, reviewed.Revision),
            Fixture.Command(), token).ConfigureAwait(true));
        Assert.Equal(MediaJobState.Published, done.State);

        var actual = Accepted(await fixture.Worker.InspectFileAsync(tool, output, token).ConfigureAwait(true));
        var selected = Assert.Single(actual.Streams);
        Assert.Equal(("aac", "eng"), (selected.Codec, selected.Language));
        Assert.Equal("Open Water", actual.Tags.Title);
        Assert.Equal("Reviewed extraction note", actual.Tags.Additional?["fixture_note"]);
        using (var taggedFile = TagLib.File.Create(output, TagLib.ReadStyle.None))
            Assert.Equal("Open Water", taggedFile.Tag.Title);
        Assert.Equal(original, await File.ReadAllBytesAsync(input, token).ConfigureAwait(true));
        var expected = Accepted(await fixture.Worker.ReadAudioDigestAsync(tool, input, 2, false, token).ConfigureAwait(true));
        var alternate = Accepted(await fixture.Worker.ReadAudioDigestAsync(tool, input, 1, false, token).ConfigureAwait(true));
        var extracted = Accepted(await fixture.Worker.ReadAudioDigestAsync(tool, output, selected.Index, false, token).ConfigureAwait(true));
        Assert.Equal(expected, extracted);
        Assert.NotEqual(alternate, extracted);

        var handoff = await routes.SendAsync(new PrepareMediaJobImport(done.JobId, done.Revision), Fixture.Command(), token).ConfigureAwait(true);
        if (import == false)
            Assert.IsType<Outcome<MediaImportDraft>.Invalid>(handoff);
        else
        {
            var draft = Accepted(handoff);
            Assert.Equal(library, draft.Target);
            var reviewedFile = Assert.Single(done.Published);
            var offeredFile = Assert.Single(draft.Files);
            Assert.Equal((reviewedFile.Path, reviewedFile.Sha256), (offeredFile.Path, offeredFile.Sha256));
            Assert.Equal(reviewedFile.Tags with { Additional = null }, offeredFile.Tags with { Additional = null });
            Assert.Equal(reviewedFile.Tags.Additional!.OrderBy(pair => pair.Key, StringComparer.Ordinal),
                offeredFile.Tags.Additional!.OrderBy(pair => pair.Key, StringComparer.Ordinal));
        }
    }

    private static T Accepted<T>(Outcome<T> outcome) => Assert.IsType<Outcome<T>.Success>(outcome).Value;

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("beets-media-file-binding-");
        private string Database => PathFor("owner.db");
        public FfmpegMediaFileWorker Worker { get; } =
            new(new FfmpegRuntimeDiscovery(new FfmpegProcessProbe()), Candidates(), NullLogger.Instance);

        public string PathFor(string file) => Path.Combine(directory.FullName, file);
        public LiteDbDesktopPlaylistStore OpenStore() => LiteDbDesktopPlaylistStore.Open(Database, allowCreate: true, standalone: true);

        public IRequestDispatcher Routes(LiteDbDesktopPlaylistStore store)
        {
            var routes = new RequestDispatcher.Builder();
            new MediaJobCoordinator(new TestDiscReader(), Worker, store, new TestMetadata(), directory.FullName, NullLogger.Instance)
                .Register(routes);
            return routes.Build();
        }

        public static RequestContext Request() => new(Guid.NewGuid(), null);
        public static CommandContext Command() => new(Request(), Guid.NewGuid());

        public static async Task GenerateAsync(string executable, string[] args, CancellationToken token)
        {
            var result = await MediaToolProcess.RunAsync(executable, ["-nostdin", "-v", "error", "-n", .. args],
                (stream, ct) => MediaToolProcess.ReadTextAsync(stream, 4096, ct), token).ConfigureAwait(false);
            Assert.True(result.ExitCode == 0, result.Diagnostic);
        }

        public void Dispose() => directory.Delete(recursive: true);

        private static IEnumerable<string> Candidates()
        {
            var path = Environment.GetEnvironmentVariable("PATH");
            if (OperatingSystem.IsWindows())
                return FfmpegInstallLayout.WindowsPathCandidates(path);
            return (path ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries |
                StringSplitOptions.TrimEntries).Where(Path.IsPathFullyQualified).Select(directory => Path.Combine(directory, "ffmpeg"));
        }

        private sealed class TestDiscReader : IAudioDiscReader
        {
            public ValueTask<ImmutableArray<AudioDiscDevice>> ListAsync(CancellationToken cancellationToken) =>
                throw new InvalidOperationException("The local file workflow must not list optical drives.");

            public ValueTask<Outcome<IAudioDiscSession>> OpenAsync(string deviceId, CancellationToken cancellationToken) =>
                throw new InvalidOperationException("The local file workflow must not open optical drives.");
        }

        private sealed class TestMetadata : IMetadataLookup
        {
            public Task<Outcome<MetadataLookupResult>> LookupAsync(LookupMetadata query, CancellationToken token) =>
                throw new InvalidOperationException("Local conversion must not look up provider metadata.");
        }
    }
}
