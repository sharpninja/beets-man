using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Application.Library;

/// <summary>Identifies the Library category being browsed.</summary>
/// <remarks>2026-11-24: Implement the request and result types for FR-LIBRARY-001#ac-browse and ac-offline.</remarks>
public enum CatalogCategory { Library, Artists, Albums, Tracks, Playlists, Search }

/// <summary>Specifies the stored catalog sort key.</summary>
public enum CatalogSortKey { TrackNumber, Title, Artist, Album, Genre, Rating, Duration, PlaylistOrder }

/// <summary>Specifies the metadata used to group track rows before paging.</summary>
/// <remarks>2026-11-27: Define the grouping choices for FR-LIBRARY-003#ac-music-grouping.</remarks>
public enum CatalogGrouping { None, Artist, Album, Genre, Year }

/// <summary>Defines the criteria captured when a catalog read begins.</summary>
public sealed record CatalogFilter(string? Text = null, Guid? ArtistId = null, Guid? AlbumId = null, Guid? PlaylistId = null);

/// <summary>Defines a deterministic catalog order.</summary>
public sealed record CatalogSort(CatalogSortKey Key, bool Descending = false)
{
    /// <summary>Sorts individual occurrences when displaying a saved playlist's Details grid.</summary>
    /// <remarks>2026-11-26: Preserve repeated entries under column sorting for FR-LIBRARY-001#ac-browse.</remarks>
    public bool PreservePlaylistOccurrences { get; init; }

    /// <summary>Gets the group key that precedes the row sort and scopes the next-page cursor.</summary>
    /// <remarks>2026-11-27: Preserve ungrouped browse by default for FR-LIBRARY-003#ac-music-grouping.</remarks>
    public CatalogGrouping Grouping { get; init; }
}

/// <summary>Describes local playback availability.</summary>
public enum TrackAvailability { Unknown, Downloaded, Pending, Unavailable }

/// <summary>Represents one stable catalog record and its presentation metadata.</summary>
/// <remarks>2026-11-24: Expose the effective track path separately from physical playback availability for FR-LIBRARY-002#ac-batch-local and ac-batch-revert.</remarks>
public sealed record CatalogRow(Guid Id, string Title, ImmutableArray<Guid> TrackIds, string? Artist = null,
    string? Album = null, string? Genre = null, int? TrackNumber = null, int? Rating = null, TimeSpan? Duration = null,
    TrackAvailability Availability = TrackAvailability.Unknown, string? RelativePath = null)
{
    /// <summary>Gets the displayed revision for a saved playlist row.</summary>
    /// <remarks>2026-11-26: Carry the exact playlist version for STB03 edits and FR-LIBRARY-001#ac-browse.</remarks>
    public PlaylistVersion? SavedPlaylist { get; init; }

    /// <summary>Gets the distinct occurrence identity on a saved playlist's Details page.</summary>
    /// <remarks>2026-11-26: Keep repeated tracks selectable as separate rows for FR-LIBRARY-001#ac-browse.</remarks>
    public Guid? PlaylistEntryId { get; init; }

    /// <summary>Gets the source revision of a track row, including repeated occurrences of that track.</summary>
    /// <remarks>2026-11-27: Pin the grid's rating edit to the displayed track for FR-LIBRARY-003#ac-track-rating.</remarks>
    public long TrackRevision { get; init; }

    /// <summary>Gets the exact native mapping revision of a projected Item or Album.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag and ac-native-update-write pin the selected native entity independently of rating state.</remarks>
    public long? NativeEntityRevision { get; init; }

    /// <summary>Gets the track's release year when known.</summary>
    /// <remarks>2026-11-27: Project nullable release year for FR-LIBRARY-003#ac-music-grouping.</remarks>
    public int? Year { get; init; }
}

/// <summary>Contains one coherent page of catalog records.</summary>
public sealed record CatalogPage(CatalogCategory Category, CatalogFilter Filter, CatalogSort Sort, long Revision,
    ImmutableArray<CatalogRow> Rows, string? NextPage = null, bool IsOffline = false);

/// <summary>Contains availability for the requested identities at one catalog revision.</summary>
public sealed record TrackAvailabilitySnapshot(long Revision, ImmutableDictionary<Guid, TrackAvailability> Tracks);

/// <summary>Contains the effective favorite and its replication status.</summary>
public sealed record FavoriteState(Guid TrackId, bool IsFavorite, long Revision, bool PendingSync);

/// <summary>Reads a filtered category or the next page of that category.</summary>
public sealed record BrowseCatalog(CatalogCategory Category, CatalogFilter Filter, CatalogSort Sort, string? Page = null) : IQuery<CatalogPage>;

/// <summary>Reads local playback availability for the specified tracks.</summary>
public sealed record GetTrackAvailability(ImmutableArray<Guid> TrackIds) : IQuery<TrackAvailabilitySnapshot>;

/// <summary>Updates one track's favorite at its expected revision.</summary>
public sealed record SetFavorite(Guid TrackId, bool IsFavorite, long ExpectedRevision) : ICommand<FavoriteState>;

/// <summary>Reads a shared favorite with any pending local edit applied.</summary>
/// <remarks>2026-11-25: Surface offline favorite state for FR-RECORDS-001#ac-offline.</remarks>
public sealed record GetFavorite(Guid TrackId) : IQuery<FavoriteState>;
