using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaJobs;
using Xunit;
using static BeetsMan.Testing.NativeFfmpegWorkflowScenario;

namespace BeetsMan.Testing;

/// <summary>Provides controlled tool and codec observations around actual local fixture files.</summary>
/// <remarks>TEST-MEDIAWORKFLOW-001#ac-mock-then-bind. The worker produces and decodes private fixture files. The production coordinator owns all validation, journal, publication and import authorization.</remarks>
internal sealed class NativeFfmpegPortableWorker
    (string root, Action<NativeMediaCall> observe, MockStagedMediaFault fault) : IMediaFileWorker
{
    private const int SampleRate = 16000;
    private readonly Dictionary<string, string> tools = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Packet> sourcePackets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, NativeDecodedAudio> observedDecoded = new(StringComparer.Ordinal);
    private string? activeTool;
    private MockStagedMediaFault Fault => fault;
    internal NativeMediaDraft? ActiveDraft { get; set; }
    internal Guid ActiveJob { get; set; }
    internal Func<Guid, Task<MediaJobProgress?>>? ReadProgress { get; set; }
    internal List<NativeMediaWorkerObservation> Lifecycle { get; } = [];
    internal List<MediaJobProgress> ProgressAtDisposal { get; } = [];
    internal string? WrittenStagePath { get; private set; }
    internal bool SessionOpen { get; private set; }

    internal void Seed()
    {
        SeedTool(PrimaryTool, "tool-primary", "primary-native-executable-v1");
        SeedTool(LimitedTool, "tool-limited", "limited-native-executable");
        SeedTool(MissingTool, "tool-missing", null);
        File.WriteAllText(Path.Combine(root, "ffprobe-fixture"), "independent-probe-v1");
        SeedSource(WaveSource, "wave-container-bytes", "wav");
        SeedSource(MovieSource, "mkv-container-bytes", "mkv");
    }

    internal void Select(string logicalPath) => activeTool = tools[logicalPath];

    internal void ReplaceSelectedTool() =>
        File.WriteAllText(activeTool ?? throw new InvalidOperationException("No tool selected."), "primary-native-executable-v2");

    internal void RemoveStream(string path, int selected)
    {
        var packet = ReadPacket(path);
        WritePacket(path, packet with { Tracks = [.. packet.Tracks.Where(track => track.Stream.Index != selected)] });
    }

    public Task<Outcome<MediaRuntime>> InspectRuntimeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = activeTool ?? throw new InvalidOperationException("The scenario must select a tool first.");
        if (!File.Exists(path))
            return Task.FromResult<Outcome<MediaRuntime>>(new Outcome<MediaRuntime>.DependencyFailure("ffmpeg-unavailable", true));

        var probe = Path.Combine(root, "ffprobe-fixture");
        var release = string.Equals(path, tools[PrimaryTool], StringComparison.Ordinal);
        var runtime = new MediaRuntime(path, probe, release ? Full.Version : Limited.Version,
            ReadSha256(path), ReadSha256(probe), release ? [Encoding(Flac), Encoding(Aac)] : [Encoding(LimitedAac)],
            [new(CopyAac.Container, CopyAac.Codec)]);
        var tool = ToFixtureTool(runtime);
        observe(new(NativeMediaActivity.InspectRuntime, tool.Executable, tool));
        return Task.FromResult<Outcome<MediaRuntime>>(new Outcome<MediaRuntime>.Success(runtime));
    }

    internal NativeMediaTool ToFixtureTool(MediaRuntime runtime) =>
        new(tools.Single(tool => string.Equals(tool.Value, runtime.Executable, StringComparison.Ordinal)).Key, runtime.Version, runtime.Sha256);

    public Task<Outcome<MediaFileFacts>> InspectFileAsync(MediaRuntime runtime, string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var staged = string.Equals(Path.GetExtension(path), ".part", StringComparison.Ordinal);
        if (staged)
        {
            Assert.True(SessionOpen, "the owned worker remains open during independent staged inspection");
            var destination = Path.Combine(root, RequireDraft().Destination);
            Assert.False(File.Exists(destination), "the real destination is still absent at the independently observed staged read");
            observe(new(NativeMediaActivity.VerifyStagedOutput, path, ArtifactDigest: File.Exists(path) ? ReadSha256(path) : null));
        }
        else
        {
            observe(new(NativeMediaActivity.ReadSource, path));
        }

        if (!File.Exists(path))
            return Task.FromResult<Outcome<MediaFileFacts>>(new Outcome<MediaFileFacts>.DependencyFailure("media-staged-file-missing", true));

        var packet = ReadPacket(path);
        return Task.FromResult<Outcome<MediaFileFacts>>(new Outcome<MediaFileFacts>.Success(new(path, ReadSha256(path),
            packet.Container, new(packet.Tags.Title, packet.Tags.Artist, packet.Tags.Album, packet.Tags.AlbumArtist, packet.Tags.Track),
            [.. packet.Tracks.Select(track => ToProductStream(track.Stream))])));
    }

    public async Task<Outcome<IMediaWriteSession>> OpenWriteSessionAsync(MediaRuntime runtime, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Assert.False(SessionOpen);
        var initial = await ObserveJobProgressAsync();
        Assert.Null(initial.Fraction);
        Assert.Equal(0, initial.VerifiedFiles);
        SessionOpen = true;
        Lifecycle.Add(new(ActiveJob, NativeMediaWorkerEvent.Opened));
        return new Outcome<IMediaWriteSession>.Success(new WriteSession(this, runtime));
    }

    private Outcome<MediaWorkerWriteResult> Write(MediaRuntime runtime, MediaWorkerRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var input = ReadPacket(request.InputPath);
        var chosen = Selected(input, request.InputStream);
        var draft = RequireDraft();
        var observedDraft = new NativeMediaDraft(draft.Mode, draft.Source, request.InputStream, draft.Destination,
            request.Encoding.Container, request.Encoding.CopyStream ? NativeMediaEncoding.Copy : NativeMediaEncoding.Encode,
            request.Encoding.Encoder, request.Encoding.Quality, request.Encoding.QualityValue, draft.ImportToLibrary);
        var mapped = Fault == MockStagedMediaFault.WrongInputMap ? Selected(input, CommentaryAudio) : chosen;
        observe(new(NativeMediaActivity.Encode, request.InputPath, ToFixtureTool(runtime), observedDraft,
            InputMap: new(request.InputPath, ReadSha256(request.InputPath), mapped.Stream.Index, mapped.Stream.PayloadDigest)));

        if (Fault is MockStagedMediaFault.WorkerFailed or MockStagedMediaFault.WorkerInterrupted)
            return new Outcome<MediaWorkerWriteResult>.DependencyFailure(
                Fault == MockStagedMediaFault.WorkerFailed ? "media-worker-failed" : "media-worker-interrupted", true);
        if (Fault == MockStagedMediaFault.Missing)
            return new Outcome<MediaWorkerWriteResult>.Success(new(mapped.Stream.Index));

        var original = Fault == MockStagedMediaFault.WrongStream ? Selected(input, CommentaryAudio) : chosen;
        var stream = original.Stream with
        {
            Index = 0,
            Codec = request.Encoding.CopyStream ? original.Stream.Codec : request.Encoding.Encoder!,
            PayloadDigest = Fault == MockStagedMediaFault.ChangedCopyPayload
                ? Hash("changed-encoded-payload") : original.Stream.PayloadDigest
        };
        var tags = new NativeMediaTags(request.Tags.Title!, request.Tags.Artist!, request.Tags.Album!, request.Tags.AlbumArtist!, request.Tags.TrackNumber!.Value);
        if (Fault == MockStagedMediaFault.LostTag)
            tags = tags with { AlbumArtist = "" };
        var tracks = ImmutableArray.Create(new Track(stream, original.Samples));
        if (Fault == MockStagedMediaFault.VideoRetained)
            tracks = tracks.Add(input.Tracks.Single(track => track.Stream.Kind == NativeMediaKind.Video) with
            {
                Stream = input.Tracks.Single(track => track.Stream.Kind == NativeMediaKind.Video).Stream with { Index = 1 }
            });

        WritePacket(request.StagedPath, new(Fault == MockStagedMediaFault.WrongContainer ? "wav" : request.Encoding.Container, tags, tracks));
        WrittenStagePath = request.StagedPath;
        if (Fault == MockStagedMediaFault.WrongInputMap)
        {
            // The coordinator refuses the invocation before its own output read, so this independent fixture observer opens the actual staged file.
            var stage = ReadPacket(request.StagedPath);
            observedDecoded[request.StagedPath] = new(SampleRate, Selected(stage, 0).Samples);
        }
        return new Outcome<MediaWorkerWriteResult>.Success(new(mapped.Stream.Index));
    }

    public Task<Outcome<string>> ReadAudioDigestAsync(MediaRuntime runtime, string path, int streamIndex, bool decoded,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Assert.True(SessionOpen, "the owned worker remains open during independent signal readback");
        var track = Selected(ReadPacket(path), streamIndex);
        var signal = new NativeDecodedAudio(SampleRate, track.Samples);
        if (decoded)
            observedDecoded[path] = signal;
        return Task.FromResult<Outcome<string>>(new Outcome<string>.Success(decoded ? SignalDigest(signal.Samples) : track.Stream.PayloadDigest));
    }

    public Task<Outcome<string>> ReadTranscodeReferenceAsync(MediaRuntime runtime, MediaWorkerRequest approved, string referencePath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Assert.True(SessionOpen, "the owned worker remains open during independent reference readback");
        // Run the reference probe against the approved source/stream independently of the staged file and its metadata.
        var referenceAudio = Selected(ReadPacket(approved.InputPath), approved.InputStream);
        WritePacket(referencePath, new(approved.Encoding.Container, ReadPacket(approved.InputPath).Tags, [referenceAudio]));
        return Task.FromResult<Outcome<string>>(new Outcome<string>.Success(
            SignalDigest(Selected(ReadPacket(referencePath), approved.InputStream).Samples)));
    }

    internal NativeMediaSource ObserveSource(string logicalPath)
    {
        var path = Path.Combine(root, logicalPath);
        var observed = ReadPacket(path);
        return new(logicalPath, ReadSha256(path), observed.Tags, [.. observed.Tracks.Select(track => track.Stream)]);
    }

    internal NativeMediaOutput? ObserveOutput(string fixturePath)
    {
        var path = Path.Combine(root, fixturePath);
        if (!File.Exists(path))
            return null;
        var packet = ReadPacket(path);
        var audio = packet.Tracks.First(track => track.Stream.Kind == NativeMediaKind.Audio);
        return new(fixturePath, packet.Container, audio.Stream, packet.Tags, ReadSha256(path),
            [.. packet.Tracks.Where(track => track != audio).Select(track => track.Stream)]);
    }

    internal NativeDecodedAudio? ObserveDecoded(string path)
    {
        var file = Path.Combine(root, path);
        return File.Exists(file)
            ? new(SampleRate, ReadPacket(file).Tracks.Single(track => track.Stream.Kind == NativeMediaKind.Audio).Samples)
            : observedDecoded.GetValueOrDefault(path);
    }

    internal static string ReadSha256(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    internal static MediaEncodingCapability Encoding(NativeMediaFormat format) =>
        new(format.Container, format.Encoder, format.Codec, format.Quality, format.Minimum, format.Maximum);

    private static MediaStream ToProductStream(NativeMediaStream stream) =>
        new(stream.Index, Enum.Parse<MediaStreamKind>(stream.Kind.ToString()), stream.Codec, stream.Channels, stream.Language);

    private NativeMediaDraft RequireDraft() => ActiveDraft ?? throw new InvalidOperationException("The caller must supply the scenario draft.");

    private void SeedTool(string key, string filename, string? bytes)
    {
        var path = Path.Combine(root, filename);
        tools.Add(key, path);
        if (bytes is not null)
            File.WriteAllText(path, bytes);
    }

    private void SeedSource(NativeMediaSource source, string bytes, string container)
    {
        var path = Path.Combine(root, source.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, bytes);
        sourcePackets.Add(ReadSha256(path), new(container, source.Tags, [.. source.Streams.Select(SeedTrack)]));
    }

    private static Track SeedTrack(NativeMediaStream stream)
    {
        var frequency = stream.Index switch
        {
            0 when stream.Kind == NativeMediaKind.Audio => 320,
            1 => 660,
            2 => 440,
            4 => 735,
            _ => 0
        };
        return new(stream, frequency == 0 ? [] : [.. Enumerable.Range(0, 1600)
            .Select(index => Math.Sin(2 * Math.PI * frequency * index / SampleRate))]);
    }

    private Packet ReadPacket(string path)
    {
        var digest = ReadSha256(path);
        return sourcePackets.TryGetValue(digest, out var packet) ? packet :
            JsonSerializer.Deserialize<Packet>(File.ReadAllBytes(path)) ?? throw new InvalidDataException("Fixture media has no data.");
    }

    private static void WritePacket(string path, Packet packet) => File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(packet));

    private static Track Selected(Packet packet, int streamIndex) =>
        packet.Tracks.Single(track => track.Stream.Index == streamIndex && track.Stream.Kind == NativeMediaKind.Audio);

    private static string SignalDigest(ImmutableArray<double> samples) =>
        Convert.ToHexString(SHA256.HashData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(samples.AsSpan())));

    private async Task ObserveProgressAsync(IProgress<MediaWorkerProgress> channel, double fraction)
    {
        channel.Report(new(fraction));
        var progress = await ObserveJobProgressAsync();
        Assert.Equal(0, progress.VerifiedFiles);
        Assert.Equal(fraction, progress.Fraction);
        Lifecycle.Add(new(ActiveJob, NativeMediaWorkerEvent.Progress, (int)Math.Round(fraction * 100)));
    }

    private async Task<MediaJobProgress> ObserveJobProgressAsync()
    {
        var query = ReadProgress ?? throw new InvalidOperationException("A live media progress query is required when a session opens.");
        var progress = Assert.IsType<MediaJobProgress>(await query(ActiveJob));
        Assert.Equal(ActiveJob, progress.JobId);
        return progress;
    }

    private sealed class WriteSession(NativeFfmpegPortableWorker owner, MediaRuntime runtime) : IMediaWriteSession
    {
        public async Task<Outcome<MediaWorkerWriteResult>> WriteAsync(MediaWorkerRequest request, IProgress<MediaWorkerProgress> progress,
            CancellationToken cancellationToken)
        {
            await owner.ObserveProgressAsync(progress, 0);
            await owner.ObserveProgressAsync(progress, 0.35);
            var outcome = owner.Write(runtime, request, cancellationToken);
            var terminal = owner.Fault switch
            {
                MockStagedMediaFault.WorkerFailed => NativeMediaWorkerEvent.Failed,
                MockStagedMediaFault.WorkerInterrupted => NativeMediaWorkerEvent.Interrupted,
                _ => NativeMediaWorkerEvent.Completed
            };
            if (terminal == NativeMediaWorkerEvent.Completed)
                await owner.ObserveProgressAsync(progress, 1);
            owner.Lifecycle.Add(new(owner.ActiveJob, terminal));
            return outcome;
        }

        public async ValueTask DisposeAsync()
        {
            owner.ProgressAtDisposal.Add(await owner.ObserveJobProgressAsync());
            Assert.True(owner.SessionOpen);
            owner.SessionOpen = false;
            owner.Lifecycle.Add(new(owner.ActiveJob, NativeMediaWorkerEvent.Disposed));
        }
    }

    private sealed record Track(NativeMediaStream Stream, ImmutableArray<double> Samples);
    private sealed record Packet(string Container, NativeMediaTags Tags, ImmutableArray<Track> Tracks);
}
