using System.Text.Json;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Desktop.Application.Configuration;
using static BeetsMan.Testing.NativeUpdateWriteAssertions;
using static BeetsMan.Desktop.Tests.NativeUpdateWriteEncodedMedia;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeUpdateWriteBindingTests
{
    private sealed partial class TagFixture
    {
        private static readonly OtherFields OpenWater = new("Aster and the Coast", "Open Water", "Aster and the Coast", 11, 1, "catalog booklet");
        private static readonly OtherFields Ferry = new("Mara Vale", "Sea Passage", "Mara Vale", 2, 1, "catalog note");
        private static readonly OtherFields Tide = Ferry with { Track = 3 };
        private static readonly OtherFields Private = new("Private Artist", "Private Album", "Private Artist", 7, 2, "unrelated");

        /// <summary>Seeds the same independent physical tags and PCM distinct from their catalog fields.</summary>
        /// <remarks>2026-12-13: TEST-NATIVELIBRARY-001#ac-mock-then-bind keeps the accepted direction and preservation fixture exact.</remarks>
        private void SeedFiles()
        {
            files.Seed(ReadPath, "First Light", new("Indie Folk", 2025), OpenWater with { Comment = "embedded only" }, Signal.Read);
            files.Seed(WritePath, "Ferry (original disc tag)", new("Electro", 2019), Ferry with { Comment = "preserve embedded comment" }, Signal.Write);
            files.Seed(MissingPath, "Tide", new("Electronic", 2019), Tide, Signal.Missing);
            files.Seed(OtherPath, "Private", new("Jazz", 1999), Private, Signal.Unrelated);
        }

        internal async Task<NativeState> StockStateAsync()
        {
            var data = await StockAsync("sqlite3", "-readonly", "-json", Files.Catalog, InspectRows);
            using var rows = JsonDocument.Parse(data);
            var repository = (INativeLibraryBindingStore)store!;
            var mappings = Accepted(await repository.ReadNativeEntityKeysAsync(library, catalog, Token))
                .ToDictionary(mapping => new Target(mapping.EntityKind, mapping.NativeKey), mapping => mapping.LastObservedRevision);
            return new([.. rows.RootElement.EnumerateArray().Select(row =>
            {
                var kind = row.GetProperty("kind").GetInt32() == 1 ? NativeEntityKind.Item : NativeEntityKind.Album;
                var target = new Target(kind, row.GetProperty("id").GetInt64());
                return new CatalogRow(target, Text(row, "title"), mappings[target], new(Text(row, "genre"), Number(row, "year")),
                    OptionalText(row, "path"), new(Text(row, "artist"), Text(row, "album"), Text(row, "albumartist"),
                        Number(row, "track"), Number(row, "disc"), Text(row, "comments")));
            })], files.ReadTagSnapshots());
        }

        internal async Task EditStockTrackAsync(Target target, string title, Tags tags)
        {
            var sql = FormattableString.Invariant($"UPDATE items SET title={SqlText(title)}, genres={SqlText(tags.Genre)}, year={tags.Year} WHERE id={target.Key};");
            await StockAsync("sqlite3", Files.Catalog, sql);
        }

        private static string SqlText(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

        private static string Text(JsonElement row, string key) => OptionalText(row, key) ?? string.Empty;
        private static string? OptionalText(JsonElement row, string key) => row.GetProperty(key).GetString();
        private static int Number(JsonElement row, string key) => row.GetProperty(key).GetInt32();

        private static readonly string SeedRows = FormattableString.Invariant($"""
            INSERT INTO albums (id,album,albumartist,genres,year,disctotal,added)
            VALUES (41,'Open Water','Aster and the Coast','Folk',2018,1,40);
            INSERT INTO album_attributes (entity_id,key,value) VALUES (41,'comments','catalog booklet');
            INSERT INTO items (id,album_id,path,title,artist,album,albumartist,genres,year,track,disc,comments,length,added) VALUES
                (71,41,CAST({SqlText(ReadPath)} AS BLOB),'First Light','Aster and the Coast','Open Water','Aster and the Coast','Folk',2018,11,1,'catalog booklet',180,40),
                (72,NULL,CAST({SqlText(WritePath)} AS BLOB),'Ferry','Mara Vale','Sea Passage','Mara Vale','House',2019,2,1,'catalog note',181,40),
                (73,NULL,CAST({SqlText(MissingPath)} AS BLOB),'Tide','Mara Vale','Sea Passage','Mara Vale','Electronic',2019,3,1,'catalog note',182,40),
                (90,NULL,CAST({SqlText(OtherPath)} AS BLOB),'Private','Private Artist','Private Album','Private Artist','Jazz',1999,7,2,'unrelated',183,40);
            """);

        private const string InspectRows = """
            SELECT 2 AS kind,id,album AS title,albumartist AS artist,album,albumartist,genres AS genre,year,
                   0 AS track,disctotal AS disc,
                   (SELECT value FROM album_attributes WHERE entity_id=albums.id AND key='comments') AS comments,NULL AS path
            FROM albums
            UNION ALL
            SELECT 1,id,title,artist,album,albumartist,genres,year,track,disc,comments,CAST(path AS TEXT)
            FROM items
            ORDER BY kind DESC,id ASC;
            """;
    }
}
