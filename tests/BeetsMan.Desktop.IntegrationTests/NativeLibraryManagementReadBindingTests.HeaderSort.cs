using System.Security.Cryptography;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using static BeetsMan.Testing.NativeLibraryManagementReadAssertions;
using static BeetsMan.Testing.NativeQueryHeaderSortAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeLibraryManagementReadBindingTests
{
    /// <summary>Exercises the shared Toolkit header command against stock beets and real locally saved stars.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query and FR-MUSICGRID-001#ac-continuous-scroll preserve sorted native scope beyond the initial viewport.</remarks>
    [Fact]
    [Trait("Category", "NativeDesktop")]
    public async Task NativeHeaderSortKeepsStockCriteriaAndLocalRatingsDuringRefresh()
    {
        using var fixture = new StockFixture();
        await fixture.SeedAsync(enableRefresh: true);
        var trackIds = fixture.Mappings.Values.Where(key => key.EntityKind == NativeEntityKind.Item)
            .ToDictionary(key => key.NativeKey, key => key.StableEntityId);
        foreach (var (id, rating) in new (int Key, int Rating)[] { (101, 1), (102, 3), (401, 5), (301, 4) })
        {
            var track = trackIds[id];
            var before = Accepted(await fixture.Routes.QueryAsync(new GetTrackRating(track), fixture.Context, fixture.Token));
            var command = new SetTrackRating(track, before.TrackRevision, rating);
            var written = Accepted(await fixture.Routes.SendAsync(command, new(fixture.Context, Guid.NewGuid()), fixture.Token));
            Assert.Equal(rating, written.Rating);
            var readback = Accepted(await fixture.Routes.QueryAsync(new GetTrackRating(track), fixture.Context, fixture.Token));
            Assert.Equal(written, readback);
        }

        var raw = new[] { "artist:Cedar", "title+" };
        var stock = await fixture.StockIdsAsync(albums: false, raw);
        Assert.Equal(new[] { 101, 102, 401 }, stock);
        var input = new Query(fixture.ExpectedOwner, EntityKind.Item, raw);
        var wanted = new Case(new(input, stock, stock), new(CatalogSortKey.Rating, Descending: true), [401, 102, 101], 2);
        using var adapter = new NativeHeaderSortPort(fixture);
        await BeetsMan.Testing.NativeQueryHeaderSortAssertions.VerifyAsync(wanted, adapter);
    }

    /// <summary>Observes an independently changed catalog title through the production native refresh command.</summary>
    /// <remarks>2026-12-24: FR-NATIVELIBRARY-001#ac-native-update-write and TEST-NATIVELIBRARY-001 preserve original media and exact scope while invalidating a stale result.</remarks>
    [Fact]
    [Trait("Category", "NativeDesktop")]
    public async Task ExternalStockCatalogEditIsVisibleAfterNativeRefresh()
    {
        using var fixture = new StockFixture();
        await fixture.SeedAsync(enableRefresh: true);
        var media = Path.Combine(fixture.Locations.MusicRoot, "Cedar", "Arrival.flac");
        var mediaBefore = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(media, fixture.Token)));
        var terms = new[] { "artist:Cedar", "title+" };
        using var adapter = new NativeHeaderSortPort(fixture);
        var before = await adapter.OpenAsync(new(fixture.ExpectedOwner, EntityKind.Item, terms), 2);
        Assert.Equal(new[] { 101, 102, 401 }, before.Query.Results);
        Assert.Equal("Arrival", adapter.ReadSelectedTitle(101));

        const string editedTitle = "Zulu Arrival";
        var stock = await fixture.EditStockTitleAsync(101, editedTitle, terms);
        Assert.Equal(new[] { 102, 401, 101 }, stock);
        var after = await adapter.ReopenAsync();
        var mediaAfter = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(media, fixture.Token)));
        VerifyExternalEdit(new(before, after, stock, adapter.ReadSelectedTitle(101), mediaBefore, mediaAfter), editedTitle);
    }

    /// <summary>Reads actual worker arguments, result ranges and complete shared selection after each Toolkit action.</summary>
    /// <remarks>2026-12-13: TEST-NATIVELIBRARY-001#ac-mock-then-bind attaches the exact native header sort assertions to the configured production owners.</remarks>
    private sealed class NativeHeaderSortPort : IAdapter, IDisposable
    {
        private readonly StockFixture fixture;
        private readonly LibraryViewModel library;
        private readonly NativeLibraryViewModel native;

        internal NativeHeaderSortPort(StockFixture fixture)
        {
            this.fixture = fixture;
            var services = new PresentationServices(fixture.Routes, new InlineQueryScheduler(), fixture.Context.OriginInstanceId);
            var owner = Guid.NewGuid();
            library = new(services, owner, new PlaybackPresentation(Guid.NewGuid()));
            library.Activate(owner);
            native = new(services, owner, library);
            native.SelectCatalog(fixture.Scope, null);
        }

        public Task<Result> OpenAsync(Query query, int firstCount) => ObserveAsync(() => native.OpenQueryCommand.ExecuteAsync(
            new OpenNativeMusicGrid(Guid.NewGuid(), new(query.Owner.Library, query.Owner.Catalog, query.Owner.Revision),
                NativeEntityKind.Item, [.. query.Terms], firstCount)));

        public Task<Result> SortAsync(CatalogSort sort) => ObserveAsync(() => library.SortMusicGridCommand.ExecuteAsync(sort));

        public Task<Result> ReopenAsync() => ObserveAsync(() => native.RefreshCatalogCommand.ExecuteAsync(null));

        private async Task<Result> ObserveAsync(Func<Task> perform)
        {
            var previous = library.MusicResult;
            var calls = fixture.Calls.Count;
            await perform().ConfigureAwait(false);
            var current = Assert.IsType<MusicGridResult>(library.MusicResult);
            Assert.True(library.HasActionableMusicResult);
            var last = Assert.Single(fixture.Calls.Skip(calls), call => call.Request.Operation == NativeWorkerOperation.Query);
            Assert.Equal(fixture.Locations, last.Request.Locations);
            var nativeInput = Assert.IsType<NativeCatalogQuery>(last.Request.Query);
            var display = Assert.IsType<NativeMusicGridCriteria>(current.NativeQuery);
            Assert.True(nativeInput.Terms.SequenceEqual(display.Terms, StringComparer.Ordinal));
            var tail = Accepted(await fixture.Routes.QueryAsync(new ReadMusicGridRange(current.SurfaceId, current.ResultId,
                current.Initial.Rows.Length, current.Count - current.Initial.Rows.Length), fixture.Context, fixture.Token).ConfigureAwait(false));
            Assert.Equal(current.ResultId, tail.ResultId);
            Assert.Equal(current.Initial.Rows.Length, tail.Start);

            await library.SelectMusicGridCommand.ExecuteAsync(new MusicGridSelectionInput(current.ResultId, [], []) { EntireResult = true })
                .ConfigureAwait(false);
            var selected = Assert.IsType<MusicGridSelection>(library.MusicSelection);
            Assert.Equal(current.ResultId, selected.ResultId);
            if (previous is not null)
            {
                var stale = await fixture.Routes.QueryAsync(new ReadMusicGridRange(previous.SurfaceId, previous.ResultId, 0, 1),
                    fixture.Context, fixture.Token).ConfigureAwait(false);
                Assert.Equal("stale-music-grid-result", Assert.IsType<Outcome<MusicGridRange>.Conflict>(stale).Code);
            }

            var first = ObserveIds(current.Initial.Rows);
            var rest = ObserveIds(tail.Rows);
            Assert.Equal(NativeEntityKind.Item, nativeInput.Kind);
            var query = new Query(fixture.ExpectedOwner, EntityKind.Item, nativeInput.Terms);
            return new(current.ResultId, new(query, [.. first, .. rest], fixture.ExpectedOwner, ObserveIds(selected.Rows)), display.DisplaySort, first, rest);
        }

        /// <summary>Reads the selected catalog title from the production range and identity mapping.</summary>
        internal string ReadSelectedTitle(int nativeItem)
        {
            var selection = Assert.IsType<MusicGridSelection>(library.MusicSelection);
            return Assert.Single(selection.Rows, row => fixture.Mappings[row.Key.CatalogId].NativeKey == nativeItem).Record.Title;
        }

        private int[] ObserveIds(IEnumerable<MusicGridRow> rows) => [.. rows.Select(row => checked((int)fixture.Mappings[row.Key.CatalogId].NativeKey))];

        public void Dispose()
        {
            native.Dispose();
            library.Dispose();
        }
    }

    private sealed class InlineQueryScheduler : IUiScheduler
    {
        public Task PostAsync(Action apply, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            apply();
            return Task.CompletedTask;
        }
    }
}
