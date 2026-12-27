using System.Text.Json;
using BeetsMan.Testing;
using Xunit;
using static BeetsMan.Testing.NativeReplicaMappingAssertions;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class LiteDbC4EntityParityTests
{
    /// <summary>Checks the five approved Task 5 collection mappers and their source relationships.</summary>
    /// <remarks>2026-12-27: Bind TEST-RECORDS-002#ac-task5-playback-mapper-parity to the embedded production writers.</remarks>
    [Fact]
    public void Task5PlaybackMappersMatchDocumentedKeysFieldsAndRelationships()
    {
        var inventory = ReadTask5PlaybackInventory();
        var sources = ReadProductionSources();
        var options = sources["Desktop.LiteDbNativePlaybackOptions"];
        var versions = sources["Desktop.LiteDbRecordingVersions"];
        var playbackInput = sources["Desktop.LiteDbCatalogPlaybackPolicy"];
        var profiles = Span(options, new("private static BsonDocument EncodePlaybackProfile(", "private bool PlaybackProfileExists("));
        var policy = Span(options, new("table.Upsert(new BsonDocument", "return new Outcome<NativePlaybackPolicy>.Success(next);"));
        var track = Span(options, new("INativePlaybackPolicyStore.SaveTrackAsync(", "INativePlaybackPolicyStore.ReadAlbumAsync("));
        var album = Span(options, new("INativePlaybackPolicyStore.SaveAlbumAsync(", "private static void EnsureBuiltInPlaybackProfiles("));
        var recording = Span(versions, new("private Outcome<StoredRecordingVersions> SaveRecordingVersions(", "return new Outcome<StoredRecordingVersions>.Success(value);"));

        Assert.Contains("[\"_id\"] = profile.ProfileId", profiles, StringComparison.Ordinal);
        Assert.Contains("[\"_id\"] = \"local\"", policy, StringComparison.Ordinal);
        Assert.Contains("FindById(\"local\")", options, StringComparison.Ordinal);
        Assert.Contains("[\"LibraryId\"] = libraryId, [stableField] = entity", options, StringComparison.Ordinal);
        Assert.Contains("PlaybackOptionId(proposed.LibraryId, \"StableTrackId\", proposed.StableTrackId)", track, StringComparison.Ordinal);
        Assert.Contains("PlaybackOptionId(proposed.LibraryId, \"StableAlbumId\", proposed.StableAlbumId)", album, StringComparison.Ordinal);
        Assert.Contains("RecordingVersionId(value.LibraryId, value.SubjectTrackId)", recording, StringComparison.Ordinal);
        Assert.Contains("[\"LibraryId\"] = library, [\"SubjectTrackId\"] = subject", versions, StringComparison.Ordinal);

        Assert.Contains("profiles.FindById(x.ProfileId)", options, StringComparison.Ordinal);
        Assert.Contains("!PlaybackProfileExists(proposed.EqProfileId)", track, StringComparison.Ordinal);
        Assert.Contains("!PlaybackProfileExists(proposed.EqProfileId)", album, StringComparison.Ordinal);
        Assert.Contains("next.GainTargetRevision", track, StringComparison.Ordinal);
        Assert.Contains("native.Rows.Tracks.TryGetValue(track", playbackInput, StringComparison.Ordinal);
        Assert.Contains("return new(native.Rows.Binding.LibraryId, track, album, tags);", playbackInput, StringComparison.Ordinal);
        Assert.Contains("ReadPlaybackNativeKey(new(proposed.LibraryId, expected.LocalCatalogId), NativeEntityKind.Album, proposed.StableAlbumId)", album,
            StringComparison.Ordinal);
        Assert.Contains("ReadRecordingItem(scope, subject.StableEntityId)", versions, StringComparison.Ordinal);
        Assert.Contains("ReadRecordingItem(scope, alternate.StableEntityId)", versions, StringComparison.Ordinal);
        Assert.Contains("ReadRecordingItem(scope, preferred)", versions, StringComparison.Ordinal);
        Assert.Contains("NullablePlaybackField(row[\"GainTargetRevision\"], BsonType.Int64)", options, StringComparison.Ordinal);
        Assert.Contains("row[\"PreferredTrackId\"].IsNull", versions, StringComparison.Ordinal);

        var observed = new[]
        {
            Observe("desktopProfile", options, "PlaybackProfileTable", "ProfileId (Guid)", profiles, [], ["Frequency", "GainDb"]),
            Observe("desktopPlaybackPolicy", options, "PlaybackPolicyTable", "singleton local", policy, ["desktopProfile"], ["Genre", "ProfileId"]),
            Observe("desktopTrackOptions", options, "TrackPlaybackTable", "(LibraryId, StableTrackId)", track,
                ["desktopPlaybackPolicy", "desktopNativeKey", "desktopProfile"]),
            Observe("desktopAlbumOptions", options, "AlbumPlaybackTable", "(LibraryId, StableAlbumId)", album, ["desktopNativeKey", "desktopProfile"]),
            Observe("desktopRecordingRelation", versions, "RecordingVersionTable", "(LibraryId, SubjectTrackId)", recording, ["desktopNativeKey"],
                ["StableTrackId", "Classification", "ConfirmationRevision"])
        };
        Task5PlaybackMapperAssertions.Verify(observed);

        CollectionShape Observe(string symbol, string source, string constant, string key, string writer, string[] references, string[]? nested = null)
        {
            var model = Assert.Single(inventory, item => item.Symbol == symbol);
            Assert.Contains($"const string {constant} = \"{model.Name}\"", source, StringComparison.Ordinal);
            var fields = ReadMappedFields(writer);
            string[] excluded = ["_id", .. (nested ?? [])];
            Assert.All(excluded, name => Assert.Single(fields, field => string.Equals(name, field, StringComparison.Ordinal)));
            return new(symbol, model.Role, model.Name, key, fields.Where(field => !excluded.Contains(field, StringComparer.Ordinal)).ToArray(), references);
        }
    }

    /// <summary>Reads the Task 5 projection from the same C4 and inventory artifacts as the combined verifier.</summary>
    /// <remarks>2026-12-27: Keep the five Task 5 owners in the strict collection inventory for TEST-RECORDS-002#ac-task5-playback-mapper-parity.</remarks>
    private static CollectionShape[] ReadTask5PlaybackInventory()
    {
        using var document = JsonDocument.Parse(Read(Prefix + "Slice003Inventory"));
        var rows = document.RootElement.EnumerateArray().ToDictionary(row => row.GetProperty("symbol").GetString()!, StringComparer.Ordinal);
        var model = Read(Prefix + "Slice003Model");
        var elements = Entities.Matches(model).ToDictionary(match => match.Groups[1].Value, StringComparer.Ordinal);
        return Task5PlaybackMapperAssertions.Expected().Select(shape =>
        {
            var row = rows[shape.Symbol];
            var entity = elements[shape.Symbol];
            Assert.Equal((shape.Role, shape.Name), (entity.Groups[2].Value, entity.Groups[3].Value));
            Assert.Equal(shape.Role, row.GetProperty("role").GetString());
            Assert.Equal(shape.Name, row.GetProperty("collection").GetString());
            Assert.Equal(entity.Groups[4].Value, row.GetProperty("documentShape").GetString());
            Assert.StartsWith("_id: " + shape.Key, entity.Groups[4].Value, StringComparison.Ordinal);
            var links = row.GetProperty("relationships").EnumerateArray().Select(link => link.GetProperty("to").GetString()!);
            Assert.Equal(shape.References.Order(StringComparer.Ordinal), links.Order(StringComparer.Ordinal));
            return shape;
        }).ToArray();
    }
}
