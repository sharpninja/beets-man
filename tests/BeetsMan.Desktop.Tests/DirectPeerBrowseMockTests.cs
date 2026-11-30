using BeetsMan.Desktop.Application.Library;
using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.DirectPeerBrowseAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Qualifies the shared browse assertions before binding the product query.</summary>
/// <remarks>2026-11-30: Exercise TEST-PEERSYNC-001 with independent expected rows and rejected observations.</remarks>
public sealed class DirectPeerBrowseMockTests
{
    private static readonly Guid FirstOccurrence = Guid.Parse("ad11b512-a613-4411-8d6f-d881780a3afe");
    private static readonly Guid SecondOccurrence = Guid.Parse("c8cbe91e-9a69-4480-8b5a-074ee311c74e");

    [Fact]
    public void SelectedCatalogUsesTheOrdinaryLibraryQuery() => Verify(Observe(), FirstOccurrence, SecondOccurrence);

    [Theory]
    [InlineData("private row selected")]
    [InlineData("private row lost")]
    [InlineData("artist lost")]
    [InlineData("album lost")]
    [InlineData("genre lost")]
    [InlineData("year lost")]
    [InlineData("committed rating lost")]
    [InlineData("staged rating lost")]
    [InlineData("staged rating leaked")]
    [InlineData("revert lost")]
    [InlineData("occurrence collapsed")]
    [InlineData("group ordering lost")]
    [InlineData("page truncated")]
    [InlineData("lost continuation")]
    [InlineData("stale cursor accepted")]
    [InlineData("private cursor accepted")]
    [InlineData("wrong binding accepted")]
    [InlineData("private file selected")]
    [InlineData("private file lost")]
    [InlineData("revocation hid local rows")]
    public void RejectsIncorrectSharedBrowseBehavior(string defect)
    {
        var correct = Observe();
        var wrong = defect switch
        {
            "private row selected" => correct with { SharedTitle = correct.PrivateTitle },
            "private row lost" => correct with { PrivateTitle = correct.SharedTitle },
            "artist lost" => correct with { Artist = null },
            "album lost" => correct with { Album = null },
            "genre lost" => correct with { Genre = null },
            "year lost" => correct with { Year = null },
            "committed rating lost" => correct with { SharedRating = null },
            "staged rating lost" => correct with { StagedRating = correct.SharedRating },
            "staged rating leaked" => correct with { PrivateRating = correct.StagedRating },
            "revert lost" => correct with { RevertedRating = correct.StagedRating },
            "occurrence collapsed" => correct with { PlaylistOccurrences = [FirstOccurrence] },
            "group ordering lost" => correct with { GroupedTitles = [.. correct.GroupedTitles.Reverse()] },
            "page truncated" => correct with { PageSize = 99 },
            "lost continuation" => correct with { FollowingTitle = null },
            "stale cursor accepted" => correct with { StalePageCode = null },
            "private cursor accepted" => correct with { PrivateCursorCode = null },
            "wrong binding accepted" => correct with { WrongBindingCode = null },
            "private file selected" => correct with { SharedAvailability = TrackAvailability.Downloaded },
            "private file lost" => correct with { PrivateAvailability = TrackAvailability.Unavailable },
            "revocation hid local rows" => correct with { RetainedAfterRevoke = false },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        Assert.ThrowsAny<XunitException>(() => Verify(wrong, FirstOccurrence, SecondOccurrence));
    }

    private static Observation Observe() => new("Amber Shared", "Private copy", "Shared Artist", "Shared Album", "Folk", 2024,
        1, 4, 5, 1, [FirstOccurrence, SecondOccurrence], ["Zebra Shared", "Amber Shared"], 100, "Shared page 100",
        "stale-catalog-cursor", "invalid-catalog-cursor", "direct-peer-catalog-unavailable", TrackAvailability.Unavailable,
        TrackAvailability.Downloaded, true);
}
