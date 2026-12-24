using System.Text.Json;
using Xunit;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class LiteDbC4EntityParityTests
{
    /// <summary>Verifies the explicit rating choice, author evidence and original receipt remain separately scoped.</summary>
    [Fact]
    public void DirectNativeRatingResolutionUsesExactOwnerEvidenceAndDistinctProgress()
    {
        using var inventory = JsonDocument.Parse(Read(Prefix + "Slice003Inventory"));
        var pending = Assert.Single(inventory.RootElement.EnumerateArray(), entry =>
            string.Equals(entry.GetProperty("symbol").GetString(), "desktopOperation", StringComparison.Ordinal));
        var shape = pending.GetProperty("documentShape").GetString();
        Assert.Contains("ResolveDirectNativeRatingConflict", shape, StringComparison.Ordinal);
        Assert.Contains("DirectNativeRatingAuthorResolution", shape, StringComparison.Ordinal);
        Assert.Contains("DirectRatingSupersession", shape, StringComparison.Ordinal);
        var sources = ReadProductionSources();
        var review = sources["Desktop.LiteDbDirectNativeRatingConflicts"];
        var resolution = sources["Desktop.LiteDbDirectNativeRatingSupersession"];
        var progress = sources["Desktop.LiteDbDirectNativeRatingDelivery"];
        Assert.Contains("ReadNativeRatingSnapshot(target, mapping)", review, StringComparison.Ordinal);
        Assert.Contains("WriteResolvedDirectNativeRating(catalog.Binding, held.Mapping, held.Original.Accepted)", review, StringComparison.Ordinal);
        Assert.Contains("entries.Any(item => item.Delivery.Position < expected.Position && !HasDirectNativeRatingSettlement(scope, item))", resolution,
            StringComparison.Ordinal);
        Assert.Contains("held.Row[\"State\"] = \"Superseded\"", resolution, StringComparison.Ordinal);
        Assert.Contains("ReadProvenDirectNativeRatingSupersession(row, scope, position, operation, digest, author: false)", progress, StringComparison.Ordinal);
    }
}
