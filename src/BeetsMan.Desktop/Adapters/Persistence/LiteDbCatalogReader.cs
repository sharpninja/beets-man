using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Reads cached catalog projections at the committed library feed revision.</summary>
/// <remarks>2026-11-24: Implement FR-LIBRARY-001#ac-browse and ac-offline using the desktop entity collections.</remarks>
/// <remarks>2026-11-24: Read the local tag baseline for FR-LIBRARY-002#ac-batch-local.</remarks>
/// <remarks>2026-11-24: Project staged maintenance in the owning desktop's working catalog for FR-LIBRARY-002#ac-batch-local and ac-batch-revert.</remarks>
/// <remarks>2026-11-30: Apply the same browsing rules to the selected agreement for FR-PEERSYNC-001#ac-committed-records.</remarks>
public sealed partial class LiteDbCatalogReader : IQueryHandler<BrowseCatalog, CatalogPage>,
    IQueryHandler<GetTrackAvailability, TrackAvailabilitySnapshot>, IPublishedPlaylistReader, ICachedTrackTags
{
    private const int DefaultPageSize = 100;
    private readonly LiteDbDesktopPlaylistStore store;
    private readonly Guid libraryId;
    private readonly Func<bool> isOffline;
    private readonly LocalCatalogMedia media;
    private readonly int pageSize;
    private readonly LibraryBatchScope? batchScope;

    /// <summary>Opens the query surface for one library and local music root.</summary>
    public LiteDbCatalogReader(LiteDbDesktopPlaylistStore store, Guid libraryId, string musicRoot, Func<bool> isOffline, int pageSize = DefaultPageSize,
        LibraryBatchScope? batchScope = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pageSize, 500);
        if (libraryId == Guid.Empty || !Path.IsPathFullyQualified(musicRoot))
            throw new ArgumentException("A library ID and an absolute music root are required.");
        if (batchScope is { } scope && (scope.LibraryId == Guid.Empty || scope.OriginInstanceId == Guid.Empty ||
            !scope.IsDirectPeer && scope.LibraryId != libraryId))
            throw new ArgumentException("The local batch must belong to this library and an identified desktop.", nameof(batchScope));
        this.store = store;
        this.libraryId = libraryId;
        this.isOffline = isOffline;
        this.pageSize = pageSize;
        this.batchScope = batchScope;
        media = new(musicRoot);
    }

    /// <inheritdoc />
    public async Task<Outcome<CatalogPage>> HandleAsync(BrowseCatalog query, RequestContext context, CancellationToken token)
    {
        if (await RefreshRegisteredReadAsync<CatalogPage>(token).ConfigureAwait(false) is { } failure)
            return failure;
        return await store.ReadAsync(database =>
        {
            var native = Volatile.Read(ref nativeCatalog);
            var local = ReadLocalMaintenance(context.OriginInstanceId);
            return Browse(query, new(libraryId, CatalogRevision(database, native), local, isOffline(), native?.Agreement,
                    native?.Snapshot ?? native?.Rows.Binding.LocalCatalogId),
                _ => ReadCatalogDocuments(database, local, native), (id, path) => ResolveNativeMedia(native, id, path).Availability,
                pageSize, token);
        }, token).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<Outcome<TrackAvailabilitySnapshot>> HandleAsync(GetTrackAvailability query, RequestContext context, CancellationToken token) =>
        store.ReadAsync<TrackAvailabilitySnapshot>(database =>
        {
            var native = Volatile.Read(ref nativeCatalog);
            var local = ReadLocalMaintenance(context.OriginInstanceId);
            var catalog = ReadCatalogDocuments(database, local, native);
            var result = ImmutableDictionary.CreateBuilder<Guid, TrackAvailability>();
            foreach (var id in query.TrackIds.IsDefault ? [] : query.TrackIds.Distinct())
            {
                token.ThrowIfCancellationRequested();
                result.Add(id, ResolveMedia(catalog, native, id).Availability);
            }
            return new Outcome<TrackAvailabilitySnapshot>.Success(new(CatalogRevision(database, native), result.ToImmutable()));
        }, token);

    /// <inheritdoc />
    public Task<Outcome<PublishedPlaylist>> ReadAsync(Guid playlistId, CancellationToken token) =>
        store.ReadAsync<PublishedPlaylist>(database =>
        {
            var playlist = Find(database.GetCollection<BsonDocument>("catalog_playlists"), playlistId);
            return playlist is null
                ? new Outcome<PublishedPlaylist>.Invalid([new("playlist-not-found", nameof(playlistId))])
                : new Outcome<PublishedPlaylist>.Success(new(new(playlistId, playlist["PlaylistRevision"].AsInt64),
                    playlist["Name"].AsString, PlaylistEntries(playlist)));
        }, token);

    /// <inheritdoc />
    public Task<Outcome<TrackTagSnapshot>> ReadCachedTrackTagsAsync(Guid trackId, CancellationToken token) =>
        ReadProjectedTrackTagsAsync(trackId, null, token);

    /// <summary>Reads the exact track from the active standalone native catalog for the local workspace.</summary>
    /// <remarks>2026-12-31: Supply the catalog tag snapshot to FR-PLAYBACKPROFILE-001#ac-track-details without a registered Host.</remarks>
    internal Task<Outcome<TrackTagSnapshot>> ReadStandaloneTrackTagsAsync(LibraryBatchScope scope, Guid trackId, CancellationToken token) =>
        ReadProjectedTrackTagsAsync(trackId, scope, token);

    /// <summary>Projects the cached tag values and revision from a single catalog snapshot.</summary>
    /// <remarks>2026-12-31: Fence the standalone read against replica changes, missing tracks and local removals for FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
    private Task<Outcome<TrackTagSnapshot>> ReadProjectedTrackTagsAsync(Guid trackId, LibraryBatchScope? standalone, CancellationToken token) =>
        store.ReadAsync<TrackTagSnapshot>(database =>
        {
            var native = Volatile.Read(ref nativeCatalog);
            if (standalone is { } scope && (native is not { Agreement: null, Resolve: null } || native.Rows.Binding.LibraryId != scope.LibraryId))
                return new Outcome<TrackTagSnapshot>.DependencyFailure("library-host-unconfigured", true);

            var maintenance = standalone is { } owner ? ReadLocalMaintenance(owner.OriginInstanceId) : LocalMaintenanceCatalog.Unscoped;
            var projection = ReadCatalogDocuments(database, maintenance, native);
            if (standalone is not null && (!native!.Rows.Tracks.ContainsKey(trackId) || !projection.IncludesTrack(trackId)))
                return new Outcome<TrackTagSnapshot>.Invalid([new("cached-track-tags-unavailable")]);

            var row = projection.Lookup(CatalogCategory.Tracks, trackId);
            if (row is null || !row["SourceRevision"].IsNumber || row["SourceRevision"].AsInt64 <= 0)
                return new Outcome<TrackTagSnapshot>.Invalid([new("cached-track-tags-unavailable")]);

            var album = row["AlbumId"].IsGuid ? projection.Lookup(CatalogCategory.Albums, row["AlbumId"].AsGuid) : null;
            var tags = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
            Add("title", ReadText(row, "Title"));
            Add("artist", projection.ArtistName(row["ArtistId"]));
            Add("album", row.ContainsKey("TagAlbum") ? ReadText(row, "TagAlbum") : album is null ? null : ReadText(album, "Title"));
            Add("albumartist", row.ContainsKey("TagAlbumArtist") ? ReadText(row, "TagAlbumArtist") :
                album is null ? null : projection.ArtistName(album["AlbumArtistId"]));
            Add("genre", ReadText(row, "Genre"));
            AddNumber("track", "TrackNumber");
            AddNumber("disc", "DiscNumber");
            AddNumber("year", "Year");
            return new Outcome<TrackTagSnapshot>.Success(new(trackId, projection.TrackRevision(trackId, row["SourceRevision"].AsInt64), tags.ToImmutable()));

            void Add(string name, string? value)
            {
                if (!string.IsNullOrEmpty(value))
                    tags.Add(name, value);
            }

            void AddNumber(string name, string field)
            {
                if (ReadInt(row, field) is > 0 and { } number)
                    tags.Add(name, number.ToString(CultureInfo.InvariantCulture));
            }
        }, token);

    /// <summary>Resolves playback for a visible track from its committed media path.</summary>
    public Task<Outcome<(TrackAvailability Availability, string? FullPath)>> ResolveTrackAsync(Guid trackId, CancellationToken token) =>
        store.ReadAsync<(TrackAvailability, string?)>(database =>
        {
            var native = Volatile.Read(ref nativeCatalog);
            var catalog = ReadCatalogDocuments(database, ReadLocalMaintenance(batchScope?.OriginInstanceId), native);
            return new Outcome<(TrackAvailability, string?)>.Success(ResolveMedia(catalog, native, trackId, verifyContent: true));
        }, token);

    private LocalMaintenanceCatalog ReadLocalMaintenance(Guid? origin) => batchScope is { } scope && origin == scope.OriginInstanceId
        ? store.ReadLocalMaintenanceCatalog(scope) : LocalMaintenanceCatalog.Unscoped;

    private (TrackAvailability Availability, string? FullPath) ResolveMedia(CatalogDocuments catalog, NativeCatalogState? native, Guid trackId,
        bool verifyContent = false) =>
        catalog.IncludesTrack(trackId) && catalog.Lookup(CatalogCategory.Tracks, trackId) is { } track
            ? ResolveNativeMedia(native, trackId, ReadText(track, "RelativePath"), verifyContent) : (TrackAvailability.Unknown, null);

    /// <summary>Initializes the library and grouping lookups at store open.</summary>
    internal static void EnsureIndexes(ILiteDatabase database)
    {
        foreach (var name in new[] { "catalog_artists", "catalog_albums", "catalog_tracks", "catalog_playlists" })
            database.GetCollection<BsonDocument>(name).EnsureIndex("LibraryId");
        var tracks = database.GetCollection<BsonDocument>("catalog_tracks");
        tracks.EnsureIndex("AlbumId");
        tracks.EnsureIndex("ArtistId");
        database.GetCollection<BsonDocument>("catalog_albums").EnsureIndex("AlbumArtistId");
    }

    /// <summary>Reads a selected agreement's catalog page with the Library's existing filter and paging rules.</summary>
    /// <remarks>2026-11-30: Include the agreement and exact snapshot in a shared cursor for TR-PEERSYNC-ARCH-001#ac-scoped-effects.</remarks>
    internal static Outcome<CatalogPage> BrowseShared(BrowseCatalog query, DirectCatalogBrowseState state,
        Func<IReadOnlyDictionary<CatalogCategory, Dictionary<Guid, BsonDocument>>> read, Func<Guid, string?, TrackAvailability> availability,
        CancellationToken token) => Browse(query, new(state.CatalogId, state.Revision, state.Local, state.Offline, state.AgreementId, state.SnapshotId),
            scope => CatalogDocuments.FromSnapshot(read(), scope.Local), availability, DefaultPageSize, token);

    /// <summary>Reads a filtered catalog page and validates the criteria and associated cursor.</summary>
    /// <remarks>2026-11-27: Apply grouping before paging and bind the cursor to it for FR-LIBRARY-003#ac-music-grouping.</remarks>
    private static Outcome<CatalogPage> Browse(BrowseCatalog query, BrowseScope scope, Func<BrowseScope, CatalogDocuments> read,
        Func<Guid, string?, TrackAvailability> availability, int pageSize, CancellationToken token)
    {
        if (!Enum.IsDefined(query.Category) || !Enum.IsDefined(query.Sort.Key) || !Enum.IsDefined(query.Sort.Grouping) ||
            query.Sort.Grouping != CatalogGrouping.None && query.Category is not (CatalogCategory.Library or CatalogCategory.Tracks or CatalogCategory.Search) ||
            query.Sort.Key == CatalogSortKey.PlaylistOrder && (query.Category != CatalogCategory.Tracks || query.Filter.PlaylistId is null))
            return new Outcome<CatalogPage>.Invalid([new("invalid-catalog-criteria")]);
        var offset = 0;
        if (query.Page is { } page)
        {
            var parsed = ParseCursor(page);
            if (parsed is null || parsed.LibraryId != scope.LibraryId || parsed.Category != query.Category || parsed.Filter != query.Filter ||
                parsed.Sort != query.Sort || parsed.Offset <= 0 || parsed.BatchOrigin != scope.Local.Origin || parsed.AgreementId != scope.AgreementId)
                return new Outcome<CatalogPage>.Invalid([new("invalid-catalog-cursor", nameof(query.Page))]);
            if (parsed.Revision != scope.Revision || parsed.BatchRevision != scope.Local.Revision || parsed.SnapshotId != scope.SnapshotId)
                return new Outcome<CatalogPage>.Conflict("stale-catalog-cursor", scope.Revision);
            offset = parsed.Offset;
        }

        var snapshot = read(scope);
        var next = GroupRows(OrderRows(snapshot, query, token), query.Sort.Grouping).Skip(offset).Take(pageSize + 1).ToArray();
        var cursor = next.Length > pageSize
            ? Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new Cursor(scope.LibraryId, query.Category, query.Filter, query.Sort,
                scope.Revision, checked(offset + pageSize), scope.Local.Origin, scope.Local.Revision, scope.AgreementId, scope.SnapshotId)))
            : null;
        var result = next.Take(pageSize).Select(row => Materialize(snapshot, query.Category, row, availability)).ToImmutableArray();
        return new Outcome<CatalogPage>.Success(new(query.Category, query.Filter, query.Sort, scope.Revision, result, cursor, scope.Offline));
    }

    /// <summary>Applies the requested catalog sort or the saved playlist's occurrence order.</summary>
    /// <remarks>2026-11-26: Do not collapse repeated playlist entries before paging for FR-LIBRARY-001#ac-browse.</remarks>
    /// <remarks>2026-11-26: Preserve playlist occurrences when browsing in a column's sort order for FR-LIBRARY-001#ac-browse.</remarks>
    /// <remarks>2026-11-27: Preserve each saved playlist occurrence in grouped track views for FR-LIBRARY-003#ac-music-grouping.</remarks>
    private static IEnumerable<Row> OrderRows(CatalogDocuments documents, BrowseCatalog query, CancellationToken token)
    {
        if (query.Sort.Key == CatalogSortKey.PlaylistOrder)
        {
            var rows = GetPlaylistRows(documents, query.Filter, token);
            return query.Sort.Descending ? rows.Reverse() : rows;
        }
        var candidates = query is { Category: CatalogCategory.Tracks, Filter.PlaylistId: not null } &&
            (query.Sort.PreservePlaylistOccurrences || query.Sort.Grouping != CatalogGrouping.None)
            ? GetPlaylistRows(documents, query.Filter, token)
            : GetRows(documents, query.Category, query.Filter, token);
        return OrderProjectedRows(candidates, static row => row, query.Category, query.Sort);
    }

    /// <summary>Applies the same shared column comparers to the entire ordinary or native result.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query and FR-MUSICGRID-001#ac-continuous-scroll sort projected rows before viewport ranges exist.</remarks>
    private static IEnumerable<T> OrderProjectedRows<T>(IEnumerable<T> candidates, Func<T, Row> project, CatalogCategory category, CatalogSort order)
    {
        var key = category is CatalogCategory.Artists or CatalogCategory.Albums or CatalogCategory.Playlists && order.Key == CatalogSortKey.TrackNumber
            ? CatalogSortKey.Title : order.Key;
        var sort = SortValue(key);
        var ordered = order.Descending
            ? candidates.OrderByDescending(row => sort(project(row)), CatalogValueComparer.Instance)
            : candidates.OrderBy(row => sort(project(row)), CatalogValueComparer.Instance);
        return ordered.ThenBy(row => project(row).Id);
    }

    /// <summary>Places tracks in ascending groups with missing values last, retaining row order within each group.</summary>
    /// <remarks>2026-11-27: Group filtered rows before selecting the page for FR-LIBRARY-003#ac-music-grouping.</remarks>
    private static IEnumerable<Row> GroupRows(IEnumerable<Row> rows, CatalogGrouping grouping)
    {
        if (grouping == CatalogGrouping.None)
            return rows;

        return rows.Select(row => (Row: row, Key: GroupValue(row, grouping)))
            .OrderBy(item => item.Key is null)
            .ThenBy(item => item.Key, CatalogValueComparer.Instance)
            .Select(item => item.Row);
    }

    /// <summary>Returns the comparable metadata value for a track group.</summary>
    /// <remarks>2026-11-27: Treat blank text as missing and compare release years numerically for FR-LIBRARY-003#ac-music-grouping.</remarks>
    private static IComparable? GroupValue(Row row, CatalogGrouping grouping)
    {
        if (grouping == CatalogGrouping.Year)
            return row.Year;

        var text = grouping switch
        {
            CatalogGrouping.Artist => row.Artist,
            CatalogGrouping.Album => row.Album,
            CatalogGrouping.Genre => row.Genre,
            _ => null
        };
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    /// <summary>Looks up each still-visible occurrence in playlist order using indexed track identities.</summary>
    private static IEnumerable<Row> GetPlaylistRows(CatalogDocuments documents, CatalogFilter filter, CancellationToken token)
    {
        var text = filter.Text?.Trim();
        foreach (var occurrence in PlaylistEntries(documents.Lookup(CatalogCategory.Playlists, filter.PlaylistId.GetValueOrDefault())))
        {
            token.ThrowIfCancellationRequested();
            if (!documents.IncludesTrack(occurrence.TrackId) || documents.Lookup(CatalogCategory.Tracks, occurrence.TrackId) is not { } track ||
                filter.ArtistId is { } artist && !HasId(track["ArtistId"], artist) ||
                filter.AlbumId is { } album && !HasId(track["AlbumId"], album))
                continue;
            var row = Project(documents, CatalogCategory.Tracks, track);
            if (MatchesText(row, text))
                yield return row with { PlaylistEntryId = occurrence.EntryId };
        }
    }

    private static IEnumerable<Row> GetRows(CatalogDocuments documents, CatalogCategory category, CatalogFilter filter, CancellationToken token)
    {
        var text = filter.Text?.Trim();
        var playlistIds = filter.PlaylistId is { } id
            ? PlaylistEntries(documents.Lookup(CatalogCategory.Playlists, id)).Select(entry => entry.TrackId).ToHashSet() : null;
        var source = category switch
        {
            CatalogCategory.Artists or CatalogCategory.Albums or CatalogCategory.Playlists => category,
            _ => CatalogCategory.Tracks
        };
        var (field, key) = category switch
        {
            CatalogCategory.Artists when filter.ArtistId is { } artist => ("_id", artist),
            CatalogCategory.Albums when filter.AlbumId is { } album => ("_id", album),
            CatalogCategory.Albums when filter.ArtistId is { } artist => ("AlbumArtistId", artist),
            CatalogCategory.Playlists when filter.PlaylistId is { } playlist => ("_id", playlist),
            not (CatalogCategory.Artists or CatalogCategory.Albums or CatalogCategory.Playlists) when filter.AlbumId is { } album => ("AlbumId", album),
            not (CatalogCategory.Artists or CatalogCategory.Albums or CatalogCategory.Playlists) when filter.ArtistId is { } artist => ("ArtistId", artist),
            _ => ((string?)null, Guid.Empty)
        };
        foreach (var doc in documents.Match(source, field, key))
        {
            token.ThrowIfCancellationRequested();
            if (category is not (CatalogCategory.Artists or CatalogCategory.Albums or CatalogCategory.Playlists) && !documents.IncludesTrack(doc["_id"].AsGuid))
                continue;
            var row = Project(documents, category, doc);
            if (category == CatalogCategory.Albums && filter.ArtistId is { } albumArtist && !HasId(doc["AlbumArtistId"], albumArtist))
                continue;
            if (category is CatalogCategory.Tracks or CatalogCategory.Library or CatalogCategory.Search &&
                ((filter.ArtistId is { } artist && !HasId(doc["ArtistId"], artist)) || (playlistIds is not null && !playlistIds.Contains(row.Id))))
                continue;
            if (!MatchesText(row, text))
                continue;
            yield return row;
        }
    }

    /// <summary>Reads metadata for a catalog row from the current documents.</summary>
    /// <remarks>2026-11-27: Project a positive release year when available for FR-LIBRARY-003#ac-music-grouping.</remarks>
    private static Row Project(CatalogDocuments documents, CatalogCategory category, BsonDocument doc)
    {
        var id = doc["_id"].AsGuid;
        if (category is CatalogCategory.Artists or CatalogCategory.Playlists)
        {
            var name = ReadText(doc, "Name") ?? string.Empty;
            return new(id, name, ReadText(doc, "SortName") ?? name, doc);
        }
        var title = ReadText(doc, "Title") ?? string.Empty;
        var artist = documents.ArtistName(doc[category == CatalogCategory.Albums ? "AlbumArtistId" : "ArtistId"]);
        var album = category == CatalogCategory.Albums ? null : documents.TrackAlbum(doc);
        return new(id, title, ReadText(doc, "SortTitle") ?? title, doc, artist, album, ReadText(doc, "Genre"),
            ReadInt(doc, "TrackNumber"), documents.TrackRating(id, ReadInt(doc, "Rating")),
            doc["DurationTicks"].IsNumber ? TimeSpan.FromTicks(doc["DurationTicks"].AsInt64) : null)
        {
            Year = ReadInt(doc, "Year") is > 0 and var year ? year : null
        };
    }

    /// <summary>Projects catalog metadata, cached availability, and the revision of a saved playlist.</summary>
    /// <remarks>2026-11-26: Use the stored playlist revision for STB03 and FR-LIBRARY-001#ac-browse while retaining the occurrence order.</remarks>
    /// <remarks>2026-11-27: Carry the track's release year for FR-LIBRARY-003#ac-music-grouping.</remarks>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-update-write carries exact mapped native Item or Album revisions for scoped previews.</remarks>
    private static CatalogRow Materialize(CatalogDocuments documents, CatalogCategory category, Row row, Func<Guid, string?, TrackAvailability> resolve)
    {
        var trackIds = category switch
        {
            CatalogCategory.Artists => documents.TracksFor("ArtistId", row.Id),
            CatalogCategory.Albums => documents.TracksFor("AlbumId", row.Id),
            CatalogCategory.Playlists => [.. PlaylistEntries(row.Document).Select(entry => entry.TrackId).Where(documents.IncludesTrack)],
            _ => [row.Id]
        };
        var isTrack = category is not (CatalogCategory.Artists or CatalogCategory.Albums or CatalogCategory.Playlists);
        var committed = isTrack ? ReadText(row.Document, "RelativePath") : null;
        var availability = isTrack ? resolve(row.Id, committed) : TrackAvailability.Unknown;
        var savedRevision = category == CatalogCategory.Playlists ? row.Document["PlaylistRevision"] : BsonValue.Null;
        return new(row.Id, row.Title, trackIds, row.Artist, row.Album, row.Genre, row.TrackNumber, row.Rating, row.Duration, availability,
            isTrack ? documents.TrackPath(row.Id, committed) : null)
        {
            SavedPlaylist = savedRevision.IsNumber && savedRevision.AsInt64 > 0 ? new(row.Id, savedRevision.AsInt64) : null,
            PlaylistEntryId = row.PlaylistEntryId,
            TrackRevision = isTrack && row.Document["SourceRevision"].IsNumber
                ? documents.TrackRevision(row.Id, row.Document["SourceRevision"].AsInt64) : 0,
            NativeEntityRevision = (isTrack || category == CatalogCategory.Albums) && documents.IsNative &&
                row.Document["SourceRevision"].IsNumber ? row.Document["SourceRevision"].AsInt64 : null,
            Year = isTrack ? row.Year : null
        };
    }

    /// <summary>Returns the revision of the persisted host or standalone catalog used by paging.</summary>
    /// <remarks>2026-11-26: Invalidate stale page cursors after FR-STARTUP-001#ac-local-index adds tracks.</remarks>
    /// <remarks>2026-11-30: Surface standalone publications after a mirrored baseline for FR-PEERSYNC-001#ac-committed-records.</remarks>
    private long Revision(ILiteDatabase database)
    {
        var checkpoints = database.GetCollection<BsonDocument>("sync_checkpoints");
        var host = checkpoints.FindById($"{libraryId:N}/catalog")?["AppliedRevision"].AsInt64;
        var local = checkpoints.FindById($"{libraryId:N}/local-catalog")?["AppliedRevision"].AsInt64 ?? 0;
        return store.IsStandalone ? Math.Max(host ?? 0, local) : host ?? local;
    }

    private BsonDocument? Find(ILiteCollection<BsonDocument> collection, Guid id) =>
        collection.FindById(id) is { } row && HasId(row["LibraryId"], libraryId) ? row : null;

    private static ImmutableArray<PlaylistEntry> PlaylistEntries(BsonDocument? doc) => doc?["Entries"].IsArray == true
        ? [.. doc["Entries"].AsArray.Select(LiteDbDesktopPlaylistStore.ReadPlaylistOccurrence)] : [];

    private static string? ReadText(BsonDocument doc, string field) => doc[field].IsString ? doc[field].AsString : null;
    private static int? ReadInt(BsonDocument doc, string field) => doc[field].IsNumber ? doc[field].AsInt32 : null;
    private static bool HasId(BsonValue value, Guid id) => value.IsGuid && value.AsGuid == id;
    private static bool Matches(string? value, string text) => value?.Contains(text, StringComparison.OrdinalIgnoreCase) == true;
    private static bool MatchesText(Row row, string? text) => string.IsNullOrEmpty(text) ||
        Matches(row.Title, text) || Matches(row.Artist, text) || Matches(row.Album, text);

    private static Func<Row, IComparable?> SortValue(CatalogSortKey key) => key switch
    {
        CatalogSortKey.TrackNumber => row => row.TrackNumber,
        CatalogSortKey.Artist => row => row.Artist,
        CatalogSortKey.Album => row => row.Album,
        CatalogSortKey.Genre => row => row.Genre,
        CatalogSortKey.Rating => row => row.Rating,
        CatalogSortKey.Duration => row => row.Duration,
        _ => row => row.SortTitle
    };

    private static Cursor? ParseCursor(string page)
    {
        if (page.Length > 16_384)
            return null;
        try { return JsonSerializer.Deserialize<Cursor>(Convert.FromBase64String(page)); }
        catch (Exception exception) when (exception is FormatException or JsonException) { return null; }
    }

    private sealed record BrowseScope(Guid LibraryId, long Revision, LocalMaintenanceCatalog Local, bool Offline, Guid? AgreementId = null, Guid? SnapshotId = null);

    private sealed record Cursor(Guid LibraryId, CatalogCategory Category, CatalogFilter Filter, CatalogSort Sort, long Revision, int Offset,
        Guid? BatchOrigin = null, long BatchRevision = 0, Guid? AgreementId = null, Guid? SnapshotId = null);

    private sealed record Row(Guid Id, string Title, string SortTitle, BsonDocument Document, string? Artist = null, string? Album = null,
        string? Genre = null, int? TrackNumber = null, int? Rating = null, TimeSpan? Duration = null)
    {
        internal Guid? PlaylistEntryId { get; init; }

        /// <summary>Gets the usable release year from the catalog document.</summary>
        /// <remarks>2026-11-27: Keep missing year distinct for FR-LIBRARY-003#ac-music-grouping.</remarks>
        internal int? Year { get; init; }
    }

    private sealed class CatalogValueComparer : IComparer<IComparable?>
    {
        public static CatalogValueComparer Instance { get; } = new();
        public int Compare(IComparable? x, IComparable? y) =>
            x is string left && y is string right ? StringComparer.OrdinalIgnoreCase.Compare(left, right) : Comparer<IComparable?>.Default.Compare(x, y);
    }

    private sealed class CatalogDocuments(LocalMaintenanceCatalog local, Func<CatalogCategory, Guid, BsonDocument?> lookup,
        Func<CatalogCategory, string?, Guid, IEnumerable<BsonDocument>> match, bool sharedSnapshot = false,
        Func<Guid, NativeTrackRatingSnapshot?>? nativeRatings = null)
    {
        private readonly Dictionary<Guid, string?> artistNames = [];
        private readonly Dictionary<Guid, string?> albumTitles = [];

        /// <summary>Identifies the mapped native snapshot that supplies its own entity revisions.</summary>
        /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-update-write differentiates native scope from legacy catalog snapshots.</remarks>
        internal bool IsNative => nativeRatings is not null;

        internal static CatalogDocuments FromStore(ILiteDatabase database, Guid libraryId, LocalMaintenanceCatalog local)
        {
            var artists = database.GetCollection<BsonDocument>("catalog_artists");
            var albums = database.GetCollection<BsonDocument>("catalog_albums");
            var tracks = database.GetCollection<BsonDocument>("catalog_tracks");
            var playlists = database.GetCollection<BsonDocument>("catalog_playlists");
            return new(local, (kind, id) => Collection(kind).FindById(id) is { } doc && HasId(doc["LibraryId"], libraryId) ? doc : null,
                (kind, field, id) => Collection(kind).Find(field is null ? Query.EQ("LibraryId", libraryId) : Query.EQ(field, id))
                    .Where(doc => HasId(doc["LibraryId"], libraryId)));

            ILiteCollection<BsonDocument> Collection(CatalogCategory kind) => kind switch
            {
                CatalogCategory.Artists => artists, CatalogCategory.Albums => albums, CatalogCategory.Playlists => playlists, _ => tracks
            };
        }

        internal static CatalogDocuments FromSnapshot(IReadOnlyDictionary<CatalogCategory, Dictionary<Guid, BsonDocument>> rows,
            LocalMaintenanceCatalog local, Func<Guid, NativeTrackRatingSnapshot?>? nativeRatings = null) => new(local,
                (kind, id) => rows.GetValueOrDefault(kind)?.GetValueOrDefault(id),
                (kind, field, id) => (rows.GetValueOrDefault(kind)?.Values ?? Enumerable.Empty<BsonDocument>())
                    .Where(doc => field is null || HasId(doc[field], id)), sharedSnapshot: true, nativeRatings);

        internal BsonDocument? Lookup(CatalogCategory kind, Guid id) => lookup(kind, id);
        internal IEnumerable<BsonDocument> Match(CatalogCategory kind, string? field, Guid id) => match(kind, field, id);
        public string? ArtistName(BsonValue id) => FindName(artistNames, id, CatalogCategory.Artists, "Name");
        /// <summary>Uses the selected catalog's explicit track album tag when present.</summary>
        /// <remarks>2026-11-30: Reflect metadata edits in the shared Library for FR-PEERSYNC-001#ac-committed-records.</remarks>
        public string? TrackAlbum(BsonDocument track) => sharedSnapshot && track.ContainsKey("TagAlbum") ? ReadText(track, "TagAlbum") :
            FindName(albumTitles, track["AlbumId"], CatalogCategory.Albums, "Title");
        /// <summary>Filters tombstoned shared rows and private staged removals from Library projections.</summary>
        /// <remarks>2026-11-30: Preserve existing playlist membership while filtering the visible grid for FR-PEERSYNC-001#ac-committed-records.</remarks>
        public bool IncludesTrack(Guid trackId) => local.Includes(trackId) && (!sharedSnapshot || Lookup(CatalogCategory.Tracks, trackId) is not null);
        public string? TrackPath(Guid trackId, string? committed) => local.RelativePath(trackId, committed);

        /// <summary>Reads the effective rating before ordering rows for FR-LIBRARY-003#ac-rating-batch.</summary>
        public int? TrackRating(Guid trackId, int? committed) =>
            local.Rating(trackId, nativeRatings is null ? committed : nativeRatings(trackId)?.Accepted?.Rating);

        /// <summary>Gets the current app-owned native precondition for a displayed track.</summary>
        /// <remarks>2026-12-05: FR-LIBRARY-003#ac-track-rating shows the newest accepted native mapping revision.</remarks>
        public long TrackRevision(Guid trackId, long committed) => nativeRatings?.Invoke(trackId)?.CurrentTrackRevision ?? committed;

        public ImmutableArray<Guid> TracksFor(string field, Guid id) =>
            [.. Match(CatalogCategory.Tracks, field, id)
                .OrderBy(doc => ReadInt(doc, "TrackNumber")).ThenBy(doc => doc["_id"].AsGuid).Select(doc => doc["_id"].AsGuid).Where(IncludesTrack)];

        private string? FindName(Dictionary<Guid, string?> cache, BsonValue id, CatalogCategory kind, string field)
        {
            if (!id.IsGuid)
                return null;
            if (!cache.TryGetValue(id.AsGuid, out var name))
            {
                name = Lookup(kind, id.AsGuid) is { } doc ? ReadText(doc, field) : null;
                cache.Add(id.AsGuid, name);
            }
            return name;
        }
    }
}
