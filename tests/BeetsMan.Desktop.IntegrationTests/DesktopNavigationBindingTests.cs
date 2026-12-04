using System.Collections.Immutable;
using System.Threading.Channels;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Presentation;
using Microsoft.Extensions.Logging;
using Xunit;
using static BeetsMan.Desktop.Tests.DesktopNavigationContractMockTests;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Binds the pinned navigation cases to the Toolkit command and its actual scoped projection.</summary>
/// <remarks>2026-12-04: Give TEST-DESKTOPNAV-001 controlled dependency completions and an observable UI dispatcher.</remarks>
[Trait("Category", "Integration")]
public sealed class DesktopNavigationBindingTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RapidNavigationKeepsLatestResult(bool oldRequestFails)
    {
        using var binding = new NavigationBinding();
        await VerifyLatestResult(binding, oldRequestFails);
    }

    private sealed class NavigationBinding : INavigationObservation, IDisposable
    {
        private readonly ControlledCatalog catalog = new();
        private readonly ControlledScheduler scheduler = new();
        private readonly NavigationLog log = new();
        private readonly LibraryViewModel view;
        private readonly Dictionary<Guid, PendingRead> requests = [];
        private readonly Queue<ScheduledRead> delivered = [];

        internal NavigationBinding()
        {
            var dispatcher = new RequestDispatcher.Builder().RegisterQuery<OpenMusicGrid, MusicGridResult>(catalog).Build();
            var services = new PresentationServices(dispatcher, scheduler, logger: log);
            view = new(services, Guid.NewGuid(), new PlaybackPresentation(Guid.NewGuid()));
        }

        public IReadOnlyList<Diagnostic> ObservedDiagnostics => log.Diagnostics;

        public Task<Request> NavigateAsync(Destination destination) => StartAsync(() => view.OpenMusicGridCommand.ExecuteAsync(
            new(destination == Destination.Albums ? CatalogCategory.Albums : CatalogCategory.Tracks, new(), new(CatalogSortKey.Title))));

        public Task<Request> RetryAsync() => StartAsync(() => Assert.IsType<Func<CancellationToken, Task>>(view.Failure?.Retry)(
            TestContext.Current.CancellationToken));

        private async Task<Request> StartAsync(Func<Task> start)
        {
            var operation = start();
            var pending = await catalog.Calls.Reader.ReadAsync(TestContext.Current.CancellationToken);
            requests.Add(pending.Request.Id, pending with { Operation = operation });
            return pending.Request;
        }

        public async Task DeliverAsync(Request request, RouteRead read)
        {
            var pending = requests[request.Id];
            pending.Result.SetResult(read switch
            {
                RouteFailure failed => new Outcome<MusicGridResult>.DependencyFailure(failed.Code, Retryable: true),
                RouteRows rows => CreateRows(pending.Query, rows.Values),
                _ => throw new InvalidOperationException()
            });
            delivered.Enqueue(new(pending, await scheduler.Callbacks.Reader.ReadAsync(TestContext.Current.CancellationToken)));
        }

        public async Task DrainDispatcherAsync()
        {
            while (delivered.TryDequeue(out var scheduled))
            {
                scheduled.Callback.Apply();
                scheduled.Callback.Completed.SetResult();
                await scheduled.Read.Operation.WaitAsync(TestContext.Current.CancellationToken);
            }
        }

        public Projection Observe() => new(view.RequestedMusicView?.Category == CatalogCategory.Albums ? Destination.Albums : Destination.Tracks,
            view.Page is { } page ? [.. page.Rows.Select(row => row.Title)] : [],
            view.Failure is { Code: { } code } ? new RouteFailure(code) : null);

        public void Dispose() => view.Dispose();

        private static Outcome<MusicGridResult> CreateRows(OpenMusicGrid query, string[] titles)
        {
            var id = Guid.NewGuid();
            var rows = titles.Select(title =>
            {
                var track = Guid.NewGuid();
                return new MusicGridRow(new(track), new CatalogRow(track, title, [track]));
            }).ToImmutableArray();
            return new Outcome<MusicGridResult>.Success(new(id, query.SurfaceId, query.Category, query.Filter,
                query.Sort, 1, rows.Length, [], new(id, 0, rows), IsOffline: false));
        }
    }

    private sealed class ControlledCatalog : IQueryHandler<OpenMusicGrid, MusicGridResult>
    {
        internal Channel<PendingRead> Calls { get; } = Channel.CreateUnbounded<PendingRead>();

        public Task<Outcome<MusicGridResult>> HandleAsync(OpenMusicGrid query, RequestContext context, CancellationToken cancellationToken)
        {
            var request = new Request(context.CorrelationId, query.Category == CatalogCategory.Albums ? Destination.Albums : Destination.Tracks,
                cancellationToken);
            var pending = new PendingRead(request, query, new(TaskCreationOptions.RunContinuationsAsynchronously), Task.CompletedTask);
            Assert.True(Calls.Writer.TryWrite(pending));
            return pending.Result.Task;
        }
    }

    private sealed class ControlledScheduler : IUiScheduler
    {
        internal Channel<ScheduledCallback> Callbacks { get; } = Channel.CreateUnbounded<ScheduledCallback>();

        public Task PostAsync(Action apply, CancellationToken cancellationToken)
        {
            var callback = new ScheduledCallback(apply, new(TaskCreationOptions.RunContinuationsAsynchronously));
            Assert.True(Callbacks.Writer.TryWrite(callback));
            return callback.Completed.Task;
        }
    }

    private sealed class NavigationLog : ILogger
    {
        internal List<Diagnostic> Diagnostics { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (state is not IEnumerable<KeyValuePair<string, object?>> fields)
                return;
            var values = fields.ToDictionary();
            if (values.GetValueOrDefault("Destination") is string destination && Enum.TryParse<Destination>(destination, out var route) &&
                values.GetValueOrDefault("FailureCode") is string failure)
                Diagnostics.Add(new(route, failure));
        }
    }

    private sealed record PendingRead(Request Request, OpenMusicGrid Query, TaskCompletionSource<Outcome<MusicGridResult>> Result, Task Operation);
    private sealed record ScheduledCallback(Action Apply, TaskCompletionSource Completed);
    private sealed record ScheduledRead(PendingRead Read, ScheduledCallback Callback);
}
