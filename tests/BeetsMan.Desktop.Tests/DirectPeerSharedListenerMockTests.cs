using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.DirectPeerSharedListenerAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Verifies listener test assertions with independent outcomes before the production binding.</summary>
/// <remarks>2026-11-30: Cover private versus published listener records for TEST-PEERSYNC-001.</remarks>
public sealed class DirectPeerSharedListenerMockTests
{
    [Fact]
    public void SharedListenerObservationPreservesCatalogBoundaries() => Verify(Observe());

    [Theory]
    [InlineData("overlay missing")]
    [InlineData("unapproved edit leaked")]
    [InlineData("revert failed")]
    [InlineData("approved favorite lost")]
    [InlineData("mixed batch missed rating")]
    [InlineData("favorite removal lost")]
    [InlineData("private favorite changed")]
    [InlineData("private rating changed")]
    [InlineData("private history changed")]
    [InlineData("shared play duplicated")]
    [InlineData("shared play changed")]
    [InlineData("duplicate result changed")]
    [InlineData("favorite replay changed")]
    [InlineData("changed play accepted")]
    [InlineData("stale favorite accepted")]
    public void RejectsBadListenerOutcome(string defect)
    {
        var correct = Observe();
        var incorrect = defect switch
        {
            "overlay missing" => correct with { StagedLocally = false },
            "unapproved edit leaked" => correct with { PublishedBeforeApproval = true },
            "revert failed" => correct with { FavoriteAfterRevert = true },
            "approved favorite lost" => correct with { ApprovedFavorite = false },
            "mixed batch missed rating" => correct with { ApprovedRating = 1 },
            "favorite removal lost" => correct with { RemovedFavorite = true },
            "private favorite changed" => correct with { PrivateFavorite = false },
            "private rating changed" => correct with { PrivateRating = 3 },
            "private history changed" => correct with { PrivatePlays = 2 },
            "shared play duplicated" => correct with { SharedPlays = 2 },
            "shared play changed" => correct with { ExactSharedPlay = false },
            "duplicate result changed" => correct with { DuplicateReturnedOriginal = false },
            "favorite replay changed" => correct with { FavoriteReceiptReplayed = false },
            "changed play accepted" => correct with { AlteredPlayFailure = null },
            "stale favorite accepted" => correct with { StaleFavoriteFailure = null },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        Assert.ThrowsAny<XunitException>(() => Verify(incorrect));
    }

    private static Observations Observe() => new(true, false, false, true, 3, false, true, 5, 1, 1, true, true, true,
        "play-identity-mismatch", "stale-local-favorite");
}
