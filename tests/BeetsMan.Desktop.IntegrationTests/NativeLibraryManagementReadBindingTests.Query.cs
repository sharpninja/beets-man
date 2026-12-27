using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using static BeetsMan.Testing.NativeLibraryManagementReadAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeLibraryManagementReadBindingTests
{
    /// <summary>Compares the real grid and its complete selection to the separately observed stock query order.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query and TEST-NATIVELIBRARY-001#ac-mock-then-bind keep the accepted scoped terms, cases and assertions.</remarks>
    [Theory]
    [InlineData("keyword",       false, new[] { "Arrival", "id+" })]
    [InlineData("field",         false, new[] { "artist:Cedar", "title+" })]
    [InlineData("range",         false, new[] { "year:2020..2021", "year-", "title+" })]
    [InlineData("exclusion",     false, new[] { "^genre:Jazz", "year+", "title+" })]
    [InlineData("combination",   false, new[] { "Arrival", "artist:Cedar", ",", "genre:Jazz", "year-", "title+" })]
    [InlineData("album",         true,  new[] { "title:Arrival", "year-", "album+" })]
    [InlineData("album-keyword", true,  new[] { "Passage", "year-", "album+" })]
    [InlineData("album-field",   true,  new[] { "albumartist:Juniper", "year+" })]
    [InlineData("album-range",   true,  new[] { "year:2019..2021", "year+" })]
    [InlineData("album-exclusion", true, new[] { "^genre:Jazz", "year+" })]
    [InlineData("album-combination", true, new[] { "album:Passage", "^year:2023", ",", "albumartist:Birch", "year+", "album+" })]
    [InlineData("empty", false, new[] { "title:=Never Recorded", "id+" })]
    [Trait("Category", "NativeDesktop")]
    public async Task NativeQueriesMatchBeets(string scenario, bool albums, string[] terms)
    {
        using var fixture = new StockFixture();
        await fixture.SeedAsync();
        var expected = ExpectedRows(scenario);
        var independent = await fixture.StockIdsAsync(albums, terms);
        Assert.Equal(expected.Results, independent);
        var independentMembers = albums ? await StockMembersAsync(fixture, independent) : independent;
        Assert.Equal(expected.SelectedItems, independentMembers);

        var query = new Query(fixture.ExpectedOwner, albums ? EntityKind.Album : EntityKind.Item, terms);
        await VerifyQueryAsync(new(query, independent, independentMembers), new StockReadPort(fixture), fixture.ProofLocations);
    }

    /// <summary>Verifies malformed stock syntax and a foreign owner yield distinct typed failures before grid publication.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query observes real beets parse failure and the exact owner fence independently.</remarks>
    [Fact]
    [Trait("Category", "NativeDesktop")]
    public async Task StockParseFailureAndForeignBindingStayDistinct()
    {
        using var fixture = new StockFixture();
        await fixture.SeedAsync();
        var surface = Guid.NewGuid();
        var request = new OpenNativeMusicGrid(surface, fixture.Scope, NativeEntityKind.Item, ["year:unparseable..2021"], 1);
        var invalid = Assert.IsType<Outcome<MusicGridResult>.Invalid>(await fixture.Routes.QueryAsync(request, fixture.Context, fixture.Token));
        Assert.Equal("native-query-terms-invalid", Assert.Single(invalid.Issues).Code);
        Assert.Equal(NativeWorkerStatus.Invalid, Assert.Single(fixture.Calls).Reply.Status);
        var unauthorized = request with { ExpectedOwner = request.ExpectedOwner with { LocalCatalogId = Guid.NewGuid() } };
        Assert.IsType<Outcome<MusicGridResult>.Conflict>(await fixture.Routes.QueryAsync(unauthorized, fixture.Context, fixture.Token));
        Assert.Single(fixture.Calls);
    }

    private static async Task<int[]> StockMembersAsync(StockFixture fixture, IEnumerable<int> albums)
    {
        var items = new List<int>();
        foreach (var album in albums)
            items.AddRange(await fixture.StockIdsAsync(false, FormattableString.Invariant($"album_id:{album}")));
        return [.. items];
    }

    private static (int[] Results, int[] SelectedItems) ExpectedRows(string scenario) => scenario switch
    {
        "keyword" => ([101, 201, 401], [101, 201, 401]),
        "field" or "range" => ([101, 102, 401], [101, 102, 401]),
        "exclusion" => ([301, 401, 101, 102], [301, 401, 101, 102]),
        "combination" => ([201, 202, 101, 401], [201, 202, 101, 401]),
        "album" or "album-keyword" => ([20, 10], [201, 202, 101, 102]),
        "album-field" => ([20], [201, 202]),
        "album-range" or "album-exclusion" or "album-combination" => ([30, 10], [301, 101, 102]),
        "empty" => ([], []),
        _ => throw new ArgumentOutOfRangeException(nameof(scenario))
    };

    private sealed partial class StockReadPort : INativeLibraryReadPort
    {
        private readonly StockFixture fixture;
        private readonly bool blockInitialInspection;

        /// <summary>Binds the read operations to the selected stock fixture.</summary>
        /// <remarks>2026-12-26: FR-NATIVELIBRARY-001#ac-inspection and TEST-NATIVELIBRARY-001#ac-mock-then-bind select whether the initial inspection acquires the blocker independently of the recovery retry.</remarks>
        /// <param name="fixture">The approved stock owner and its read routes.</param>
        /// <param name="blockInitialInspection">Whether the initial inspection exercises the stock read blocker.</param>
        internal StockReadPort(StockFixture fixture, bool blockInitialInspection = false)
        {
            this.fixture = fixture;
            this.blockInitialInspection = blockInitialInspection;
        }

        public async Task<QueryObservation> ReadAsync(Query request)
        {
            Assert.Equal(fixture.ExpectedOwner, request.Owner);
            var surface = Guid.NewGuid();
            var kind = request.Kind == EntityKind.Album ? NativeEntityKind.Album : NativeEntityKind.Item;
            var actual = Accepted(await fixture.Routes.QueryAsync(
                new OpenNativeMusicGrid(surface, fixture.Scope, kind, [.. request.Terms], InitialCount: 1), fixture.Context, fixture.Token));
            Assert.Equal(Math.Min(1, actual.Count), actual.Initial.Rows.Length);
            var worker = Assert.Single(fixture.Calls, call => call.Request.Operation == NativeWorkerOperation.Query);
            Assert.Equal(fixture.Locations, worker.Request.Locations);
            Assert.Null(worker.Request.Approval);
            var wire = Assert.IsType<NativeCatalogQuery>(worker.Request.Query);
            var native = Assert.IsType<NativeCatalogQueryReadback>(worker.Reply.Query);

            if (actual.Count == 0)
            {
                Assert.Empty(native.Matches);
                return new(new(fixture.ExpectedOwner, Kind(native.Kind), wire.Terms), [], fixture.ExpectedOwner, []);
            }
            var complete = Accepted(await fixture.Routes.QueryAsync(
                new ReadMusicGridRange(surface, actual.ResultId, 0, actual.Count), fixture.Context, fixture.Token));
            var mapped = complete.Rows.Select(row => fixture.Mappings[row.Key.CatalogId]).ToArray();
            Assert.Equal(native.Matches.Select(row => row.Entity.NativeKey), mapped.Select(row => row.NativeKey));
            Assert.All(mapped, row => Assert.Equal((fixture.Scope.LibraryId, fixture.Scope.LocalCatalogId),
                (row.LibraryId, row.LocalCatalogId)));
            var orderedKeys = complete.Rows.Select(row => row.Key).Reverse().ToArray();
            var selection = new ResolveMusicGridSelection(surface, actual.ResultId, [.. orderedKeys], []);
            var selected = Accepted(await fixture.Routes.QueryAsync(selection, fixture.Context, fixture.Token));
            Assert.Equal(complete.Rows.Select(row => row.Key), selected.Rows.Select(row => row.Key));
            var entire = Accepted(await fixture.Routes.QueryAsync(selection with { RowKeys = [], EntireResult = true },
                fixture.Context, fixture.Token));
            Assert.Equal(selected.Rows.Select(row => row.Key), entire.Rows.Select(row => row.Key));
            var selectedItems = entire.Rows.SelectMany(row => row.Record.TrackIds)
                .Select(id => fixture.Mappings[id]).ToArray();
            Assert.All(selectedItems, item => Assert.Equal((fixture.Scope.LibraryId, fixture.Scope.LocalCatalogId, NativeEntityKind.Item),
                (item.LibraryId, item.LocalCatalogId, item.EntityKind)));
            return new(new(fixture.ExpectedOwner, Kind(native.Kind), wire.Terms), [.. mapped.Select(row => (int)row.NativeKey)],
                fixture.ExpectedOwner, [.. selectedItems.Select(row => (int)row.NativeKey)]);
        }

        private static EntityKind Kind(NativeEntityKind kind) => kind == NativeEntityKind.Item ? EntityKind.Item : EntityKind.Album;
    }
}
