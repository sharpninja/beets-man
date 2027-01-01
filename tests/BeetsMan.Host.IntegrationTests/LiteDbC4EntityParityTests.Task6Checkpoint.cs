using System.Text.Json;
using Xunit;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class LiteDbC4EntityParityTests
{
    /// <summary>Compares the Task 6 checkpoint writer and source relationships to the successor model and inventory.</summary>
    /// <remarks>2026-12-29: Verify the approved native and optical checkpoint references for TR-RECORDS-ARCH-001#ac-litedb-c4-entities.</remarks>
    /// <remarks>2026-12-31: Verify the persisted catalog pair and discriminated source-check addresses for TEST-RECORDS-002.</remarks>
    [Fact]
    public void SuccessorPlaybackCheckpointMatchesSourceAndOccurrenceMappings()
    {
        const string symbol = "desktopPlayback";
        var model = Read(Prefix + "Slice003Model");
        var entity = Assert.Single(Entities.Matches(model), match => string.Equals(match.Groups[1].Value, symbol, StringComparison.Ordinal));
        var shape = entity.Groups[4].Value;
        using var document = JsonDocument.Parse(Read(Prefix + "Slice003Inventory"));
        var inventory = Assert.Single(document.RootElement.EnumerateArray(),
            item => string.Equals(item.GetProperty("symbol").GetString(), symbol, StringComparison.Ordinal));
        Assert.Equal(shape, inventory.GetProperty("documentShape").GetString());

        var sources = ReadProductionSources();
        var source = sources["Desktop.LiteDbPlaybackCheckpoints"];
        var writer = Span(source, new("private static BsonDocument WriteCheckpoint(", "private static BsonDocument WriteQueueBinding("));
        foreach (var field in new[] { "Mode", "Source", "LibraryId", "LocalCatalogId", "RetainedManualCatalog",
                     "StableAlbumId", "DiscLayoutDigest", "PlaylistId", "SessionId" })
        {
            Assert.Contains(field, shape, StringComparison.Ordinal);
            Assert.Contains($"[\"{field}\"]", writer, StringComparison.Ordinal);
        }

        var manual = Span(source, new("private static BsonDocument WritePlaybackQueueEntry(", "private static QueueEntry ReadPlaybackQueueEntry("));
        Assert.Contains("ManualChecked", shape, StringComparison.Ordinal);
        Assert.Contains("if (manual && !entry.IsChecked)", manual, StringComparison.Ordinal);
        Assert.Contains("row[\"ManualChecked\"] = false;", manual, StringComparison.Ordinal);
        var optical = Span(source, new("private static BsonDocument WriteOpticalPlaybackQueueEntry(", "private static NativeAlbumQueueIdentity ReadNativeAlbum("));
        Assert.Contains("AudioDisc { DiscLayoutDigest, TrackNumber }", shape, StringComparison.Ordinal);
        Assert.Contains("[\"AudioDisc\"] = new BsonDocument { [\"DiscLayoutDigest\"] = layout, [\"TrackNumber\"] = trackNumber }",
            optical, StringComparison.Ordinal);
        Assert.DoesNotContain("[\"TrackId\"]", optical, StringComparison.Ordinal);

        var targets = inventory.GetProperty("relationships").EnumerateArray().Select(link => link.GetProperty("to").GetString());
        foreach (var owner in new[] { "desktopNativeKey", "desktopNativeBinding", "desktopAlbumSourceCheck" })
        {
            Assert.Contains(owner, targets, StringComparer.Ordinal);
            Assert.Contains($"desktopPlayback -> {owner} \"", model, StringComparison.Ordinal);
        }

        var binding = Span(source, new("private PlaybackCheckpoint ResolveLegacyManualCatalog(", "private static bool ValidCheckpointSource("));
        Assert.Contains("GetCollection<BsonDocument>(NativeLibraryBindings)", binding, StringComparison.Ordinal);
        Assert.Contains("FindById(checkpoint.SessionId)", binding, StringComparison.Ordinal);
        Assert.Contains("ManualCatalog = new(binding.LibraryId, binding.LocalCatalogId)", binding, StringComparison.Ordinal);
        var catalog = Span(source, new("private static RecordingCatalogScope? ReadCatalogPair(", "private static bool IsManualCheckpointRow("));
        Assert.Contains("new(binding[\"LibraryId\"].AsGuid, binding[\"LocalCatalogId\"].AsGuid)", catalog, StringComparison.Ordinal);
        var choices = sources["Desktop.LiteDbAlbumSourceChecks"];
        Assert.Contains("FindById(AlbumSourceKey(source))", choices, StringComparison.Ordinal);
        Assert.Contains("AlbumSourceCheckScope.NativeAlbum native => $\"native:{native.LibraryId:N}:{native.StableAlbumId:N}\"", choices,
            StringComparison.Ordinal);
        Assert.Contains("AlbumSourceCheckScope.AudioDisc disc => $\"disc:{disc.DiscLayoutDigest}\"", choices, StringComparison.Ordinal);
    }

    /// <summary>Checks that Direct playback resolves recording options for an exact occurrence through verified local media.</summary>
    /// <remarks>2026-12-31: Bind the checkpoint-to-recording relationship for TR-RECORDS-ARCH-001#ac-litedb-c4-entities and TEST-RECORDS-002.</remarks>
    [Fact]
    public void PlaybackRecordingRelationshipUsesTheExactOccurrenceAndVerifiedFiles()
    {
        var model = Read(Prefix + "Slice003Model");
        Assert.Contains("desktopPlayback -> desktopRecordingRelation \"Playback resolves each ordered occurrence to an available accepted recording\"",
            model, StringComparison.Ordinal);
        var sources = ReadProductionSources();
        var resolver = Span(sources["Desktop.LiteDbDirectCatalogPlayback"],
            new("public async Task<Outcome<RecordingVersionDecision?>> ResolveRecordingAsync(", "public Task<Outcome<SharedPlaybackMedia>> ResolveAsync("));
        Assert.Contains("new RecordingCatalogScope(owner.Binding.LibraryId, target.LocalCatalogId)", resolver, StringComparison.Ordinal);
        Assert.Contains("ReadRecordingRequestAsync(new(scope, occurrence, mode, explicitTrack)", resolver, StringComparison.Ordinal);
        Assert.Contains("ResolveNativeAsync(view, target, owner, candidate.TrackId, token)", resolver, StringComparison.Ordinal);
        Assert.Contains("candidate with { LocalPath = found.LocalPath }", resolver, StringComparison.Ordinal);
        Assert.Contains("Resolve(facts with { Original = verifiedOriginal, ConfirmedVersions = candidates.ToImmutable() })",
            resolver, StringComparison.Ordinal);
    }

    /// <summary>Checks the native album and member identities used for source-owned selection and the independent optical key.</summary>
    /// <remarks>2026-12-31: Verify the album source relationship for TEST-RECORDS-002 and FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
    [Fact]
    public void AlbumSourceChoiceRelationshipUsesMappedNativeAlbumAndItemIdentities()
    {
        var model = Read(Prefix + "Slice003Model");
        Assert.Contains("desktopAlbumSourceCheck -> desktopNativeKey \"Native album and track keys resolve the album choices; optical layouts identify discs independently\"",
            model, StringComparison.Ordinal);
        var sources = ReadProductionSources();
        var read = sources["Desktop.LiteDbCatalogAlbumQueue"];
        Assert.Contains("catalog.Lookup(CatalogCategory.Albums, query.AlbumId)", read, StringComparison.Ordinal);
        Assert.Contains("catalog.Match(CatalogCategory.Tracks, \"AlbumId\", query.AlbumId)", read, StringComparison.Ordinal);
        Assert.Contains("new NativeAlbumQueueMember(row[\"_id\"].AsGuid, row[\"_id\"].AsGuid", read, StringComparison.Ordinal);
        Assert.Contains("new(new(binding.LibraryId, binding.LocalCatalogId), query.AlbumId", read, StringComparison.Ordinal);
        var checks = sources["Desktop.LiteDbAlbumSourceChecks"];
        Assert.Contains("native.LibraryId == album.Catalog.LibraryId && native.StableAlbumId == album.AlbumId", checks, StringComparison.Ordinal);
        Assert.Contains("AlbumSourceCheckEdit.NativeChoice(selected.TrackId, selected.EntryId)", checks, StringComparison.Ordinal);
        Assert.Contains("string.Equals(disc.DiscLayoutDigest, proposed.OpticalLayoutDigest, StringComparison.Ordinal)", checks,
            StringComparison.Ordinal);
        Assert.Contains("AlbumSourceCheckEdit.DiscChoice(number)", checks, StringComparison.Ordinal);
    }
}
