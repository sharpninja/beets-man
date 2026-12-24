using System.Collections.Immutable;
using System.Threading.Channels;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Host.Contracts.V1;
using Microsoft.Extensions.Logging;
using Xunit;
using static BeetsMan.Desktop.Tests.RetainedMusicDatasetAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Binds the retained dataset oracle to the real Toolkit Library commands and query projections.</summary>
/// <remarks>2026-12-15: TEST-MUSICGRID-001 and TEST-DESKTOPNAV-001 prove exact retained rows and scoped recovery for ordinary and native requests.</remarks>
public sealed class RetainedMusicDatasetViewModelTests
{
    [Theory]
    [InlineData("artist")]
    [InlineData("album")]
    [InlineData("text")]
    [InlineData("native terms")]
    [InlineData("native order")]
    [InlineData("native owner")]
    [InlineData("native versus browse")]
    public async Task RetainedResultsDoNotBorrowRowsFromAnotherGridDataset(string scenario)
    {
        var token = TestContext.Current.CancellationToken;
        var catalog = new ControlledCatalog();
        var log = new NavigationFailures();
        using var library = new LibraryViewModel(new(catalog, new InlineScheduler(), logger: log), Guid.NewGuid(), new(Guid.NewGuid()));
        var paths = Cases(scenario);

        var firstRequest = Open(paths.First);
        var first = await catalog.NextAsync(token);
        first.Accept(0);
        await firstRequest.WaitAsync(token);
        var acceptedFirst = Observe();

        var secondRequest = Open(paths.Second);
        var second = await catalog.NextAsync(token);
        var pendingUnseen = Observe();
        second.Fail();
        await secondRequest.WaitAsync(token);
        var failedUnseen = Observe();

        var secondRetry = Assert.IsType<Func<CancellationToken, Task>>(library.Failure?.Retry)(token);
        var repeatedSecond = await catalog.NextAsync(token);
        var exactSecond = SameRequest(second.Query, repeatedSecond.Query) && second.Context.CorrelationId != repeatedSecond.Context.CorrelationId;
        repeatedSecond.Accept(1);
        await secondRetry.WaitAsync(token);
        var acceptedSecond = Observe();
        var secondResult = Result(1).Result;
        await library.ShowMusicGridRangeCommand.ExecuteAsync(new MusicGridViewportInput(secondResult, 0, 1)).WaitAsync(token);
        Assert.Equal(secondResult, catalog.LastRange?.ResultId);

        var obsoleteRequest = Open(paths.First);
        var obsolete = await catalog.NextAsync(token);
        var revisitingPrior = Observe();
        var latestSort = new CatalogSort(CatalogSortKey.Artist, Descending: true);
        var sortedRequest = Open(paths.Second, latestSort);
        var sorted = await catalog.NextAsync(token);
        Assert.True(obsolete.Token.IsCancellationRequested);
        var returning = Observe();
        obsolete.Accept(0);
        await obsoleteRequest.WaitAsync(token);
        var afterLate = Observe();
        sorted.Fail();
        await sortedRequest.WaitAsync(token);
        var failedReturning = Observe();

        var retry = Assert.IsType<Func<CancellationToken, Task>>(library.Failure?.Retry)(token);
        var repeated = await catalog.NextAsync(token);
        var exactFirst = SameRequest(sorted.Query, repeated.Query) && sorted.Context.CorrelationId != repeated.Context.CorrelationId;
        repeated.Accept(2);
        await retry.WaitAsync(token);

        Verify(paths, new(acceptedFirst, pendingUnseen, failedUnseen, acceptedSecond, revisitingPrior, returning, afterLate, failedReturning,
            exactFirst && exactSecond, Observe(), [.. log.Destinations]));

        Task Open(Dataset route, CatalogSort? displaySort = null)
        {
            if (route.Owner is { } owner)
                return library.NavigateNativeMusicGridAsync(new(Guid.NewGuid(), owner, NativeEntityKind.Item, route.Terms.ToArray().ToImmutableArray())
                    { DisplaySort = displaySort }, token);
            if (displaySort is null && route.Filter.ArtistId is { } artist)
                return library.OpenMusicArtistCommand.ExecuteAsync(artist);
            if (displaySort is null && route.Filter.AlbumId is { } album)
                return library.OpenMusicAlbumCommand.ExecuteAsync(album);
            return library.OpenMusicGridCommand.ExecuteAsync(new MusicGridBrowseInput(route.Category, route.Filter,
                displaySort ?? new(CatalogSortKey.TrackNumber)));
        }

        Projection Observe() => new(library.MusicResult?.ResultId, library.Page?.Rows.SingleOrDefault()?.Title,
            library.HasActionableMusicResult, library.CurrentNativeSelection(entire: true) is not null, library.Failure?.Code);
    }

