using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Application.MediaJobs;

/// <summary>Distinguishes the audio stream the job can select from the other streams in the input.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-convert-extract preserves the exact selected audio stream.</remarks>
public enum MediaStreamKind { Audio, Video, Subtitle, Other }

/// <summary>Describes a stream by its actual index in the input file.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-convert-extract binds stream selection to the inspected file.</remarks>
public sealed record MediaStream(int Index, MediaStreamKind Kind, string Codec, int Channels, string? Language);

/// <summary>Describes the embedded fields retained across a conversion or assigned to a reviewed disc track.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc and ac-convert-extract preserve track and compilation metadata.</remarks>
public sealed record MediaTags(string? Title, string? Artist, string? Album, string? AlbumArtist, int? TrackNumber)
{
    /// <summary>Gets the source's optional descriptive tags outside the reviewed primary fields.</summary>
    public ImmutableDictionary<string, string>? Additional { get; init; }
}

/// <summary>Pins a local file and its directly observed streams and embedded tags.</summary>
/// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract verifies staged output using a separate file read.</remarks>
public sealed record MediaFileFacts(string FullPath, string Sha256, string Container, MediaTags Tags,
    ImmutableArray<MediaStream> Streams, double? DurationSeconds = null);

/// <summary>Describes one supported encoding choice and its optional quality range.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-runtime-capabilities exposes the choices available from the resolved executable.</remarks>
public sealed record MediaEncodingCapability(string Container, string Encoder, string Codec, string? Quality,
    int? Minimum, int? Maximum);

/// <summary>Describes a supported container and codec combination for stream copy.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-convert-extract requires an explicit compatibility check before stream copy.</remarks>
public sealed record MediaCopyCapability(string Container, string Codec);

/// <summary>Identifies the actual FFmpeg and probe binaries and their current supported choices.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-runtime-capabilities binds an approval to the current runtime bytes.</remarks>
public sealed record MediaRuntime(string Executable, string ProbeExecutable, string Version, string Sha256, string ProbeSha256,
    ImmutableArray<MediaEncodingCapability> Encodings, ImmutableArray<MediaCopyCapability> CopyRules);

/// <summary>Specifies the reviewed output format and optional encoding quality.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-convert-extract distinguishes encoding from compatible stream copy.</remarks>
public sealed record MediaEncoding(string Container, bool CopyStream, string? Encoder, string? Quality, int? QualityValue);

/// <summary>Specifies one bounded media operation and its exact staged destination.</summary>
/// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract prevents a worker from choosing the final publication path.</remarks>
public sealed record MediaWorkerRequest(string InputPath, int InputStream, string StagedPath, MediaEncoding Encoding, MediaTags Tags,
    string? Language = null, double? DurationSeconds = null);

/// <summary>Reports a worker progress fraction only when the current operation supplies one.</summary>
/// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract keeps progress separate from verified file publication.</remarks>
public readonly record struct MediaWorkerProgress(double? Fraction);

/// <summary>Records the stream mapping observed from the executing worker.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-convert-extract distinguishes the observed stream from the requested stream.</remarks>
public sealed record MediaWorkerWriteResult(int MappedInputStream);

/// <summary>Reads the current in-process progress for the exact executing job.</summary>
/// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract projects progress without modifying the durable job revision.</remarks>
public sealed record GetMediaJobProgress(Guid JobId) : IQuery<MediaJobProgress?>;

/// <summary>Separates a worker's current progress from the number of independently verified files.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc and ac-convert-extract expose operation and verification progress.</remarks>
public sealed record MediaJobProgress(Guid JobId, int? TrackNumber, int VerifiedFiles, double? Fraction);

/// <summary>Owns a worker operation until its output has been independently checked.</summary>
/// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract scopes worker cancellation and disposal to the reviewed effect.</remarks>
public interface IMediaWriteSession : IAsyncDisposable
{
    /// <summary>Processes one reviewed stream and reports the mapping observed from the worker.</summary>
    Task<Outcome<MediaWorkerWriteResult>> WriteAsync(MediaWorkerRequest request, IProgress<MediaWorkerProgress> progress,
        CancellationToken cancellationToken);
}

/// <summary>Runs local media inspection, encoding and independent readback through the selected FFmpeg binaries.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-runtime-capabilities and TR-MEDIAWORKFLOW-ARCH-001#ac-contract define the FFmpeg capability and worker boundary.</remarks>
public interface IMediaFileWorker
{
    /// <summary>Resolves the current tools and independently discovers their capabilities.</summary>
    Task<Outcome<MediaRuntime>> InspectRuntimeAsync(CancellationToken cancellationToken);

    /// <summary>Inspects the file bytes and the actual stream and tag data at the supplied path.</summary>
    Task<Outcome<MediaFileFacts>> InspectFileAsync(MediaRuntime runtime, string path, CancellationToken cancellationToken);

    /// <summary>Opens a single scoped writer for the resolved executable.</summary>
    Task<Outcome<IMediaWriteSession>> OpenWriteSessionAsync(MediaRuntime runtime, CancellationToken cancellationToken);

    /// <summary>Reads the selected stream independently and hashes its encoded payload or decoded PCM.</summary>
    Task<Outcome<string>> ReadAudioDigestAsync(MediaRuntime runtime, string path, int streamIndex, bool decoded,
        CancellationToken cancellationToken);

    /// <summary>Independently encodes the approved stream for comparison with a lossy staged output.</summary>
    Task<Outcome<string>> ReadTranscodeReferenceAsync(MediaRuntime runtime, MediaWorkerRequest approved, string referencePath,
        CancellationToken cancellationToken);
}
