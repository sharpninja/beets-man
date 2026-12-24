using System.Text.Json;
using Xunit;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class LiteDbC4EntityParityTests
{
    /// <summary>Checks both owning Desktop records write the shared exact versioned recovery envelope shown in C4.</summary>
    /// <remarks>2026-12-05: TEST-RECORDS-002 and TR-RECORDS-ARCH-001#ac-litedb-entities distinguish the original incoming frame from the local approval.</remarks>
    [Fact]
    public void DesktopNativeInboundRecoveryMatchesC4()
    {
        var model = Entities.Matches(Read(Prefix + "Slice003Model")).ToDictionary(match => match.Groups[1].Value, StringComparer.Ordinal);
        using var inventory = JsonDocument.Parse(Read(Prefix + "Slice003Inventory"));
        var desktop = Assert.Single(inventory.RootElement.EnumerateArray(), row => row.GetProperty("symbol").GetString() == "desktopOperation");
        var shape = model["desktopOperation"].Groups[4].Value;
        Assert.Equal(shape, desktop.GetProperty("documentShape").GetString());
        Assert.Contains("root InboundRecovery holds the canonical original Direct frame", shape, StringComparison.Ordinal);
        Assert.Contains("Payload.InboundRecovery holds the canonical original Registered page", shape, StringComparison.Ordinal);

        var sources = ReadProductionSources();
        var envelope = sources["Desktop.NativeInboundRecoveryEnvelope"];
        var fields = ReadMappedFields(Span(envelope, new("internal static BsonDocument Write<T>(", "};")));
        Assert.Equal(Words("Version Body BodyDigest LocalCatalogId BindingRevision ConfigPath CatalogPath MusicRoot"), fields);
        Assert.All(fields, field => Assert.Contains(field, shape, StringComparison.Ordinal));
        Assert.Contains("row[\"Body\"].IsBinary", envelope, StringComparison.Ordinal);
        Assert.Contains("Digest(row[\"Body\"].AsBinary)", envelope, StringComparison.Ordinal);
        Assert.Contains("MatchesOwner(stored.AsDocument, owner)", envelope, StringComparison.Ordinal);

        var direct = sources["Desktop.LiteDbDirectNativeEditApply"];
        var registered = sources["Desktop.LiteDbRegisteredNativeEditApply"];
        Assert.Contains("[NativeInboundRecoveryEnvelope.Column] = NativeInboundRecoveryEnvelope.Write(frame,", direct, StringComparison.Ordinal);
        Assert.Contains("[NativeInboundRecoveryEnvelope.Column] = NativeInboundRecoveryEnvelope.Write(page,", registered, StringComparison.Ordinal);
        Assert.Contains("prior![\"Payload\"].AsDocument[NativeInboundRecoveryEnvelope.Column]", registered, StringComparison.Ordinal);
        Assert.Contains("ReadDirectNativeEditAdmission(repository, frame, local, peer)",
            sources["Desktop.LiteDbDirectNativeInboundRecovery"], StringComparison.Ordinal);
        Assert.Contains("ReadRegisteredNativeInbound(owner, page)", sources["Desktop.LiteDbRegisteredNativeInboundRecovery"], StringComparison.Ordinal);
    }
}
