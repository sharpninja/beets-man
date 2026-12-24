using BeetsMan.Desktop.Application.Library;
using Xunit;
using static BeetsMan.Testing.NativeLibraryManagementReadAssertions;

namespace BeetsMan.Testing;

/// <summary>Checks a header sort and subsequent reopen against the complete current native result.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query and FR-MUSICGRID-001#ac-continuous-scroll retain the native match set through shared grid actions.</remarks>
internal static class NativeQueryHeaderSortAssertions
{
    internal const string ExactCriteria = "A header sort must repeat the exact native owner and criteria.";
    internal const string EntireFilteredOrder = "A header sort must order every native match before realizing its viewport.";
    internal const string SortRetainedOnReopen = "Reopening the native result must retain its display sort and exact criteria.";

    internal sealed record Result(Guid Identity, QueryObservation Query, CatalogSort? Sort, int[] Initial, int[] Tail);
    internal sealed record Case(QueryCase Stock, CatalogSort Sort, int[] Sorted, int FirstCount);

    internal interface IAdapter
    {
        Task<Result> OpenAsync(Query query, int firstCount);
        Task<Result> SortAsync(CatalogSort sort);
        Task<Result> ReopenAsync();
    }

    internal static async Task VerifyAsync(Case wanted, IAdapter adapter)
    {
        var stock = await adapter.OpenAsync(wanted.Stock.Request, wanted.FirstCount).ConfigureAwait(false);
        VerifyQuery(wanted.Stock, stock.Query);
        Assert.Null(stock.Sort);
        Assert.True(stock.Initial.Concat(stock.Tail).SequenceEqual(wanted.Stock.Results), EntireFilteredOrder);

        var sorted = await adapter.SortAsync(wanted.Sort).ConfigureAwait(false);
        Assert.True(SameCriteria(wanted.Stock.Request, sorted.Query.Sent), ExactCriteria);
        Assert.Equal(wanted.Sort, sorted.Sort);
        Assert.NotEqual(stock.Identity, sorted.Identity);
        VerifySorted(wanted, sorted);

        var reopened = await adapter.ReopenAsync().ConfigureAwait(false);
        Assert.True(SameCriteria(wanted.Stock.Request, reopened.Query.Sent) && reopened.Sort == wanted.Sort, SortRetainedOnReopen);
        Assert.NotEqual(sorted.Identity, reopened.Identity);
        VerifySorted(wanted, reopened);
    }

    private static bool SameCriteria(Query wanted, Query sent) =>
        wanted.Owner == sent.Owner && wanted.Kind == sent.Kind && wanted.Terms.SequenceEqual(sent.Terms, StringComparer.Ordinal);

    private static void VerifySorted(Case wanted, Result result)
    {
        Assert.True(result.Initial.SequenceEqual(wanted.Sorted.Take(wanted.FirstCount)) &&
            result.Tail.SequenceEqual(wanted.Sorted.Skip(wanted.FirstCount)), EntireFilteredOrder);
        VerifyQuery(new(wanted.Stock.Request, wanted.Sorted, wanted.Sorted), result.Query);
    }
}
