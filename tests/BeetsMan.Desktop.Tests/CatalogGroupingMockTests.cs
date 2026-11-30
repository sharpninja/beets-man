using Xunit;
using static BeetsMan.Desktop.Tests.CatalogGroupingAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Proves the independently pinned grouping assertions catch lost identities and incompatible cursors.</summary>
/// <remarks>2026-11-27: Mock gate for FR-LIBRARY-003#ac-music-grouping and TEST-LIBRARY-005.</remarks>
public sealed class CatalogGroupingMockTests
{
    /// <summary>Applies all grouping and sort cases to a scripted catalog response.</summary>
    [Theory]
    [InlineData("None", false)]
    [InlineData("Artist", false)]
    [InlineData("Album", false)]
    [InlineData("Genre", false)]
    [InlineData("Year", false)]
    [InlineData("Year", true)]
    public Task MusicGroups_MatchContract(string grouping, bool descending)
    {
        var scripted = Expected(grouping, descending).Pages;
        return VerifyReadAsync(grouping, descending, (requested, order, cursor) =>
        {
            if (requested != grouping || order != descending)
                return Task.FromResult(new Page([], null, CursorRejected: cursor is not null));
            var index = cursor switch { null => 0, "second" => 1, "third" => 2, _ => throw new InvalidOperationException() };
            var next = index switch { 0 => "second", 1 => "third", _ => null };
            return Task.FromResult(new Page([.. scripted[index].Select(id => (id, Tracks.Single(track => track.Key == PlaylistTracks[id - 1]).Year))], next));
        }, () => Task.FromResult(Enumerable.Range(1, PlaylistTracks.Length).ToArray()));
    }

    /// <summary>Changes one observed result at a time so each violation is rejected by the shared contract.</summary>
    [Fact]
    public void RejectsGroupingWithinEachPageAndLostOccurrenceOrder()
    {
        var expected = Expected("Year", false);
        Observation[] wrong =
        [
            expected with { Pages = [[2, 3], [6, 4], [1, 5]] },
            expected with { Pages = [[6, 1], [1, 2], [3, 4]] },
            expected with { Pages = [[6, 1], [5, 2], [3, 7]] },
            expected with { Years = [(1, 1998), (2, 2002), (3, 2002), (4, 1), (5, 1998), (6, 1998)] },
            expected with { OtherGroupingCursorRejected = false },
            expected with { SavedOrder = [6, 1, 5, 2, 3, 4, 7] }
        ];
        Assert.All(wrong, observation => Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => Verify("Year", false, observation)));
    }
}
