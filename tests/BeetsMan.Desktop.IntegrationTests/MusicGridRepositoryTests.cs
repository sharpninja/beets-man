using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using LiteDB;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Verifies the registered continuous-result operations against the real scoped LiteDB catalog.</summary>
/// <remarks>2026-12-04: Exercise complete membership and stale identity rejection for TR-MUSICGRID-ARCH-001.</remarks>
public sealed class MusicGridRepositoryTests
{
    [Theory]
    [InlineData(CatalogGrouping.Artist, "North")]
    [InlineData(CatalogGrouping.Album, "A-Sides")]
    [InlineData(CatalogGrouping.Genre, "Rock")]
    [InlineData(CatalogGrouping.Year, "2024")]
    [Trait("Category", "Integration")]
    public async Task ContinuousQueryIncludesOffscreenOccurrencesAndFencesTheOwner(CatalogGrouping grouping, string groupTitle)
    {
        var root = Directory.CreateTempSubdirectory("beets-grid-repository-");
        var token = TestContext.Current.CancellationToken;
        try
        {
            var path = Path.Combine(root.FullName, "catalog.db");
            var library = Guid.NewGuid();
            var otherLibrary = Guid.NewGuid();
            var origin = Guid.NewGuid();
            var playlist = Guid.NewGuid();
            var artist = Guid.NewGuid();
            var album = Guid.NewGuid();
            var trackIds = Enumerable.Range(0, 145).Select(_ => Guid.NewGuid()).ToArray();
            var entries = Enumerable.Range(0, 145).Select(_ => Guid.NewGuid()).ToArray();
            using (LiteDbDesktopPlaylistStore.Open(path, true)) { }
            using (var database = new LiteDatabase(path))
            {
                database.GetCollection<BsonDocument>("catalog_artists")
                    .Insert(new BsonDocument { ["_id"] = artist, ["LibraryId"] = library, ["Name"] = "North" });
                database.GetCollection<BsonDocument>("catalog_albums")
                    .Insert(new BsonDocument { ["_id"] = album, ["LibraryId"] = library, ["Title"] = "A-Sides" });
                var tracks = database.GetCollection<BsonDocument>("catalog_tracks");
                for (var index = 0; index < trackIds.Length; index++)
                {
                    tracks.Insert(new BsonDocument
                    {
                        ["_id"] = trackIds[index], ["LibraryId"] = library, ["SourceRevision"] = 12L,
                        ["Title"] = index < 137 ? $"Match {index + 1:D3}" : $"Other {index + 1:D3}",
                        ["ArtistId"] = index == 135 ? BsonValue.Null : new(artist),
                        ["AlbumId"] = index == 134 ? BsonValue.Null : new(album),
                        ["Genre"] = index == 136 ? BsonValue.Null : new("Rock"),
                        ["Year"] = index == 133 ? BsonValue.Null : new(2024), ["TrackNumber"] = index + 1
                    });
                }
                tracks.Insert(new BsonDocument { ["_id"] = Guid.NewGuid(), ["LibraryId"] = otherLibrary, ["Title"] = "Match elsewhere" });
                database.GetCollection<BsonDocument>("catalog_playlists").Insert(new BsonDocument
                {
                    ["_id"] = playlist, ["LibraryId"] = library, ["Name"] = "All entries", ["PlaylistRevision"] = 1L,
                    ["Entries"] = new BsonArray(entries.Select((entry, index) => new BsonDocument
                    {
                        ["EntryId"] = entry, ["TrackId"] = trackIds[index == 90 ? 2 : index]
                    }))
                });
            }

            using var store = LiteDbDesktopPlaylistStore.Open(path, false);
            var reader = new LiteDbCatalogReader(store, library, root.FullName, () => false);
            var dispatcher = new RequestDispatcher.Builder().RegisterQuery<OpenMusicGrid, MusicGridResult>(reader)
                .RegisterQuery<ReadMusicGridRange, MusicGridRange>(reader)
                .RegisterQuery<ResolveMusicGridSelection, MusicGridSelection>(reader).Build();
            RequestContext Caller(Guid id) => new(Guid.NewGuid(), id);
            var owner = Caller(origin);
            var surface = Guid.NewGuid();
            var sort = new CatalogSort(CatalogSortKey.PlaylistOrder) { Grouping = grouping };
            var query = new OpenMusicGrid(surface, CatalogCategory.Tracks, new("Match", PlaylistId: playlist), sort, InitialCount: 12);
            var opened = Value(await dispatcher.QueryAsync(query, owner, token));
            Assert.Equal(137, opened.Count);
            Assert.Equal(entries.Take(12), opened.Initial.Rows.Select(row => row.Key.OccurrenceId!.Value));
            Assert.Equal(new[] { new MusicGridGroup(0, groupTitle, 0, 136), new MusicGridGroup(1, "Unknown", 136, 1) }, opened.Groups);

            var unknown = grouping switch
            {
                CatalogGrouping.Artist => 135,
                CatalogGrouping.Album => 134,
                CatalogGrouping.Genre => 136,
                CatalogGrouping.Year => 133,
                _ => throw new ArgumentOutOfRangeException(nameof(grouping))
            };
            var grouped = entries.Take(137).Where((_, index) => index != unknown).Append(entries[unknown]).ToArray();
            var last = new ReadMusicGridRange(surface, opened.ResultId, 134, 12);
            var range = Value(await dispatcher.QueryAsync(last, owner, token));
            Assert.Equal(grouped[134..137], range.Rows.Select(row => row.Key.OccurrenceId!.Value));
            Assert.Equal(Enumerable.Range(134, 3), range.Rows.Select(row => row.Offset));
            var group = Value(await dispatcher.QueryAsync(new ResolveMusicGridSelection(surface, opened.ResultId, [], [0]), owner, token));
            Assert.Equal(grouped.Take(136), group.Rows.Select(row => row.Key.OccurrenceId!.Value));
            Assert.Equal(new[] { entries[2], entries[90] }, group.Rows.Where(row => row.Key.CatalogId == trackIds[2])
                .Select(row => row.Key.OccurrenceId!.Value));

            Assert.IsType<Outcome<MusicGridRange>.Conflict>(await dispatcher.QueryAsync(last, Caller(Guid.NewGuid()), token));
            Assert.IsType<Outcome<MusicGridRange>.Conflict>(await dispatcher.QueryAsync(last with { SurfaceId = Guid.NewGuid() }, owner, token));
            var replacement = Value(await dispatcher.QueryAsync(query with { Filter = query.Filter with { Text = "Other" } }, owner, token));
            Assert.NotEqual(opened.ResultId, replacement.ResultId);
            Assert.Equal(8, replacement.Count);
            Assert.Equal("stale-music-grid-result", Assert.IsType<Outcome<MusicGridRange>.Conflict>(
                await dispatcher.QueryAsync(last, owner, token)).Code);
        }
        finally { root.Delete(recursive: true); }
    }

    private static T Value<T>(Outcome<T> result) => Assert.IsType<Outcome<T>.Success>(result).Value;
}
