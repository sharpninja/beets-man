using BeetsMan.Desktop.Application.Dispatch;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Qualifies isolation between primary and shared Library projections.</summary>
/// <remarks>2026-11-30: Exercise TEST-PEERSYNC-001 for FR-PEERSYNC-001#ac-committed-records and FR-DISPATCH-001#ac-update.</remarks>
public sealed class DirectCatalogLibraryMockTests
{
    [Theory]
    [InlineData("correct")]
    [InlineData("primary request routed to peer")]
    [InlineData("shared request routed to primary")]
    [InlineData("shared request routed to wrong catalog")]
    [InlineData("higher old revision replaced selection")]
    [InlineData("stale row selection")]
    [InlineData("primary return routed to peer")]
    public void CatalogSelectionFencesRequestsAndResults(string scenario)
    {
        var selected = new DirectPeerCatalogTarget(Guid.NewGuid(), Guid.NewGuid());
        var correct = new DirectCatalogLibraryAssertions.Observation(null, selected, null, "Shared copy", "Private copy", true);
        var observed = scenario switch
        {
            "primary request routed to peer" => correct with { InitialTarget = selected },
            "shared request routed to primary" => correct with { SharedTarget = null },
            "shared request routed to wrong catalog" => correct with { SharedTarget = selected with { LocalCatalogId = Guid.NewGuid() } },
            "higher old revision replaced selection" => correct with { SharedTitle = "Old private response" },
            "stale row selection" => correct with { SelectionCleared = false },
            "primary return routed to peer" => correct with { ReturnTarget = selected, ReturnTitle = "Shared copy" },
            _ => correct
        };
        void VerifySelection() => DirectCatalogLibraryAssertions.Verify(selected, observed);
        if (string.Equals(scenario, "correct", StringComparison.Ordinal))
            VerifySelection();
        else
            Assert.ThrowsAny<XunitException>(VerifySelection);
    }
}

/// <summary>Checks that a catalog change preserves request identity and rejects an old catalog projection.</summary>
/// <remarks>2026-11-30: Reuse the qualified observations against Toolkit bindings for FR-DISPATCH-001#ac-update.</remarks>
internal static class DirectCatalogLibraryAssertions
{
    internal sealed record Observation(DirectPeerCatalogTarget? InitialTarget, DirectPeerCatalogTarget? SharedTarget,
        DirectPeerCatalogTarget? ReturnTarget, string? SharedTitle, string? ReturnTitle, bool SelectionCleared);

    internal static void Verify(DirectPeerCatalogTarget target, Observation actual)
    {
        Assert.Null(actual.InitialTarget);
        Assert.Equal(target, actual.SharedTarget);
        Assert.Null(actual.ReturnTarget);
        Assert.Equal("Shared copy", actual.SharedTitle);
        Assert.Equal("Private copy", actual.ReturnTitle);
        Assert.True(actual.SelectionCleared);
    }
}
