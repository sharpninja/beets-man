using BeetsMan.Desktop.Application.Library;
using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Shares the native recovery observations with the real selection fixture.</summary>
/// <remarks>2026-12-13: TEST-NATIVELIBRARY-001#ac-mock-then-bind independently verifies identity, criteria and explicit selection.</remarks>
internal static class NativeBatchGridRecoveryAssertions
{
    /// <summary>Contains the rejected selection, recovered result and subsequent explicit target.</summary>
    internal sealed record Observation(Guid OriginalSurface, Guid StaleResult, Guid OpenedSurface, Guid CurrentResult,
        string[] ReopenedTerms, CatalogSort? ReopenedSort, int ReopenCount, Guid? StaleSelection, Guid ExplicitSelectionResult,
        Guid ExplicitSelection);

    /// <summary>Requires exactly one scoped recovery and an explicit selection of the original recording.</summary>
    internal static void Verify(Observation observed, string[] criteria, CatalogSort sort, Guid target)
    {
        Assert.Equal(observed.OriginalSurface, observed.OpenedSurface);
        Assert.NotEqual(observed.StaleResult, observed.CurrentResult);
        Assert.Equal(criteria, observed.ReopenedTerms);
        Assert.Equal(sort, observed.ReopenedSort);
        Assert.Equal(1, observed.ReopenCount);
        Assert.Null(observed.StaleSelection);
        Assert.Equal(observed.CurrentResult, observed.ExplicitSelectionResult);
        Assert.Equal(target, observed.ExplicitSelection);
    }
}
