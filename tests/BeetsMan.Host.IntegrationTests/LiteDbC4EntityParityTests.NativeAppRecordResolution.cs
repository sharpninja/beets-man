using System.Text.Json;
using Xunit;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class LiteDbC4EntityParityTests
{
    /// <summary>Verifies the owning app-record annotations for an exact whole-group review and its distinct supersession proof.</summary>
    [Fact]
    public void DirectNativeAppRecordResolutionOwnersMatchC4()
    {
        using var inventory = JsonDocument.Parse(Read(Prefix + "Slice003Inventory"));
        var pending = Assert.Single(inventory.RootElement.EnumerateArray(), entry => entry.GetProperty("symbol").GetString() == "desktopOperation");
        var shape = pending.GetProperty("documentShape").GetString();
        Assert.Contains("ResolveDirectNativeAppRecordConflict", shape, StringComparison.Ordinal);
        Assert.Contains("DirectNativePlaylistOwnerLink", shape, StringComparison.Ordinal);
        Assert.Contains("DirectNativeAppResolutionAuthorReceipt", shape, StringComparison.Ordinal);
        var sources = ReadProductionSources();
        var resolution = sources["Desktop.LiteDbDirectNativeAppRecordResolution"];
        var keepLocal = sources["Desktop.LiteDbDirectNativeAppRecordSupersession"];
        Assert.Contains("DirectNativeAppRecordConflictJson.Fingerprint", sources["Desktop.LiteDbDirectNativeAppRecordConflicts"], StringComparison.Ordinal);
        Assert.Contains("WriteResolvedNativeAppOwner(scope.LibraryId, revision", resolution, StringComparison.Ordinal);
        Assert.Contains("SaveNativePlaylistProgress(new(scope, frame.PreviousRevision", resolution, StringComparison.Ordinal);
        Assert.Contains("[\"LocalDigest\"] = DirectNativePlaylistJson.FingerprintEdition(local)", resolution, StringComparison.Ordinal);
        Assert.Contains("SaveNativeAppSupersession(DirectNativeAppResolutionJson.Confirmation(result), NativePlaylistAcknowledged)", keepLocal, StringComparison.Ordinal);
        Assert.Contains("SaveNativeAppSupersession(DirectNativeAppResolutionJson.Confirmation(result), NativePlaylistReceived)", keepLocal, StringComparison.Ordinal);
        Assert.Contains("[\"Supersession\"] = JsonSerializer.Serialize(proof", keepLocal, StringComparison.Ordinal);
    }
}
