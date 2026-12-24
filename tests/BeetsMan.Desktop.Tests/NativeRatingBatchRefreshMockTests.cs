using BeetsMan.Desktop.Application.Library;
using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.NativeRatingBatchRefreshAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Verifies native and ordinary batch return behavior over independent test-owned catalog data.</summary>
/// <remarks>2026-12-13: TEST-NATIVELIBRARY-001#ac-mock-then-bind rejects a dropped filter, ordinary fallback and lost header order.</remarks>
public sealed class NativeRatingBatchRefreshMockTests
{
    [Theory]
    [InlineData(true, true, null, null)]
    [InlineData(false, true, null, null)]
    [InlineData(true, false, null, null)]
    [InlineData(false, false, null, null)]
    [InlineData(true, true, "DropNativeFilter", KeepNativeTerms)]
    [InlineData(false, true, "OrdinaryFallback", KeepDestination)]
    [InlineData(false, true, "DiscardSort", KeepSort)]
    public async Task ResolvesBatchWithExactQueryOwnerAndHeaderOrder(bool commit, bool native, string? defect, string? rejection)
    {
        var wanted = new Input(commit, native ? ["artist:Cedar", "title+"] : null,
            new(CatalogSortKey.Rating, Descending: true),
            native ? [401, 102, 101] : [301, 401, 102, 101],
            native ? commit ? [101, 401, 102] : [401, 102, 101] : commit ? [101, 301, 401, 102] : [301, 401, 102, 101],
            commit ? 5 : 1);
        var owner = new TestOwner(defect);
        if (rejection is null)
            await VerifyAsync(wanted, owner);
        else
            Assert.Contains(rejection, (await Assert.ThrowsAsync<TrueException>(() => VerifyAsync(wanted, owner))).Message);
    }

    private sealed class TestOwner(string? defect) : IAdapter
    {
        private static readonly (int Id, string Artist, int Rating)[] Stock =
            [(101, "Cedar", 1), (102, "Cedar", 3), (301, "Birch", 5), (401, "Cedar", 4)];

        public Task<Result> ResolveAsync(Input input)
        {
            var local = Stock.ToDictionary(track => track.Id, track => track.Rating);
            var privateBatch = new Dictionary<int, int> { [101] = 5 };
            var before = ReadRows(input.NativeTerms, input.Sort, local);
            var staged = privateBatch[101];
            if (input.Commit)
                local[101] = privateBatch[101];
            privateBatch.Clear();
            var terms = defect switch { "DropNativeFilter" => ["title+"], "OrdinaryFallback" => null, _ => input.NativeTerms };
            var sort = defect is "DiscardSort" ? new(CatalogSortKey.Title) : input.Sort;
            return Task.FromResult(new Result(Guid.NewGuid(), Guid.NewGuid(), terms, sort, before, ReadRows(terms, sort, local),
                terms is null ? 0 : 1, true, staged, local[101], privateBatch.Count == 0));
        }

        private static int[] ReadRows(string[]? terms, CatalogSort sort, Dictionary<int, int> local)
        {
            var rows = Stock.Where(track => terms?.Contains("artist:Cedar", StringComparer.Ordinal) != true ||
                track.Artist is "Cedar").Select(track => track.Id);
            return sort.Key == CatalogSortKey.Rating
                ? [.. rows.OrderByDescending(id => local[id]).ThenBy(id => id)]
                : [.. rows];
        }
    }
}
