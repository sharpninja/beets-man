using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MetadataProviders;

namespace BeetsMan.Desktop.Application.MediaJobs;

/// <summary>Lists the physical optical drives offered by this desktop.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc identifies the drive before opening a disc review.</remarks>
public sealed record GetAudioDiscDevices : IQuery<ImmutableArray<AudioDiscDevice>>;

/// <summary>Reads the current table of contents in the selected drive.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc checks the exact disc before looking up metadata.</remarks>
public sealed record InspectAudioDisc(string DeviceId) : IQuery<AudioDiscLayout>;

/// <summary>Looks up metadata for the currently observed physical disc through the common provider.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-explicit-provider pins the lookup to the selected drive, disc, listener and provider choice.</remarks>
public sealed record IdentifyAudioDisc(string DeviceId, string DiscLayoutDigest, Guid ListenerId, string? OneTimeProviderId = null)
    : IQuery<MetadataLookupResult>;

/// <summary>Reads the current media runtime and supported choices.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-runtime-capabilities reports runtime-specific choices before review.</remarks>
public sealed record GetMediaRuntime : IQuery<MediaRuntime>;

/// <summary>Reads the local source file, its streams and embedded metadata.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-convert-extract lets the caller select an exact audio stream.</remarks>
public sealed record InspectMediaSource(string Path) : IQuery<MediaFileFacts>;

/// <summary>Distinguishes an audio transcode from extraction of audio from a local video.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-convert-extract makes the import default specific to video extraction.</remarks>
public enum MediaConversionMode { AudioTranscode, VideoAudioExtraction }

/// <summary>Pins the owning native library for an optional subsequent import review.</summary>
/// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract preserves the approved real native import scope.</remarks>
public sealed record MediaImportTarget(Guid LibraryId, Guid LocalCatalogId);

/// <summary>Records one explicitly reviewed disc track and its intended path and tags.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc preserves reviewed track and compilation metadata.</remarks>
public sealed record DiscTrackAssignment(int TrackNumber, string DestinationPath, MediaTags Tags);

/// <summary>Identifies the exact provider candidate used to populate a reviewed disc.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc and ac-explicit-provider retain the chosen release across reopen and retry.</remarks>
public sealed record DiscMetadataSelection(string ProviderId, string CandidateId);

/// <summary>Prepares a local audio conversion review without publishing any output.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-convert-extract preserves source identity, exact stream, output path, and the reviewed import choice.</remarks>
public sealed record ReviewMediaConversion(MediaConversionMode Mode, string SourcePath, int StreamIndex, string DestinationPath,
    MediaEncoding Encoding, MediaImportTarget? ImportTarget, bool? ImportToLibrary = null) : ICommand<MediaJob>;

/// <summary>Prepares a disc capture review against the selected physical layout and approved track assignments.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc records ordered sector and tag scope before capture.</remarks>
public sealed record ReviewAudioDiscRip(string DeviceId, string DiscLayoutDigest, ImmutableArray<DiscTrackAssignment> Tracks,
    MediaEncoding Encoding, MediaImportTarget? ImportTarget, DiscMetadataSelection? Metadata = null) : ICommand<MediaJob>;

/// <summary>Executes or resumes the exact reviewed job revision.</summary>
/// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract compares the source, runtime and reviewed output scope before effects.</remarks>
public sealed record RunReviewedMediaJob(Guid JobId, long ExpectedRevision) : ICommand<MediaJob>;

/// <summary>Requests cancellation without removing an already verified publication.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc retains confirmed output and records partial completion.</remarks>
public sealed record CancelMediaJob(Guid JobId, long ExpectedRevision) : ICommand<MediaJob>;

/// <summary>Approves publication of the review-matching tracks retained from an incomplete disc capture.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc requires explicit approval before publishing a partial rip.</remarks>
public sealed record PublishVerifiedDiscTracks(Guid JobId, long ExpectedRevision) : ICommand<MediaJob>;

/// <summary>Reads a desktop-local job and its verified outputs.</summary>
/// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract makes progress and recovery visible through an independently read snapshot.</remarks>
public sealed record GetMediaJob(Guid JobId) : IQuery<MediaJob>;

/// <summary>Lists stored media jobs with the exact current checkpoint for reopen and retry.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc exposes retained partial publications after a restart.</remarks>
public sealed record GetMediaJobs : IQuery<ImmutableArray<MediaJob>>;

/// <summary>Opens regular native intake with the exact verified published files and owning library choice.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-convert-extract supplies the verified output to the optional separate import review.</remarks>
public sealed record PrepareMediaJobImport(Guid JobId, long ExpectedRevision) : ICommand<MediaImportDraft>;

