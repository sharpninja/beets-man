using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.DirectPeerMetadataAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Qualifies direct tag edit observations before production binding.</summary>
/// <remarks>2026-11-30: Reject incorrect metadata, publication, and replays under TEST-PEERSYNC-001.</remarks>
public sealed class DirectPeerMetadataMockTests
{
    [Fact]
    public void SelectedMetadataHonorsReviewAndScope() => Verify(Observe());

    [Theory]
    [InlineData("private row")]
    [InlineData("overlay missing")]
    [InlineData("draft leaked")]
    [InlineData("revert lost")]
    [InlineData("final title missing")]
    [InlineData("artist missing")]
    [InlineData("album missing")]
    [InlineData("album artist missing")]
    [InlineData("year missing")]
    [InlineData("clear missing")]
    [InlineData("rating lost")]
    [InlineData("private altered")]
    [InlineData("media altered")]
    [InlineData("receipt altered")]
    [InlineData("job missing")]
    [InlineData("stale accepted")]
    [InlineData("changed replay accepted")]
    [InlineData("revoked changed")]
    [InlineData("concurrent artist duplicated")]
    public void RejectsIncorrectMetadataOutcome(string defect)
    {
        var correct = Observe();
        var wrong = defect switch
        {
            "private row" => correct with { InitialTitle = "Private title" },
            "overlay missing" => correct with { LocalStaged = "Shared original" },
            "draft leaked" => correct with { RemoteWhileStaged = "Draft title" },
            "revert lost" => correct with { Reverted = "Draft title" },
            "final title missing" => correct with { FinalTitle = "Shared original" },
            "artist missing" => correct with { FinalArtist = "" },
            "album missing" => correct with { FinalAlbum = "" },
            "album artist missing" => correct with { FinalAlbumArtist = "" },
            "year missing" => correct with { FinalYear = "" },
            "clear missing" => correct with { ClearedGenre = false },
            "rating lost" => correct with { MixedBatchRating = 1 },
            "private altered" => correct with { PrivateTitle = "Approved title" },
            "media altered" => correct with { OriginalMediaKept = false },
            "receipt altered" => correct with { AcceptedReceiptReplays = false },
            "job missing" => correct with { JobPublished = false },
            "stale accepted" => correct with { StaleCode = null },
            "changed replay accepted" => correct with { ChangedReplayCode = null },
            "revoked changed" => correct with { RevokedCode = null },
            "concurrent artist duplicated" => correct with { CompatibleArtistConverged = false },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        Assert.ThrowsAny<XunitException>(() => Verify(wrong));
    }

    private static Observation Observe() => new("Shared original", "Draft title", "Shared original", "Shared original", "Approved title",
        "New artist", "Reviewed album", "Reviewed album artist", "2025", true, 4, "Private title", true, true, true, "stale-track-tags",
        "operation-intent-mismatch", "direct-peer-catalog-read-only", true);
}
