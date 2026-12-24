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

    internal const string ExternalEditOrder = "Refresh must match the exact independently edited stock order.";
    internal const string ExternalEditIdentity = "Refresh must publish a new result for the same owner and terms.";
    internal const string ExternalEditTitle = "The refreshed selection must expose the independently changed title.";
    internal const string ExternalEditMedia = "External catalog edit and refresh must preserve the original media bytes.";

    /// <summary>Checks the complete native result after stock beets has edited one catalog record.</summary>
    /// <remarks>2026-12-24: FR-NATIVELIBRARY-001#ac-native-update-write and TEST-NATIVELIBRARY-001 require independent catalog visibility and unchanged file bytes.</remarks>
    internal static void VerifyExternalEdit(ExternalEdit observation, string editedTitle)
    {
        var before = observation.Before.Query.Sent;
        var after = observation.After;
        Assert.True(SameCriteria(before, after.Query.Sent) && before.Owner == after.Query.SelectionOwner &&
            observation.Before.Identity != after.Identity && observation.Before.Sort == after.Sort, ExternalEditIdentity);
        Assert.True(!observation.Before.Query.Results.SequenceEqual(observation.StockOrder) &&
            after.Initial.Concat(after.Tail).SequenceEqual(observation.StockOrder) &&
            after.Query.SelectedItems.SequenceEqual(observation.StockOrder), ExternalEditOrder);
        Assert.True(string.Equals(editedTitle, observation.RefreshedTitle, StringComparison.Ordinal), ExternalEditTitle);
        Assert.True(string.Equals(observation.MediaBefore, observation.MediaAfter, StringComparison.Ordinal), ExternalEditMedia);
    }

    /// <summary>Records stock and application observations at the refresh boundary.</summary>
    internal sealed record ExternalEdit(Result Before, Result After, int[] StockOrder, string RefreshedTitle, string MediaBefore, string MediaAfter);

    private static bool SameCriteria(Query wanted, Query sent) =>
        wanted.Owner == sent.Owner && wanted.Kind == sent.Kind && wanted.Terms.SequenceEqual(sent.Terms, StringComparer.Ordinal);

    private static void VerifySorted(Case wanted, Result result)
    {
        Assert.True(result.Initial.SequenceEqual(wanted.Sorted.Take(wanted.FirstCount)) &&
            result.Tail.SequenceEqual(wanted.Sorted.Skip(wanted.FirstCount)), EntireFilteredOrder);
        VerifyQuery(new(wanted.Stock.Request, wanted.Sorted, wanted.Sorted), result.Query);
    }
}
