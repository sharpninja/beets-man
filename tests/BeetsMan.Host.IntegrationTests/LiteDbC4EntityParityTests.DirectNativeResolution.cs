using System.Text.Json;
using Xunit;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class LiteDbC4EntityParityTests
{
    /// <summary>Verifies the optional desktop-native journal link and the original cursor/receipt ownership for Keep Peer.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities preserves the approved base shape and adds the Desktop-only resolution witness.</remarks>
    [Fact]
    public void DirectKeepPeerJournalLinksVerifiedLocalOperationAndOriginalConflict()
    {
        using var inventory = JsonDocument.Parse(Read(Prefix + "Slice003Inventory"));
        var journal = Assert.Single(inventory.RootElement.EnumerateArray(), entry => entry.GetProperty("symbol").GetString() == "desktopApply");
        var conflict = Assert.Single(inventory.RootElement.EnumerateArray(), entry => entry.GetProperty("symbol").GetString() == "desktopNativeConflict");
        Assert.Contains("Optional ResolutionOperation stores the full scoped key", journal.GetProperty("documentShape").GetString(), StringComparison.Ordinal);
        Assert.Contains("ResolutionOperationId: Guid?. State: Pending or Resolved.", conflict.GetProperty("documentShape").GetString(), StringComparison.Ordinal);
        var sources = ReadProductionSources();
        var shared = sources["Desktop.NativeApplyJournalStorage"];
        Assert.Contains("originalRow[\"ResolutionOperation\"] = ScopeKey(resolution);", shared, StringComparison.Ordinal);
        Assert.Contains("conflictRow[\"ResolutionOperationId\"] = resolution.OperationId;", shared, StringComparison.Ordinal);
        Assert.Contains("nameof(NativeApplyState.Resolved) when !isHost", shared, StringComparison.Ordinal);
        var owner = sources["Desktop.LiteDbDirectNativeMetadataResolution"];
        Assert.Contains("AdvanceNativeDesktopCheckpoint(original, checkpoint)", owner, StringComparison.Ordinal);
        Assert.Contains("storage.ResolveDirectMetadataConflict(original, expected.ConflictId, approved.Intent.Key)", owner, StringComparison.Ordinal);
        Assert.Contains("ReadDirectNativeEditAcceptedReceipt(scope, command.Target.LocalCatalogId, expected.IncomingPosition)", owner, StringComparison.Ordinal);
    }
}
