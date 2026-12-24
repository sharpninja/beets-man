using System.Text.Json;
using Xunit;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class LiteDbC4EntityParityTests
{
    /// <summary>Checks the owning Host physical-selection proof against the current C4 shape.</summary>
    /// <remarks>2026-12-06: TEST-RECORDS-002 compares the optional proof with the actual journal writer and reader.</remarks>
    [Fact]
    public void RegisteredHostPreparedPhysicalOwnerMatchesC4()
    {
        var model = Entities.Matches(Read(Prefix + "Slice003Model")).ToDictionary(match => match.Groups[1].Value, StringComparer.Ordinal);
        using var inventory = JsonDocument.Parse(Read(Prefix + "Slice003Inventory"));
        var host = Assert.Single(inventory.RootElement.EnumerateArray(), row => row.GetProperty("symbol").GetString() == "hostNativeApply");
        var shape = model["hostNativeApply"].Groups[4].Value;
        Assert.Equal(shape, host.GetProperty("documentShape").GetString());
        Assert.Contains("RegisteredNativeEditProof.PhysicalOwner is optional", shape, StringComparison.Ordinal);

        var sources = ReadProductionSources();
        var application = sources["Host.LiteDbRegisteredNativeEdit"];
        var owningProof = sources["Host.LiteDbRegisteredNativeEditRecovery"];
        var fields = ReadMappedFields(Span(owningProof, new("private static BsonDocument WriteRegisteredPhysicalOwner(", "};")));
        Assert.Equal(Words("ConfigurationPath CatalogPath MusicRoot"), fields);
        Assert.All(fields, field => Assert.Contains(field, shape, StringComparison.Ordinal));
        Assert.Contains("[RegisteredNativeEditPhysicalOwner] = WriteRegisteredPhysicalOwner(physicalOwner)", application, StringComparison.Ordinal);
        Assert.Contains("ReadRegisteredPhysicalOwner(existing[RegisteredNativeEditProof].AsDocument)", application, StringComparison.Ordinal);
        Assert.Contains("!proof[RegisteredNativeEditPhysicalOwner].IsDocument", owningProof, StringComparison.Ordinal);
    }
}
