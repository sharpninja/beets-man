using System.Text.Json;
using Xunit;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class LiteDbC4EntityParityTests
{
    /// <summary>Checks review ownership and the distinction between an ordinary accepted rating and an authorized settlement.</summary>
    [Fact]
    public void RegisteredNativeRatingConflictRetainsDistinctScopedEvidenceInTheExistingOwners()
    {
        using var inventory = JsonDocument.Parse(Read(Prefix + "Slice003Inventory"));
        var rows = inventory.RootElement.EnumerateArray().ToDictionary(entry => entry.GetProperty("symbol").GetString()!,
            entry => entry.GetProperty("documentShape").GetString(), StringComparer.Ordinal);
        Assert.Contains("RegisteredNativeRatingConflict", rows["desktopOperation"], StringComparison.Ordinal);
        Assert.Contains("RegisteredRatingSupersession", rows["desktopOperation"], StringComparison.Ordinal);
        Assert.Contains("RegisteredNativeRatingCompetition", rows["hostReceipt"], StringComparison.Ordinal);
        Assert.Contains("RegisteredNativeRatingSuperseded", rows["hostReceipt"], StringComparison.Ordinal);
        Assert.Contains("NativeRatingResolution", rows["hostChange"], StringComparison.Ordinal);
        var source = ReadProductionSources();
        Assert.Contains("RegisteredRatingHoldKey(owner, original)", source["Desktop.LiteDbRegisteredNativeRatingReview"], StringComparison.Ordinal);
        Assert.Contains("current.Row[RegisteredRatingSupersededField] = encoded", source["Desktop.LiteDbRegisteredNativeRatingSettlement"], StringComparison.Ordinal);
        Assert.Contains("ReadRegisteredRatingOwner(library, original.StableTrackId) != request.Review.Host",
            source["Host.LiteDbRegisteredNativeRatingConflicts"], StringComparison.Ordinal);
        Assert.Contains("WriteRegisteredRatingDecision(rows, OperationId(authored), authored, RegisteredRatingSupersededType",
            source["Host.LiteDbRegisteredNativeRatingConflicts"], StringComparison.Ordinal);
    }
}
