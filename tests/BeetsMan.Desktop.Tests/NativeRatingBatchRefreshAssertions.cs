using BeetsMan.Desktop.Application.Library;
using Xunit;

namespace BeetsMan.Testing;

/// <summary>Checks the displayed destination after a reviewed rating batch is resolved.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query and FR-LIBRARY-003#ac-rating-batch keep the scoped result and explicit header order.</remarks>
internal static class NativeRatingBatchRefreshAssertions
{
    internal const string KeepDestination = "Batch resolution must reopen the same native or ordinary result owner.";
    internal const string KeepNativeTerms = "Batch resolution must repeat the exact native terms without changing the selected owner.";
    internal const string KeepSort = "Batch resolution must keep the explicit shared header order.";

    internal sealed record Input(bool Commit, string[]? NativeTerms, CatalogSort Sort, int[] InitialOrder, int[] AfterOrder, int CommittedRating);
    internal sealed record Result(Guid BeforeId, Guid AfterId, string[]? NativeTerms, CatalogSort Sort, int[] InitialOrder,
        int[] AfterOrder, int NativeQueryCount, bool OwnerMatches, int StagedRating, int FinalRating, bool ReturnedToEmptyBatch);
    internal interface IAdapter
    {
        Task<Result> ResolveAsync(Input input);
    }

    internal static async Task VerifyAsync(Input expected, IAdapter owner)
    {
        var actual = await owner.ResolveAsync(expected).ConfigureAwait(false);
        Assert.NotEqual(actual.BeforeId, actual.AfterId);
        Assert.True((expected.NativeTerms is null) == (actual.NativeTerms is null) &&
            actual.NativeQueryCount == (expected.NativeTerms is null ? 0 : 1), KeepDestination);
        if (expected.NativeTerms is { } terms)
            Assert.True(actual.OwnerMatches && terms.SequenceEqual(actual.NativeTerms!, StringComparer.Ordinal), KeepNativeTerms);
        Assert.True(actual.Sort == expected.Sort, KeepSort);
        Assert.Equal(expected.InitialOrder, actual.InitialOrder);
        Assert.Equal(expected.AfterOrder, actual.AfterOrder);
        Assert.Equal(5, actual.StagedRating);
        Assert.Equal(expected.CommittedRating, actual.FinalRating);
        Assert.True(actual.ReturnedToEmptyBatch);
    }
}
