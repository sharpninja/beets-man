using System.Text.Json;
using Xunit;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class LiteDbC4EntityParityTests
{
    /// <summary>Checks the scoped app-owned record progress and held edition mappers on the existing pending-operation collection.</summary>
    [Fact]
    public void NativePlaylistDeliveryAndProgressMatchC4()
    {
        var code = ReadProductionSources();
        var model = Entities.Matches(Read(Prefix + "Slice003Model")).ToDictionary(match => match.Groups[1].Value, StringComparer.Ordinal);
        using var inventory = JsonDocument.Parse(Read(Prefix + "Slice003Inventory"));
        var shape = model["desktopOperation"].Groups[4].Value;
        var entity = Assert.Single(inventory.RootElement.EnumerateArray(), item => item.GetProperty("symbol").GetString() == "desktopOperation");
        Assert.Equal("pending_operations", entity.GetProperty("collection").GetString());
        Assert.Equal(shape, entity.GetProperty("documentShape").GetString());
        Assert.All(Words("PreviousSha256 DirectNativePlaylistReceived DirectNativePlaylistAcknowledged DirectNativePlaylistConflict " +
            "PreviousRevision CatalogRevision FrameSha256 AuthorInstanceId RecipientInstanceId SnapshotId " +
            "DirectNativeListenerDelivery ExpectedRevision TrackId Before Change EntityKind playback_sessions"),
            value => Assert.Contains(value, shape, StringComparison.Ordinal));

        var delivery = code["Desktop.LiteDbDirectNativePlaylistDelivery"];
        Assert.Contains("[\"PreviousSha256\"] = delivery.PreviousSha256", delivery, StringComparison.Ordinal);
        Assert.Contains("DirectNativePlaylistJson.FingerprintEdition(previous)", delivery, StringComparison.Ordinal);
        var transfer = code["Desktop.LiteDbDirectNativePlaylistReplication"];
        var scope = Span(transfer, new("private static string NativePlaylistProgressId", "private static string NativePlaylistConflictId"));
        Assert.All(Words("LibraryId AgreementId BaselineSnapshotId AuthorInstanceId RecipientInstanceId"),
            field => Assert.Contains("scope." + field, scope, StringComparison.Ordinal));
        Assert.Contains("SaveNativePlaylistProgress(receipt, NativePlaylistReceived)", transfer, StringComparison.Ordinal);
        Assert.Contains("RetainNativePlaylistConflict(frame, receipt", transfer, StringComparison.Ordinal);
        Assert.Contains("[\"EntityKind\"] = competing.Kind.ToString()", transfer, StringComparison.Ordinal);

        var listener = code["Desktop.LiteDbDirectNativeListening"];
        Assert.Contains("[\"ExpectedRevision\"] = expectedRevision", listener, StringComparison.Ordinal);
        Assert.Contains("NativeListenerDeliveryId(key, change)", listener, StringComparison.Ordinal);
        Assert.Contains("owner.Binding.LocalCatalogId", listener, StringComparison.Ordinal);
        Assert.Contains("ReadNativeListenerEdition(library, change.Kind, change.RecordId)", listener, StringComparison.Ordinal);
    }
}
