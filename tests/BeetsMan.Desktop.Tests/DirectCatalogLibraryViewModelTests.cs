using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Presentation;
using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Proves the ordinary Library commands use the selected catalog boundary.</summary>
/// <remarks>2026-11-30: Bind TEST-PEERSYNC-001 for FR-PEERSYNC-001#ac-committed-records and FR-DISPATCH-001#ac-update.</remarks>
public sealed class DirectCatalogLibraryViewModelTests
{
    [Fact]
    public async Task CatalogSelectionFencesRequestsAndResults()
    {
        var token = TestContext.Current.CancellationToken;
        var app = new CatalogFixture(Guid.NewGuid());
        using var model = new LibraryViewModel(new(app, new InlineScheduler()), Guid.NewGuid(), new(Guid.NewGuid()));
        var input = new CatalogBrowseInput(CatalogCategory.Tracks, new(), new(CatalogSortKey.Title));
        await model.BrowseCommand.ExecuteAsync(input);
        Assert.Equal("Private copy", Assert.Single(model.Page!.Rows).Title);
        model.SelectedIds = [app.Track];

        app.DelayNext = true;
        var pendingPrimary = model.BrowseCommand.ExecuteAsync(input);
        var shared = new DirectPeerCatalogTarget(Guid.NewGuid(), Guid.NewGuid());
        await model.ChangeCatalogAsync(shared, token);
        var cleared = model.SelectedIds.IsEmpty;
        app.ReleaseOldPage(input);
        await pendingPrimary;
        var sharedTitle = Assert.Single(model.Page!.Rows).Title;

        await model.ChangeCatalogAsync(null, token);
        var primaryTitle = Assert.Single(model.Page!.Rows).Title;
        Assert.Equal(4, app.TrackScopes.Count);
        DirectCatalogLibraryAssertions.Verify(shared, new(app.TrackScopes[0], app.TrackScopes[2], app.TrackScopes[3], sharedTitle, primaryTitle, cleared));
    }

    private sealed class InlineScheduler : IUiScheduler
    {
        public Task PostAsync(Action action, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            action();
            return Task.CompletedTask;
        }
    }

    private sealed class CatalogFixture(Guid track) : IRequestDispatcher
    {
        private readonly TaskCompletionSource<Outcome<CatalogPage>> old = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Guid Track { get; } = track;
        internal List<DirectPeerCatalogTarget?> TrackScopes { get; } = [];
        internal bool DelayNext { get; set; }

        internal void ReleaseOldPage(CatalogBrowseInput input) => old.SetResult(new Outcome<CatalogPage>.Success(
            new(input.Category, input.Filter, input.Sort, 99, [new(Track, "Old private response", [Track])])));

        public async Task<Outcome<TResult>> QueryAsync<TResult>(IQuery<TResult> request, RequestContext context, CancellationToken token)
        {
            var browse = Assert.IsType<BrowseCatalog>(request);
            if (browse.Category == CatalogCategory.Tracks)
            {
                TrackScopes.Add(context.DirectCatalog);
                if (DelayNext)
                {
                    DelayNext = false;
                    // The old producer sends its result even after the visible catalog changes.
                    return (Outcome<TResult>)(object)await old.Task.ConfigureAwait(false);
                }
            }
            var title = context.DirectCatalog is null ? "Private copy" : "Shared copy";
            var page = new CatalogPage(browse.Category, browse.Filter, browse.Sort, 1, browse.Category == CatalogCategory.Tracks
                ? [new(Track, title, [Track])] : []);
            return (Outcome<TResult>)(object)new Outcome<CatalogPage>.Success(page);
        }

        public Task<Outcome<TResult>> SendAsync<TResult>(ICommand<TResult> request, CommandContext context, CancellationToken token) =>
            throw new InvalidOperationException($"Unexpected write {request.GetType().Name}.");
    }
}
