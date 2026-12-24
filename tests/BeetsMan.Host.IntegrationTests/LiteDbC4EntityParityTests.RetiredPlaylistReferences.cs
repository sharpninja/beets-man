using System.Text.Json;
using Xunit;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class LiteDbC4EntityParityTests
{
    /// <summary>Checks that an accepted baseline owns its retired playlist references separately from live native identities.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-entities and FR-LIBRARYREPLICA-001#ac-baseline-resume bind the optional vector and its originating receipt digest to the same Desktop transaction.</remarks>
    [Fact]
    public void RetiredPlaylistReferencesBelongToTheAcceptedBaselineReceipt()
    {
        var sources = ReadProductionSources();
        var lineage = sources["Desktop.LiteDbNativeRetiredReferences"];
        var fields = ReadMappedFields(Span(lineage, new("private static BsonDocument AttachRetiredPlaylistReferences(", "\n    }")));
        Assert.Equal(Words("RetiredItemIds RetiredItemIdsDigest"), fields);
        Assert.Contains("if (manifest.RetiredItemIds is not { } retired)", lineage, StringComparison.Ordinal);
        Assert.Contains("RetiredPlaylistReferencesDigest(library, catalog, agreement, snapshot, local, digest.AsString, retired)", lineage,
            StringComparison.Ordinal);
        Assert.Contains("[\"NativeBaselineReceipt\"] = AttachRetiredPlaylistReferences(", sources["Desktop.LiteDbDirectNativeBaseline"],
            StringComparison.Ordinal);
        Assert.Contains("admission[\"BaselineReceipt\"] = AttachRetiredPlaylistReferences(", sources["Desktop.LiteDbRegisteredNativeBaseline"],
            StringComparison.Ordinal);
        Assert.Contains("NativeApplyJournalStorage.NativeEffectFailure(", sources["Host.LiteDbNativeRetiredReferences"], StringComparison.Ordinal);

        var legacy = Assert.Single(Entities.Matches(Read(Prefix + "Model")), match => match.Groups[1].Value == "desktopOperation").Groups[4].Value;
        var followOn = Assert.Single(Entities.Matches(Read(Prefix + "Slice003Model")), match => match.Groups[1].Value == "desktopOperation").Groups[4].Value;
        const string optional = "RetiredItemIds: ordered Guid array and RetiredItemIdsDigest: SHA-256 string.";
        Assert.Contains(optional, legacy, StringComparison.Ordinal);
        Assert.Contains(optional, followOn, StringComparison.Ordinal);
        using var inventory = JsonDocument.Parse(Read(Prefix + "Slice003Inventory"));
        var shape = Assert.Single(inventory.RootElement.EnumerateArray(), entity => entity.GetProperty("symbol").GetString() == "desktopOperation");
        Assert.Equal(followOn, shape.GetProperty("documentShape").GetString());
    }
}
