using System.Globalization;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbCatalogReader
{
    private NativeCatalogState? nativeCatalog;
    private Func<CancellationToken, Task<Outcome<NativeLibraryActivation>>>? refreshRegisteredNative;

    /// <summary>Identifies whether this Library view is using a registered native replica.</summary>
    internal bool HasRegisteredNativeSelection => Volatile.Read(ref nativeCatalog) is { Agreement: not null, Resolve: null };
    /// <summary>Returns the checked Registered projection identity for the selected rating review.</summary>
    internal (Guid AgreementId, Guid SnapshotId, Guid LocalCatalogId)? SelectedRegisteredRatingScope =>
        Volatile.Read(ref nativeCatalog) is { Agreement: { } agreement, Snapshot: { } snapshot, Resolve: null } state
            ? (agreement, snapshot, state.Rows.Binding.LocalCatalogId) : null;

    /// <summary>Reads a label from the currently selected Registered native projection without refreshing it.</summary>
    internal string? ReadRegisteredRatingTrackTitle(Guid trackId) =>
        Volatile.Read(ref nativeCatalog) is { Agreement: not null, Snapshot: not null, Resolve: null } state &&
        state.Rows.Tracks.TryGetValue(trackId, out var track) && ReadText(track, "Title") is { } title && !string.IsNullOrWhiteSpace(title) ? title : null;

    /// <summary>Identifies the verified native catalog available to seed a complete Direct replica.</summary>
    internal Guid? ActiveNativeLocalCatalogId => Volatile.Read(ref nativeCatalog)?.Rows.Binding.LocalCatalogId;

    /// <summary>Matches a writable command's durable scope with the native projection currently in use.</summary>
    internal bool UsesNativeSelection(NativeLibraryBinding binding, Guid agreement, Guid snapshot) =>
        Volatile.Read(ref nativeCatalog) is { } state && state.Agreement == agreement && state.Snapshot == snapshot && state.Rows.Binding == binding;

    /// <summary>Checks that an app-owned playlist route points to the locally activated Registered catalog.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-full-replica keeps the durable approval and current Library selection aligned.</remarks>
    internal bool UsesNativeSelection(Guid localCatalog, Guid agreement, Guid snapshot) =>
        Volatile.Read(ref nativeCatalog) is { Resolve: null } state && state.Agreement == agreement && state.Snapshot == snapshot &&
        state.Rows.Binding.LocalCatalogId == localCatalog;

    /// <summary>Installs the registered owner readback used when opening a new Library result.</summary>
    internal void UseRegisteredNativeReadback(Func<CancellationToken, Task<Outcome<NativeLibraryActivation>>> refresh) =>
        refreshRegisteredNative = refresh;

    private async Task<Outcome<T>?> RefreshRegisteredReadAsync<T>(CancellationToken token)
    {
        if (!HasRegisteredNativeSelection || refreshRegisteredNative is not { } refresh)
            return null;
        var read = await refresh(token).ConfigureAwait(false);
        return read switch
        {
            Outcome<NativeLibraryActivation>.Success { Value.Active: true } => null,
            Outcome<NativeLibraryActivation>.Success => new Outcome<T>.Conflict("native-registered-activation-changed", null),
            _ => LiteDbDesktopPlaylistStore.DirectCatalogFailure<NativeLibraryActivation, T>(read)
        };
    }

    /// <summary>Publishes the checked native read view only after the caller verifies the profile cutover.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-legacy-selection preserves the earlier catalog until the explicit profile and reference migration are accepted.</remarks>
    internal void ActivateNativeCatalog(NativeWorkspaceRows next, Guid? agreement = null, Guid? snapshot = null,
        Func<Guid, string?, (TrackAvailability Availability, string? FullPath)>? resolve = null)
    {
        if (next.Binding.LibraryId != libraryId)
            throw new ArgumentException("The native catalog belongs to another library.", nameof(next));

        NativeCatalogState? current;
        NativeCatalogState updated;
        do
        {
            current = Volatile.Read(ref nativeCatalog);
            if (current is not null && current.Rows.Binding.LocalCatalogId != next.Binding.LocalCatalogId)
                throw new ArgumentException("The native catalog belongs to another profile selection.", nameof(next));
            if (current is not null && current.Agreement == agreement && current.Snapshot == snapshot &&
                current.Rows.Binding == next.Binding && SameRows(current.Rows.Artists, next.Artists) &&
                SameRows(current.Rows.Albums, next.Albums) && SameRows(current.Rows.Tracks, next.Tracks))
                return;
            updated = new(next, checked((current?.Revision ?? 0) + 1), agreement, snapshot, resolve);
        } while (!ReferenceEquals(Interlocked.CompareExchange(ref nativeCatalog, updated, current), current));
    }

    private CatalogDocuments ReadCatalogDocuments(ILiteDatabase database, LocalMaintenanceCatalog local, NativeCatalogState? state)
    {
        if (state is null)
            return CatalogDocuments.FromStore(database, libraryId, local);

        var playlists = database.GetCollection<BsonDocument>("catalog_playlists")
            .Find(Query.EQ("LibraryId", libraryId)).ToDictionary(row => row["_id"].AsGuid);
        var rows = state.Rows;
        var (tracks, artists) = WorkingNativeTrackRows(rows, local);
        var ratings = new Dictionary<Guid, NativeTrackRatingSnapshot?>();
        return CatalogDocuments.FromSnapshot(new Dictionary<CatalogCategory, Dictionary<Guid, BsonDocument>>
        {
            [CatalogCategory.Artists] = artists,
            [CatalogCategory.Albums] = rows.Albums,
            [CatalogCategory.Tracks] = tracks,
            [CatalogCategory.Library] = tracks,
            [CatalogCategory.Search] = tracks,
            [CatalogCategory.Playlists] = playlists
        }, local, id =>
        {
            if (!rows.RatingTargets.TryGetValue(id, out var target))
                return null;
            if (!ratings.TryGetValue(id, out var rating))
                ratings[id] = rating = store.ReadNativeRatingForBrowse(target);
            return rating;
        });
    }

    private static (Dictionary<Guid, BsonDocument> Tracks, Dictionary<Guid, BsonDocument> Artists) WorkingNativeTrackRows(
        NativeWorkspaceRows rows, LocalMaintenanceCatalog local)
    {
        if (local.TagEdits.Count == 0)
            return (rows.Tracks, rows.Artists);
        var tracks = new Dictionary<Guid, BsonDocument>(rows.Tracks);
        var artists = new Dictionary<Guid, BsonDocument>(rows.Artists);
        foreach (var (trackId, patch) in local.TagEdits)
        {
            if (!tracks.TryGetValue(trackId, out var existing))
                continue;
            var working = new BsonDocument(existing);
            foreach (var (field, value) in patch)
            {
                switch (field)
                {
                    case "title": SetText("Title", value); break;
                    case "album": SetText("TagAlbum", value); break;
                    case "albumartist": SetText("TagAlbumArtist", value); break;
                    case "genre": SetText("Genre", value); break;
                    case "year": SetNumber("Year", value); break;
                    case "track": SetNumber("TrackNumber", value); break;
                    case "disc": SetNumber("DiscNumber", value); break;
                    case "artist":
                        if (string.IsNullOrEmpty(value))
                        {
                            working["ArtistId"] = BsonValue.Null;
                            break;
                        }
                        var artistId = NativeWorkspaceCatalog.ArtistId(rows.Binding.LibraryId, value);
                        working["ArtistId"] = artistId;
                        artists.TryAdd(artistId, new BsonDocument { ["_id"] = artistId, ["Name"] = value });
                        break;
                }
            }
            tracks[trackId] = working;

            void SetText(string key, string? value) => working[key] = value is null ? BsonValue.Null : new BsonValue(value);
            void SetNumber(string key, string? value) => working[key] = int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                ? new BsonValue(number) : BsonValue.Null;
        }
        return (tracks, artists);
    }

    // The first native publication fences the legacy revisions. Subsequent reads also observe listener publication.
    private long CatalogRevision(ILiteDatabase database, NativeCatalogState? state) =>
        state is null ? Revision(database) : checked(Revision(database) + state.Revision);

    private static bool SameRows(Dictionary<Guid, BsonDocument> current, Dictionary<Guid, BsonDocument> next) =>
        next.Count == current.Count && next.All(row => current.TryGetValue(row.Key, out var before) && before.Equals(row.Value));

    private (TrackAvailability Availability, string? FullPath) ResolveNativeMedia(NativeCatalogState? native, Guid id, string? path,
        bool verifyContent = false)
    {
        if (native?.Resolve is { } resolve) return resolve(id, path);
        if (native is null) return media.Resolve(path);
        return store.ReadRegisteredNativeMediaAvailability(native.Rows.Binding, id, path, verifyContent) ?? native.Rows.Media.Resolve(path);
    }

    internal string? NativeRelativePath(Guid trackId) =>
        Volatile.Read(ref nativeCatalog)?.Rows.Tracks.TryGetValue(trackId, out var track) == true ? ReadText(track, "RelativePath") : null;

    /// <summary>Reads a label only from the verified native projection that owns the selected conflict.</summary>
    internal string? ReadNativeConflictTrackTitle(DirectNativeRatingConflictToken reviewed)
    {
        var state = Volatile.Read(ref nativeCatalog);
        if (state is null || state.Agreement != reviewed.Scope.AgreementId || state.Snapshot != reviewed.Scope.BaselineSnapshotId ||
            state.Rows.Binding.LibraryId != reviewed.Scope.LibraryId || state.Rows.Binding.LocalCatalogId != reviewed.LocalCatalogId ||
            !state.Rows.Tracks.TryGetValue(reviewed.StableTrackId, out var track))
            return null;
        var title = ReadText(track, "Title");
        return string.IsNullOrWhiteSpace(title) ? null : title;
    }

    private sealed record NativeCatalogState(NativeWorkspaceRows Rows, long Revision, Guid? Agreement, Guid? Snapshot,
        Func<Guid, string?, (TrackAvailability Availability, string? FullPath)>? Resolve);
}

public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Reads native rating and revision while the catalog read already holds the store lane.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-003#ac-track-rating reads stars from the app-owned accepted rating without duplicating a native track.</remarks>
    internal NativeTrackRatingSnapshot? ReadNativeRatingForBrowse(NativeTrackRatingTarget target) =>
        FindExactNativeRatedItem(target) is { } mapping ? ReadNativeRatingSnapshot(target, mapping) : null;
}
