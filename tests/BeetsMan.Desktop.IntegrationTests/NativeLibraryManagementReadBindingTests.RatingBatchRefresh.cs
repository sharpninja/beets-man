using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using static BeetsMan.Testing.NativeRatingBatchRefreshAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeLibraryManagementReadBindingTests
{
    /// <summary>Observes the real local approval, committed rating and refreshed native results.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query and FR-LIBRARY-003#ac-rating-batch retain the entire original scope after either resolution.</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "NativeDesktop")]
    public async Task NativeRatingBatchResolutionRetainsFilteredHeaderOrder(bool commit)
    {
        using var fixture = new StockFixture();
        await fixture.SeedAsync(enableRefresh: true);
        var ids = fixture.Mappings.Values.ToDictionary(row => (row.EntityKind, row.NativeKey), row => row.StableEntityId);
        async Task<TrackRatingState> ReadRatingAsync(Guid id) => Accepted(await fixture.Routes.QueryAsync(
            new GetTrackRating(id), fixture.Context, fixture.Token).ConfigureAwait(false));
        foreach (var (key, rating) in new (long Id, int Rating)[] { (101, 1), (102, 3), (301, 5), (401, 4) })
        {
            var id = ids[(NativeEntityKind.Item, key)];
            var before = await ReadRatingAsync(id);
            Assert.Equal(rating, Accepted(await fixture.Routes.SendAsync(new SetTrackRating(id, before.TrackRevision, rating),
                new(fixture.Context, Guid.NewGuid()), fixture.Token)).Rating);
        }
        var terms = new[] { "artist:Cedar", "title+" };
        Assert.Equal(new[] { 101, 102, 401 }, await fixture.StockIdsAsync(false, terms));
        var expected = new Input(commit, terms, new(CatalogSortKey.Rating, Descending: true), [401, 102, 101],
            commit ? [101, 401, 102] : [401, 102, 101], commit ? 5 : 1);
        await BeetsMan.Testing.NativeRatingBatchRefreshAssertions.VerifyAsync(expected,
            new ProductionRatingBatchPort(fixture, ids[(NativeEntityKind.Item, 101)]));
    }

    /// <summary>Binds the same oracle to the Toolkit batch owner, actual stock worker requests and local scope.</summary>
    /// <remarks>2026-12-13: TEST-NATIVELIBRARY-001#ac-mock-then-bind observes an independently accepted successor rather than the intermediate retained view.</remarks>
    private sealed class ProductionRatingBatchPort(StockFixture fixture, Guid track) : IAdapter
    {
        public async Task<Result> ResolveAsync(Input input)
        {
            var services = new PresentationServices(fixture.Routes, new InlineQueryScheduler(), fixture.Context.OriginInstanceId);
            var owner = Guid.NewGuid();
            using var library = new LibraryViewModel(services, owner, new PlaybackPresentation(Guid.NewGuid()));
            using var native = new NativeLibraryViewModel(services, owner, library);
            using var batch = new LibraryBatchViewModel(services, owner, fixture.Scope.LibraryId);
            library.Activate(owner);
            native.SelectCatalog(fixture.Scope, null);
            services.BatchModeChanged += library.ReceiveRatingBatchMode;
            services.BatchStageAccepted += batch.ReceiveStage;
            batch.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName is nameof(LibraryBatchViewModel.LastCommit) && batch.LastCommit is { } receipt)
                    library.ReceiveRatingBatchCommit(receipt, batch.Review);
            };
            await native.OpenQueryCommand.ExecuteAsync(new OpenNativeMusicGrid(Guid.NewGuid(), fixture.Scope, NativeEntityKind.Item,
                [.. input.NativeTerms!], InitialCount: 2)).ConfigureAwait(false);
            await library.SortMusicGridCommand.ExecuteAsync(input.Sort).ConfigureAwait(false);
            var previous = Assert.IsType<MusicGridResult>(library.MusicResult);
            var initial = await ObserveSelectionAsync(previous).ConfigureAwait(false);
            await library.ShowMusicGridRangeCommand.ExecuteAsync(new MusicGridViewportInput(previous.ResultId, 2, 1)).ConfigureAwait(false);
            await batch.LoadCommand.ExecuteAsync(null).ConfigureAwait(false);
            await batch.SetModeCommand.ExecuteAsync(true).ConfigureAwait(false);
            var before = Accepted(await fixture.Routes.QueryAsync(new GetTrackRating(track), fixture.Context, fixture.Token).ConfigureAwait(false));
            await library.SetRatingCommand.ExecuteAsync(new SetTrackRating(track, before.TrackRevision, 5)).ConfigureAwait(false);
            var staged = Accepted(await fixture.Routes.QueryAsync(new GetTrackRating(track), fixture.Context, fixture.Token).ConfigureAwait(false));
            Assert.NotNull(staged.Stage);
            Assert.Equal(1, batch.Mode?.ChangeCount);
            await batch.OpenReviewCommand.ExecuteAsync(null).ConfigureAwait(false);
            var edit = Assert.IsType<LibraryBatchChange.TrackRating>(Assert.Single(batch.Review!.Entries).Change);
            Assert.Equal(track, edit.TrackId);
            Assert.Equal(staged.Rating, edit.Rating);
            var settled = new TaskCompletionSource<MusicGridResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            library.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName is nameof(LibraryViewModel.Page) &&
                    library is { HasActionableMusicResult: true, MusicResult: { } current } && current.ResultId != previous.ResultId)
                    settled.TrySetResult(current);
            };
            var first = fixture.Calls.Count;
            await (input.Commit ? batch.CommitCommand.ExecuteAsync(false) : batch.RevertCommand.ExecuteAsync(false)).ConfigureAwait(false);
            Assert.Null(batch.Failure);
            Assert.Equal(input.Commit, batch.LastCommit is not null);
            var after = await settled.Task.WaitAsync(TimeSpan.FromSeconds(20), fixture.Token).ConfigureAwait(false);
            var nativeReads = fixture.Calls.Skip(first).Where(call => call.Request.Operation == NativeWorkerOperation.Query).ToArray();
            var request = nativeReads.SingleOrDefault().Request;
            var terms = request?.Query?.Terms;
            var display = after.NativeQuery;
            if (terms is not null)
                Assert.True(terms.SequenceEqual(display?.Terms ?? [], StringComparer.Ordinal));
            var final = Accepted(await fixture.Routes.QueryAsync(new GetTrackRating(track), fixture.Context, fixture.Token).ConfigureAwait(false));
            Assert.Null(final.Stage);
            var order = await ObserveSelectionAsync(after).ConfigureAwait(false);
            return new(previous.ResultId, after.ResultId, terms, display?.DisplaySort ?? after.Sort, initial, order, nativeReads.Length,
                request?.Locations == fixture.Locations && request?.Query?.Kind == NativeEntityKind.Item, staged.Rating!.Value,
                final.Rating!.Value, batch.Mode is { ChangeCount: 0 });
        }

        private async Task<int[]> ObserveSelectionAsync(MusicGridResult result)
        {
            var selection = Accepted(await fixture.Routes.QueryAsync(new ResolveMusicGridSelection(result.SurfaceId, result.ResultId, [], [])
                { EntireResult = true }, fixture.Context, fixture.Token).ConfigureAwait(false));
            return [.. selection.Rows.Select(row => checked((int)fixture.Mappings[row.Key.CatalogId].NativeKey))];
        }
    }
}
