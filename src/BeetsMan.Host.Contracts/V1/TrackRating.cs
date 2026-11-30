using System.Text.Json.Serialization;

namespace BeetsMan.Host.Contracts.V1;

/// <summary>Submits an exact revision-pinned nullable track rating from a registered desktop.</summary>
/// <remarks>2026-11-27: Define the versioned direct write for FR-LIBRARY-003#ac-track-rating and TEST-LIBRARY-005.</remarks>
public sealed record SetTrackRatingRequest(Guid OriginInstanceId, Guid OperationId, long ExpectedTrackRevision,
    [property: JsonRequired] int? Rating);

/// <summary>Identifies the accepted catalog value, originating operation and committed revision.</summary>
/// <remarks>2026-11-27: Bind host response scope and replay for FR-LIBRARY-003#ac-track-rating.</remarks>
public sealed record SetTrackRatingReceipt(Guid LibraryId, Guid OriginInstanceId, Guid OperationId, Guid TrackId, long TrackRevision,
    [property: JsonRequired] int? Rating);

/// <summary>Returns the committed rating and the revision of the selected track.</summary>
/// <remarks>2026-11-27: Reload the authoritative value after a stale edit for FR-LIBRARY-003#ac-track-rating.</remarks>
public sealed record TrackRatingSnapshot(Guid LibraryId, Guid TrackId, long TrackRevision, [property: JsonRequired] int? Rating);

/// <summary>Addresses the authenticated track rating command.</summary>
/// <remarks>2026-11-27: Keep the existing catalog routes and add the rating write for FR-LIBRARY-003#ac-track-rating.</remarks>
public static class TrackRatingRoutes
{
    public const string Pattern = "/api/v1/libraries/{libraryId:guid}/tracks/{trackId:guid}/rating";

    /// <summary>Builds the rating path for the selected library and track.</summary>
    public static string Path(Guid library, Guid track) => $"api/v1/libraries/{library:D}/tracks/{track:D}/rating";
}