/// <summary>Describes files already verified by the media workflow for regular native intake.</summary>
/// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract keeps the downstream import approval separate.</remarks>
public sealed record MediaImportDraft(Guid JobId, long JobRevision, MediaImportTarget Target,
    ImmutableArray<MediaPublishedFile> Files);

/// <summary>Describes the processing stage represented by the latest locally persisted revision.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc and ac-convert-extract distinguish partial and completed publications.</remarks>
public enum MediaJobState { Reviewed, Running, Interrupted, Published, Cancelled }

/// <summary>Identifies one verified and published output by its reviewed path and independently read bytes.</summary>
/// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract uses the exact published bytes for recovery and native intake.</remarks>
public sealed record MediaPublishedFile(string Path, string Sha256, MediaTags Tags);

/// <summary>Identifies the complete approved source scope of a conversion job.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-convert-extract retains the observed source bytes and exact stream identity.</remarks>
public sealed record ReviewedMediaConversion(MediaConversionMode Mode, MediaFileFacts Source, MediaStream SelectedStream,
    string DestinationPath);

/// <summary>Identifies the complete approved disc scope of a capture job.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc retains the physical layout rather than relying on the drive alone.</remarks>
public sealed record ReviewedAudioDiscRip(string DeviceId, string DiscLayoutDigest, ImmutableArray<DiscTrackAssignment> Tracks,
    DiscMetadataSelection? Metadata = null);

/// <summary>Represents a reviewed local job, its execution checkpoint and independently verified publications.</summary>
/// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind retain exact source, choice and output evidence across retries.</remarks>
public sealed record MediaJob(Guid JobId, long Revision, MediaJobState State, MediaRuntime Runtime, MediaEncoding Encoding,
    ReviewedMediaConversion? Conversion, ReviewedAudioDiscRip? Disc, MediaImportTarget? ImportTarget,
    ImmutableArray<MediaPublishedFile> Published, string? Diagnostic = null)
{
    /// <summary>Gets the incomplete track whose private working output was discarded on interruption.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc keeps the incomplete track distinct from verified stages and untouched tracks.</remarks>
    public int? InterruptedDiscTrack { get; init; }

    /// <summary>Gets the durable proof retained immediately before publishing a verified staged file.</summary>
    public PendingMediaPublication? PendingPublication { get; init; }

    /// <summary>Gets the disc tracks independently verified before any approved publication.</summary>
    public ImmutableArray<PendingMediaPublication> StagedDiscFiles { get; init; } = [];

    /// <summary>Gets whether full capture or explicit partial approval admitted the retained disc tracks to publication.</summary>
    public bool DiscPublicationApproved { get; init; }

    /// <summary>Gets whether a genuinely unavailable runtime or encoder left this exact disc review waiting for an eligible runtime.</summary>
    public bool DiscRuntimeUnbound { get; init; }
}

/// <summary>Identifies a file that can be reconciled after interruption between publication and acknowledgement.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc does not repeat an already accepted effect on reopen.</remarks>
public sealed record PendingMediaPublication(string StagedPath, MediaPublishedFile Output)
{
    /// <summary>Gets the independently verified destination-volume copy admitted for this optical publication.</summary>
    /// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract keeps this optional for existing stored snapshots and for file conversions.</remarks>
    public DiscPublicationTransfer? DiscTransfer { get; init; }
}

/// <summary>Identifies the exact same-volume temporary file before its no-replace move to the reviewed path.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc reconciles an unacknowledged rename by both file identity and content.</remarks>
public sealed record DiscPublicationTransfer(string Path, string BirthIdentity);

/// <summary>Reads and updates the local desktop media job using compare-and-set revisions.</summary>
/// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract assigns job and publication state to the local repository.</remarks>
public interface IMediaJobRepository
{
    /// <summary>Reads a job by its unique review and execution identity.</summary>
    Task<Outcome<MediaJob?>> ReadAsync(Guid jobId, CancellationToken cancellationToken);

    /// <summary>Reads the desktop's current stored jobs independently of the previous UI session.</summary>
    Task<Outcome<ImmutableArray<MediaJob>>> ListAsync(CancellationToken cancellationToken);

    /// <summary>Inserts a review at revision one if the job identity is unclaimed.</summary>
    Task<Outcome<bool>> AddAsync(MediaJob job, CancellationToken cancellationToken);

    /// <summary>Advances only the latest matching revision.</summary>
    Task<Outcome<bool>> AdvanceAsync(MediaJob job, long expectedRevision, CancellationToken cancellationToken);
}
