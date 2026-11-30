using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.DirectPeerAuthoringAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Validates playlist and listener observations before committing them through standalone storage.</summary>
/// <remarks>2026-11-29: Exercise mock-first TEST-PEERSYNC-001 coverage and private edit boundaries.</remarks>
public sealed class DirectPeerAuthoringMockTests
{
    [Fact]
    public void AuthoredPlaylistAndListeningRecordsSurviveDirectSync() => Verify(Observe());

    [Theory]
    [InlineData("collapsed repeated playlist entries")]
    [InlineData("lost repeated track")]
    [InlineData("leaked staged playlist")]
    [InlineData("published reverted playlist")]
    [InlineData("leaked staged favorite")]
    [InlineData("lost committed favorite")]
    [InlineData("lost favorite removal")]
    [InlineData("play stayed pending")]
    [InlineData("changed replay result")]
    [InlineData("duplicated play delivery")]
    [InlineData("changed play identity")]
    [InlineData("lost playlist receipt")]
    [InlineData("leaked draft")]
    [InlineData("changed private catalog")]
    public void InvalidAuthoringObservationsAreRejected(string defect)
    {
        var correct = Observe();
        var rejected = defect switch
        {
            "collapsed repeated playlist entries" => correct with { ReceivedOccurrences = [correct.ExpectedOccurrences[0]] },
            "lost repeated track" => correct with { ReceivedTracks = [correct.TrackId] },
            "leaked staged playlist" => correct with { StagedPlaylistVisible = true },
            "published reverted playlist" => correct with { RevertedPlaylistVisible = true },
            "leaked staged favorite" => correct with { StagedFavoriteVisible = true },
            "lost committed favorite" => correct with { CommittedFavoriteVisible = false },
            "lost favorite removal" => correct with { FavoriteRemovalVisible = true },
            "play stayed pending" => correct with { LocalPlayPending = true },
            "changed replay result" => correct with { SamePlayOnReplay = false },
            "duplicated play delivery" => correct with { ReceivedPlays = 2 },
            "changed play identity" => correct with { ReceivedPlayId = Guid.Empty },
            "lost playlist receipt" => correct with { SamePlaylistReceipt = false },
            "leaked draft" => correct with { PrivateDraftVisible = true },
            "changed private catalog" => correct with { OwnLibraryPreserved = false },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        Assert.ThrowsAny<XunitException>(() => Verify(rejected));
    }

    private static Observations Observe()
    {
        Guid track = new("70ae4323-3ac3-4921-b2c8-3fff59d8f830");
        Guid play = new("cc772e84-94c8-47fd-ac5d-81298a1dd3a9");
        Guid[] entries = [new("733e8ede-b04a-4ccd-bf5f-38b436aa7123"), new("b0e84685-7aa3-47d8-a88c-4a14f80a24d0")];
        return new(track, entries, entries, [track, track], false, false, false, true, false, false, true, 1, play, play, true, false, true);
    }
}
