using BeetsMan.Desktop.Application.Library;
using BeetsMan.Testing;
using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.NativeLibraryManagementReadAssertions;
using static BeetsMan.Testing.NativeQueryHeaderSortAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Checks native query header sorting against independent stock and local-rating fixture data.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query, FR-MUSICGRID-001#ac-continuous-scroll and TEST-NATIVELIBRARY-001#ac-mock-then-bind.</remarks>
public sealed class NativeQueryHeaderSortMockTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("ReplaceNativeTerms", ExactCriteria)]
    [InlineData("RealizedRowsOnly", EntireFilteredOrder)]
    [InlineData("LoseSortOnReopen", SortRetainedOnReopen)]
    public async Task HeaderSortKeepsNativeScopeAndCompleteSelectedOrder(string? defect, string? rejection)
    {
        var owner = new Owner(Guid.NewGuid(), Guid.NewGuid(), 3);
        var query = new Query(owner, EntityKind.Item, ["artist:Aster and the Coast", "title+"]);
        var wanted = new Case(new(query, [13, 11, 12], [13, 11, 12]), new(CatalogSortKey.Rating, Descending: true), [12, 13, 11], 2);
        var provider = new TestNativeResultOwner(defect);
        if (rejection is null)
            await VerifyAsync(wanted, provider);
        else
            Assert.Contains(rejection, (await Assert.ThrowsAsync<TrueException>(() => VerifyAsync(wanted, provider))).Message);
    }

    /// <summary>Distinguishes an independent stock catalog edit from stale, substituted, or file-changing observations.</summary>
    /// <remarks>2026-12-24: FR-NATIVELIBRARY-001#ac-native-update-write and TEST-NATIVELIBRARY-001 carry the same checks to the actual refresh route.</remarks>
    [Theory]
    [InlineData(null, null)]
    [InlineData("stale-order", ExternalEditOrder)]
    [InlineData("old-result-id", ExternalEditIdentity)]
    [InlineData("stale-title", ExternalEditTitle)]
    [InlineData("changed-file", ExternalEditMedia)]
    public void ExternalCatalogEditRefreshRejectsIncorrectObservation(string? defect, string? rejection)
    {
        var owner = new Owner(Guid.NewGuid(), Guid.NewGuid(), 3);
        var query = new Query(owner, EntityKind.Item, ["artist:Cedar", "title+"]);
        var first = new[] { 101, 102, 401 };
        var updated = new[] { 102, 401, 101 };
        var before = new Result(Guid.NewGuid(), new(query, first, owner, first), null, [101, 102], [401]);
        var shown = defect is "stale-order" ? first : updated;
        var after = new Result(defect is "old-result-id" ? before.Identity : Guid.NewGuid(),
            new(query, shown, owner, shown), null, shown[..2], shown[2..]);
        var observation = new ExternalEdit(before, after, updated, defect is "stale-title" ? "Arrival" : "Zulu Arrival",
            "unchanged", defect is "changed-file" ? "modified" : "unchanged");

        if (rejection is null)
            VerifyExternalEdit(observation, "Zulu Arrival");
        else
            Assert.Contains(rejection, Assert.Throws<TrueException>(() => VerifyExternalEdit(observation, "Zulu Arrival")).Message,
                StringComparison.Ordinal);
    }

    private sealed class TestNativeResultOwner(string? defect) : IAdapter
    {
        private static readonly (int Id, string Artist)[] NativeRows =
            [(13, "Aster and the Coast"), (99, "Unrelated"), (11, "Aster and the Coast"), (12, "Aster and the Coast")];
        private static readonly IReadOnlyDictionary<int, int> Ratings = new Dictionary<int, int> { [11] = 1, [12] = 5, [13] = 3, [99] = 4 };
        private Query query = null!;
        private int firstCount;
        private CatalogSort? sort;

        public Task<Result> OpenAsync(Query request, int count)
        {
            query = request;
            firstCount = count;
            return ReadOwnerAsync(query, sort);
        }

        public Task<Result> SortAsync(CatalogSort requested)
        {
            sort = requested;
            return ReadOwnerAsync(defect is "ReplaceNativeTerms" ? query with { Terms = ["title+"] } : query, selectedSort: sort);
        }

        public Task<Result> ReopenAsync() => ReadOwnerAsync(query, defect is "LoseSortOnReopen" ? null : sort);

        private Task<Result> ReadOwnerAsync(Query requested, CatalogSort? selectedSort)
        {
            var artist = requested.Terms.FirstOrDefault(term => term.StartsWith("artist:", StringComparison.Ordinal));
            var matching = NativeRows.Where(row => artist is null || string.Equals("artist:" + row.Artist, artist, StringComparison.Ordinal))
                .Select(row => row.Id).ToArray();
            var ordered = selectedSort is null ? matching : defect is "RealizedRowsOnly"
                ? [.. matching.Take(firstCount).OrderByDescending(id => Ratings[id]), .. matching.Skip(firstCount)]
                : matching.OrderByDescending(id => Ratings[id]).ToArray();
            return Task.FromResult(new Result(Guid.NewGuid(), new(requested, ordered, requested.Owner, ordered), selectedSort,
                ordered.Take(firstCount).ToArray(), ordered.Skip(firstCount).ToArray()));
        }
    }
}
