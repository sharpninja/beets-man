using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Application.Library;

/// <summary>Reads the selected track rating after applying the originating desktop's pending edits.</summary>
/// <remarks>2026-11-27: Define the reload query for FR-LIBRARY-003#ac-track-rating and TEST-LIBRARY-005.</remarks>
public sealed record GetTrackRating(Guid TrackId) : IQuery<TrackRatingState>;

/// <summary>Sets one through five stars, or clears the selection with a null rating.</summary>
/// <remarks>2026-11-27: Require the displayed track revision for FR-LIBRARY-003#ac-track-rating and TEST-LIBRARY-005.</remarks>
public sealed record SetTrackRating(Guid TrackId, long ExpectedTrackRevision, int? Rating) : ICommand<TrackRatingState>
{
    public Guid? SourceOccurrenceId { get; init; }
}

/// <summary>Describes the accepted rating and its track revision, with an optional private stage receipt.</summary>
/// <remarks>2026-11-27: Distinguish direct acceptance and local staging for FR-LIBRARY-003#ac-rating-batch and TEST-LIBRARY-005.</remarks>
public sealed record TrackRatingState(Guid TrackId, int? Rating, long TrackRevision, LibraryBatchStageReceipt? Stage = null);

/// <summary>Reads the working rating for one track in the originating desktop's catalog.</summary>
/// <remarks>2026-11-27: Keep the local batch projection inside the catalog store for TR-LIBRARY-GRID-001 and FR-LIBRARY-003#ac-rating-batch.</remarks>
public interface ITrackRatingReader
{
    /// <summary>Reads the current scoped rating, revision and pending stage if present.</summary>
    Task<Outcome<TrackRatingState>> ReadRatingAsync(LibraryBatchScope scope, Guid trackId, CancellationToken token);
}

/// <summary>Writes the rating to the configured authoritative catalog and returns the original operation result on replay.</summary>
/// <remarks>2026-11-27: Define the standalone and connected publication port for FR-LIBRARY-003#ac-track-rating and TEST-LIBRARY-005.</remarks>
public interface ITrackRatingWriter
{
    /// <summary>Changes the track at the expected revision within the given library and operation scope.</summary>
    Task<Outcome<TrackRatingState>> WriteRatingAsync(LibraryBatchScope scope, SetTrackRating edit, Guid operation, CancellationToken token);
}
