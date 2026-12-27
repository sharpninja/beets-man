using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Application.Playback;

/// <summary>Retains the listener-confirmed relation to one distinct native Item.</summary>
/// <remarks>2026-12-27: Persist exact version links and verified classification for FR-TRACKVERSION-001#ac-confirmed-versions and ac-verified-modes.</remarks>
public sealed record ConfirmedRecordingRelation(Guid StableTrackId, RecordingClassification Classification, long ConfirmationRevision);

/// <summary>Stores an owning Item's confirmed links and optional preferred alternative.</summary>
/// <remarks>2026-12-27: Retain the saved preference independently of audio availability for FR-TRACKVERSION-001#ac-confirmed-versions.</remarks>
public sealed record StoredRecordingVersions(Guid LibraryId, Guid SubjectTrackId, long Revision, Guid? PreferredTrackId,
    ImmutableArray<ConfirmedRecordingRelation> Relations);

/// <summary>Stores version choices against exact current native Item mappings.</summary>
/// <remarks>2026-12-27: Apply the native scope and optimistic recording edit contract for TR-TRACKVERSION-ARCH-001#ac-contract.</remarks>
public interface IRecordingVersionStore
{
    /// <summary>Returns the saved links for the identified Item in the matching local catalog.</summary>
    Task<Outcome<StoredRecordingVersions>> ReadVersionsAsync(RecordingCatalogScope scope, Guid subjectTrackId, CancellationToken token);

    /// <summary>Confirms or classifies a distinct alternate only while both reviewed mappings are current.</summary>
    Task<Outcome<StoredRecordingVersions>> ConfirmVersionAsync(NativeEntityKey subject, NativeEntityKey alternate,
        RecordingClassification classification, long expectedRevision, CancellationToken token);

    /// <summary>Saves an already-confirmed alternate or explicitly clears the preferred file.</summary>
    Task<Outcome<StoredRecordingVersions>> SaveVersionPreferenceAsync(NativeEntityKey subject, Guid? preferredTrackId,
        long expectedRevision, CancellationToken token);
}


/// <summary>Resolves a requested queue occurrence against its exact verified native catalog.</summary>
/// <remarks>2026-12-27: Use the scope and optional selected file independently of the queue entry for FR-TRACKVERSION-001#ac-album-precedence.</remarks>
public sealed record GetRecordingVersionDecision(RecordingCatalogScope Scope, QueueEntry Occurrence, RecordingSelectionMode Mode,
    Guid? ExplicitTrackId = null) : IQuery<RecordingVersionDecision>;