    private static bool SameRequest(IQuery<MusicGridResult> expected, IQuery<MusicGridResult> actual) => (expected, actual) switch
    {
        (OpenNativeMusicGrid a, OpenNativeMusicGrid b) =>
            a.ExpectedOwner == b.ExpectedOwner && a.Kind == b.Kind && a.SurfaceId == b.SurfaceId && a.InitialCount == b.InitialCount &&
            a.DisplaySort == b.DisplaySort && a.Terms.SequenceEqual(b.Terms, StringComparer.Ordinal),
        (OpenMusicGrid a, OpenMusicGrid b) => a == b,
        _ => false
    };

    private sealed class ControlledCatalog : IRequestDispatcher
    {
        private readonly Channel<GridCall> calls = Channel.CreateUnbounded<GridCall>();
        internal ReadMusicGridRange? LastRange { get; private set; }

        internal Task<GridCall> NextAsync(CancellationToken token) =>
            calls.Reader.ReadAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(10), token);

        public async Task<Outcome<TResult>> QueryAsync<TResult>(IQuery<TResult> query, RequestContext context, CancellationToken token)
        {
            if (query is ReadMusicGridRange requested)
            {
                LastRange = requested;
                var range = GridCall.MakeRange(Result(1));
                return (Outcome<TResult>)(object)new Outcome<MusicGridRange>.Success(range);
            }
            var call = new GridCall(Assert.IsAssignableFrom<IQuery<MusicGridResult>>(query), context, token);
            Assert.True(calls.Writer.TryWrite(call));
            return (Outcome<TResult>)(object)await call.Reply.Task;
        }

        public Task<Outcome<TResult>> SendAsync<TResult>(ICommand<TResult> command, CommandContext context, CancellationToken token) =>
            throw new InvalidOperationException($"Unexpected command {command.GetType().Name}.");
    }

    private sealed record GridCall(IQuery<MusicGridResult> Query, RequestContext Context, CancellationToken Token)
    {
        internal TaskCompletionSource<Outcome<MusicGridResult>> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Fail() => Reply.SetResult(new Outcome<MusicGridResult>.DependencyFailure(FailureCode, Retryable: true));

        internal void Accept(int order)
        {
            var (id, title) = Result(order);
            var range = MakeRange((id, title));
            var result = Query switch
            {
                OpenMusicGrid browse => new MusicGridResult(id, browse.SurfaceId, browse.Category, browse.Filter, browse.Sort,
                    1, 1, [], range, IsOffline: false),
                OpenNativeMusicGrid native => new MusicGridResult(id, native.SurfaceId, CatalogCategory.Tracks, new(),
                    native.DisplaySort ?? new(CatalogSortKey.Title), 1, 1, [], range, IsOffline: false)
                {
                    NativeQuery = new(native.Kind, native.Terms) { DisplaySort = native.DisplaySort }
                },
                _ => throw new InvalidOperationException("Unexpected grid query.")
            };
            Reply.SetResult(new Outcome<MusicGridResult>.Success(result));
        }

        internal static MusicGridRange MakeRange((Guid Id, string Title) value) =>
            new(value.Id, 0, [new(new(value.Id), new(value.Id, value.Title, [value.Id])) { Offset = 0 }]);
    }

    private sealed class NavigationFailures : ILogger
    {
        internal List<string> Destinations { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (state is IEnumerable<KeyValuePair<string, object?>> entries)
            {
                var values = entries.ToDictionary();
                if (values.GetValueOrDefault("FailureCode") is string code && string.Equals(code, FailureCode, StringComparison.Ordinal) &&
                    values.GetValueOrDefault("Destination") is string destination)
                    Destinations.Add(destination);
            }
        }
    }

    private sealed class InlineScheduler : IUiScheduler
    {
        public Task PostAsync(Action apply, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            apply();
            return Task.CompletedTask;
        }
    }
}
