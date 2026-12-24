using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    private sealed partial class DirectPeerAgreements
    {
        private static readonly CatalogEntityKind[] BaselineKinds =
            [CatalogEntityKind.Artist, CatalogEntityKind.Album, CatalogEntityKind.Track, CatalogEntityKind.Playlist, CatalogEntityKind.Favorite, CatalogEntityKind.Play];

        /// <summary>Enumerates only live committed records under the shared library, excluding private edits.</summary>
        /// <remarks>2026-11-29: Pin the selected source catalog under its write lane for FR-PEERSYNC-001#ac-library-baseline.</remarks>
        public IEnumerable<CatalogSnapshotRecord> ReadBaselineSource(Guid libraryId, DirectPeerRecordKinds kinds)
        {
            Check();
            foreach (var kind in BaselineKinds.Where(kind => DirectPeerBaselineProtocol.Allowed(kind, kinds)))
            {
                var table = database.GetCollection<BsonDocument>(CatalogProjectionName(kind));
                var rows = table.Find(Query.EQ("LibraryId", libraryId));
                if (kind is CatalogEntityKind.Favorite or CatalogEntityKind.Play)
                    rows = rows.Where(row => string.Equals(row["Kind"].AsString, kind.ToString(), StringComparison.Ordinal) &&
                        !(row["Deleted"].IsBoolean && row["Deleted"].AsBoolean));
                foreach (var row in rows.OrderBy(row => ReadPeerId(row["_id"])))
                    yield return new(row["SourceRevision"].AsInt64,
                        new(kind, CatalogEntityOperation.Upsert, ReadPeerId(row["_id"]), ReadBaselineEntity(kind, row)));
            }
        }

        internal static CatalogReplicaEntity ReadBaselineEntity(CatalogEntityKind kind, BsonDocument row) => kind switch
        {
            CatalogEntityKind.Artist => new ReplicaArtist(row["Name"].AsString, Text(row, "SortName")),
            CatalogEntityKind.Album => new ReplicaAlbum(row["Title"].AsString, Text(row, "SortTitle"), Id(row, "AlbumArtistId")),
            CatalogEntityKind.Track => new ReplicaTrack(row["Title"].AsString, row["RelativePath"].AsString, Id(row, "ArtistId"), Id(row, "AlbumId"),
                Text(row, "SortTitle"), Text(row, "Genre"), Number(row, "TrackNumber"), Number(row, "DiscNumber"), Number(row, "Year"), Number(row, "Rating"),
                row["DurationTicks"].IsNumber ? row["DurationTicks"].AsInt64 : null, row.ContainsKey("TagAlbum"), Text(row, "TagAlbum"),
                row.ContainsKey("TagAlbumArtist"), Text(row, "TagAlbumArtist")),
            CatalogEntityKind.Playlist => new ReplicaPlaylist(row["Name"].AsString, row["PlaylistRevision"].AsInt64,
                [.. row["Entries"].AsArray.Select(ReadPlaylistOccurrence).Select(entry => new PlaylistEntryData(
                    entry.EntryId, entry.TrackId, entry.AlbumContextId))]),
            CatalogEntityKind.Favorite => new ReplicaFavorite(ReadPeerId(row["TrackId"])),
            CatalogEntityKind.Play => new ReplicaPlay(ReadPeerId(row["TrackId"]), new(row["PlayedAtUtcTicks"].AsInt64, TimeSpan.Zero)),
            _ => throw InvalidBaseline()
        };

        private static string? Text(BsonDocument row, string name) => row[name].IsString ? row[name].AsString : null;
        private static Guid? Id(BsonDocument row, string name) => row[name].IsNull ? null : ReadPeerId(row[name]);
        private static int? Number(BsonDocument row, string name) => row[name].IsNumber ? row[name].AsInt32 : null;
    }
}
