using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using LiteDB;
using Xunit;
using static BeetsMan.Desktop.Tests.CatalogGroupingAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Binds the proven grouping fixture to the real desktop query and LiteDB catalog.</summary>
/// <remarks>2026-11-27: Cover filtered grouping, occurrence identity and page cursors for FR-LIBRARY-003#ac-music-grouping and TEST-LIBRARY-005.</remarks>
public sealed class CatalogGroupingIntegrationTests
{
    private static readonly Guid Library = Id(1, 1);
    private static readonly Guid Playlist = Id(1, 2);

    /// <summary>Verifies exact grouped pages and checks the original saved playlist afterward.</summary>
    /// <remarks>2026-11-27: Use the same input and expectations as the grouping mock gate for TEST-LIBRARY-005.</remarks>
    [Theory]
    [InlineData("None", false)]
    [InlineData("Artist", false)]
    [InlineData("Album", false)]
    [InlineData("Genre", false)]
    [InlineData("Year", false)]
    [InlineData("Year", true)]
    public async Task Catalog_GroupsFilteredRowsBeforePaging(string grouping, bool descending)
    {
        var root = Directory.CreateTempSubdirectory("beets-grouping-");
        var path = Path.Combine(root.FullName, "catalog.db");
        var token = TestContext.Current.CancellationToken;
        try
        {
            Seed(path);
            using var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false);
            var reader = new LiteDbCatalogReader(store, Library, root.FullName, () => true, pageSize: 2);
            var dispatcher = new RequestDispatcher.Builder().RegisterQuery<BrowseCatalog, CatalogPage>(reader).Build();
            var context = new RequestContext(Guid.NewGuid(), null);
            var entries = Enumerable.Range(1, PlaylistTracks.Length).ToDictionary(index => Id(index, 3));

            await VerifyReadAsync(grouping, descending, async (key, reverse, cursor) =>
            {
                var criteria = new CatalogSort(CatalogSortKey.Title, reverse)
                {
                    Grouping = Enum.Parse<CatalogGrouping>(key),
                    PreservePlaylistOccurrences = grouping == "None"
                };
                var query = new BrowseCatalog(CatalogCategory.Tracks, new("Set", PlaylistId: Playlist), criteria, cursor);
                var outcome = await dispatcher.QueryAsync(query, context, token);
                if (outcome is Outcome<CatalogPage>.Invalid invalid)
                {
                    Assert.Equal("invalid-catalog-cursor", Assert.Single(invalid.Issues).Code);
                    return new([], null, CursorRejected: true);
                }

                var page = Assert.IsType<Outcome<CatalogPage>.Success>(outcome).Value;
                Assert.Equal(query.Filter, page.Filter);
                Assert.Equal(criteria, page.Sort);
                return new([.. page.Rows.Select(row => (entries[Assert.IsType<Guid>(row.PlaylistEntryId)], row.Year))], page.NextPage);
            }, async () =>
            {
                var saved = Assert.IsType<Outcome<PublishedPlaylist>.Success>(await reader.ReadAsync(Playlist, token)).Value;
                Assert.Equal(new PlaylistVersion(Playlist, 4), saved.Version);
                Assert.Equal(PlaylistTracks.Select(key => Id(key, 4)), saved.Entries.Select(entry => entry.TrackId));
                return [.. saved.Entries.Select(entry => entries[entry.EntryId])];
            });
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    /// <summary>Stores the pinning fixture including the pre-existing track with no release-year field.</summary>
    /// <remarks>2026-11-27: Seed independent persisted metadata and playlist occurrences for TEST-LIBRARY-005.</remarks>
    private static void Seed(string path)
    {
        using (LiteDbDesktopPlaylistStore.Open(path, allowCreate: true)) { }
        using var db = new LiteDatabase(path);
        var artists = db.GetCollection<BsonDocument>("catalog_artists");
        var albums = db.GetCollection<BsonDocument>("catalog_albums");
        var tracks = db.GetCollection<BsonDocument>("catalog_tracks");
        var artistIds = new Dictionary<string, Guid>(StringComparer.Ordinal) { ["Amber"] = Id(1, 5), ["Zulu"] = Id(2, 5) };
        var albumIds = new Dictionary<string, Guid>(StringComparer.Ordinal) { ["A-Side"] = Id(1, 6), ["B-Side"] = Id(2, 6) };
        foreach (var artist in artistIds)
            artists.Insert(new BsonDocument { ["_id"] = artist.Value, ["LibraryId"] = Library, ["Name"] = artist.Key });
        foreach (var album in albumIds)
            albums.Insert(new BsonDocument { ["_id"] = album.Value, ["LibraryId"] = Library, ["Title"] = album.Key });
        foreach (var track in Tracks)
        {
            var row = new BsonDocument { ["_id"] = Id(track.Key, 4), ["LibraryId"] = Library, ["Title"] = track.Title };
            if (track.Artist is { } artist)
                row["ArtistId"] = artistIds[artist];
            if (track.Album is { } album)
                row["AlbumId"] = albumIds[album];
            if (track.Genre is { } genre)
                row["Genre"] = genre;
            if (track.Year is { } year)
                row["Year"] = year;
            tracks.Insert(row);
        }

        db.GetCollection<BsonDocument>("catalog_playlists").Insert(new BsonDocument
        {
            ["_id"] = Playlist, ["LibraryId"] = Library, ["Name"] = "Test catalog grouping", ["PlaylistRevision"] = 4L,
            ["Entries"] = new BsonArray(PlaylistTracks.Select((key, index) =>
                new BsonDocument { ["EntryId"] = Id(index + 1, 3), ["TrackId"] = Id(key, 4) }))
        });
    }

    /// <summary>Produces distinct fixture identities for each kind of catalog row.</summary>
    private static Guid Id(int key, short kind) => new(key, kind, 0, 0, 0, 0, 0, 0, 0, 0, 0);
}
