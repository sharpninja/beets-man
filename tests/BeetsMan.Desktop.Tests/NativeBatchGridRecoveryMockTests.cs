using BeetsMan.Desktop.Application.Library;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Proves the exact caller recovery contract for selection invalidated by a local catalog change.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query and FR-LIBRARY-002#ac-batch-local preserve the current filter and sort across a batch revision.</remarks>
public sealed class NativeBatchGridRecoveryMockTests
{
    /// <summary>A stale click opens a fresh result on the same surface and requires a new selection.</summary>
    [Fact]
    public void MockRejectsReplayedSelectionLostFilterAndUnchangedResult()
    {
        var criteria = new[] { "artist:Cedar", "title+" };
        var sort = new CatalogSort(CatalogSortKey.Rating, Descending: true);
        var surface = Guid.NewGuid();
        var retired = Guid.NewGuid();
        var current = Guid.NewGuid();
        var target = Guid.NewGuid();
        var observed = new NativeBatchGridRecoveryAssertions.Observation(surface, retired, surface, current, criteria, sort,
            1, null, current, target);
        NativeBatchGridRecoveryAssertions.Verify(observed, criteria, sort, target);
        var wrong = new[]
        {
            observed with { OpenedSurface = Guid.NewGuid() },
            observed with { CurrentResult = retired },
            observed with { ReopenedTerms = ["title+"] },
            observed with { ReopenedSort = null },
            observed with { ReopenCount = 2 },
            observed with { StaleSelection = target },
            observed with { ExplicitSelectionResult = retired },
            observed with { ExplicitSelection = Guid.NewGuid() }
        };
        foreach (var rejection in wrong)
            Assert.ThrowsAny<XunitException>(() => NativeBatchGridRecoveryAssertions.Verify(rejection, criteria, sort, target));
    }
}

