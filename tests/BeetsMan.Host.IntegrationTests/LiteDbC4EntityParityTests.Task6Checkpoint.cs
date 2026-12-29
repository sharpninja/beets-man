using System.Text.Json;
using Xunit;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class LiteDbC4EntityParityTests
{
    /// <summary>Compares the Task 6 checkpoint writer and source relationships to the successor model and inventory.</summary>
    /// <remarks>2026-12-29: Verify the approved native and optical checkpoint references for TR-RECORDS-ARCH-001#ac-litedb-c4-entities.</remarks>
    [Fact]
    public void SuccessorPlaybackCheckpointMatchesSourceAndOccurrenceMappings()
    {
        const string symbol = "desktopPlayback";
        var model = Read(Prefix + "Slice003Model");
        var entity = Assert.Single(Entities.Matches(model), match => match.Groups[1].Value == symbol);
        var shape = entity.Groups[4].Value;
        using var document = JsonDocument.Parse(Read(Prefix + "Slice003Inventory"));
        var inventory = Assert.Single(document.RootElement.EnumerateArray(),
            item => item.GetProperty("symbol").GetString() == symbol);
        Assert.Equal(shape, inventory.GetProperty("documentShape").GetString());

        var source = ReadProductionSources()["Desktop.LiteDbPlaybackCheckpoints"];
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
            Assert.Contains(owner, targets);
            Assert.Contains($"desktopPlayback -> {owner} \"", model, StringComparison.Ordinal);
        }
    }
}
