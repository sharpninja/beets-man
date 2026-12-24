using System.Text.Json;
using Xunit;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class LiteDbC4EntityParityTests
{
    /// <summary>Checks the scoped recipient hold, separate Host decision, and verified typed replacement feed against C4.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-entities traces whole-group evidence without allocating an author slot.</remarks>
    [Fact]
    public void RegisteredPlaylistRecipientHoldsAndDecisionsMatchC4()
    {
        var model = Entities.Matches(Read(Prefix + "Slice003Model")).ToDictionary(match => match.Groups[1].Value, StringComparer.Ordinal);
        using var inventory = JsonDocument.Parse(Read(Prefix + "Slice003Inventory"));
        var schemas = inventory.RootElement.EnumerateArray().ToDictionary(item => item.GetProperty("symbol").GetString()!, StringComparer.Ordinal);
        var sources = ReadProductionSources();
        Contains("desktopOperation", "RegisteredNativePlaylistRecipientConflict", "ResolutionRequest", "ResolutionReceipt", "Lineage", "AwaitingFeed", "Reconciled");
        Contains("hostReceipt", "RegisteredNativePlaylistRecipientReview", "RegisteredNativePlaylistRecipientDecision", "IntentFingerprint");
        Contains("hostChange", "NativePlaylistRecipientPublication", "complete ordered playlist effects");

        var receiver = sources["Desktop.LiteDbRegisteredNativePlaylistRecipientConflicts"];
        var replay = sources["Desktop.LiteDbRegisteredNativePlaylistRecipientReplay"];
        var host = sources["Host.LiteDbRegisteredNativePlaylistRecipientConflicts"];
        var edits = sources["Desktop.LiteDbRegisteredNativeEditApply"];
        Assert.Equal(Words("_id LibraryId AgreementId OriginInstanceId OperationId CommandType State IntentDigest RegisteredPlaylistScope Payload Version HostPosition Source Publication IsReplacement Observed"),
            ReadMappedFields(Span(receiver, new("pending.Insert(new BsonDocument", "});"))));
        Assert.Contains("row[\"State\"] = \"AwaitingFeed\"", receiver, StringComparison.Ordinal);
        Assert.Contains("row[\"ResolutionReceipt\"] = JsonSerializer.Serialize(receipt", receiver, StringComparison.Ordinal);
        Assert.Contains("group.Row.Remove(\"Lineage\")", replay, StringComparison.Ordinal);
        Assert.Contains("group.Row[\"State\"] = \"Reconciled\"", replay, StringComparison.Ordinal);
        Assert.Contains("FinishPlaylistRecipientLineage(current, page)", edits, StringComparison.Ordinal);
        Assert.Contains("FinishPlaylistRecipientLineage(admission.Authority, page)", edits, StringComparison.Ordinal);
        Assert.Contains("WriteRegisteredPlaylistSettlementFeed(library, operation, result.HostPosition, result.Published, encoded, RegisteredPlaylistRecipientFeedProof)",
            host, StringComparison.Ordinal);
        Assert.Contains("RegisteredNativePlaylistRecipientJson.Identify(verified)", host, StringComparison.Ordinal);

        void Contains(string entity, params string[] snippets)
        {
            var shape = model[entity].Groups[4].Value;
            Assert.Equal(shape, schemas[entity].GetProperty("documentShape").GetString());
            Assert.All(snippets, value => Assert.Contains(value, shape, StringComparison.Ordinal));
        }
    }
}
