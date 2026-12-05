using System.Collections.Immutable;
using System.Threading.Channels;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Microsoft.Extensions.Logging;
using Xunit;
using static BeetsMan.Desktop.Tests.DesktopNavigationContractMockTests;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Binds the pinned navigation cases to the Toolkit command and its actual scoped projection.</summary>
/// <remarks>2026-12-04: Give TEST-DESKTOPNAV-001 controlled dependency completions and an observable UI dispatcher.</remarks>
[Trait("Category", "Integration")]
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class DesktopNavigationBindingTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RapidNavigationKeepsLatestResult(bool oldRequestFails)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            using var binding = new NavigationBinding();
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(binding.Window, async (client, headers, deadline) =>
            {
                binding.Click = async id =>
                {
                    var tree = await client.GetSnapshotAsync(new(), headers, deadline, token);
                    var target = Assert.Single(tree.Nodes, node => node.AutomationId == id && node.IsVisible && node.IsEnabled);
                    var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = target.Id }, headers, deadline, token);
                    Assert.True(result.Succeeded, result.Message);
                };
                await Task.Run(() => VerifyLatestResult(binding, oldRequestFails), token);
            }, token);
            return true;
        }, token);
    }

    private sealed class NavigationBinding : INavigationObservation, IDisposable
    {
        private readonly ControlledCatalog catalog = new();
        private readonly ControlledScheduler scheduler = new();
        private readonly NavigationLog log = new();
        private readonly LibraryViewModel view;
        private readonly PlaylistDraftViewModel draft;
        private readonly Dictionary<Guid, PendingRead> requests = [];
        private readonly Queue<ScheduledRead> delivered = [];

        internal NavigationBinding()
        {
            var dispatcher = new RequestDispatcher.Builder().RegisterQuery<OpenMusicGrid, MusicGridResult>(catalog).Build();
            var services = new PresentationServices(dispatcher, scheduler, logger: log);
            var playback = new PlaybackPresentation(Guid.NewGuid());
            view = new(services, Guid.NewGuid(), playback);
            draft = new(services, Guid.NewGuid(), playback);
            Window = new Window { Width = 1180, Height = 670, Content = new LibraryView(view, draft) };
            view.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName is nameof(LibraryViewModel.Page) or nameof(LibraryViewModel.Failure))
                    Assert.True(Dispatcher.UIThread.CheckAccess());
            };
        }

        internal Window Window { get; }
        internal Func<string, Task> Click { get; set; } = null!;
        public IReadOnlyList<Diagnostic> ObservedDiagnostics => log.Diagnostics;

        public Task<Request> NavigateAsync(Destination destination) => StartAsync($"Library.{destination}", destination);

        public Task<Request> RetryAsync() => StartAsync("Library.RetryCatalog", null);

        private async Task<Request> StartAsync(string id, Destination? destination)
        {
            await Click(id);
            var pending = await catalog.Calls.Reader.ReadAsync(TestContext.Current.CancellationToken);
            var operation = Task.CompletedTask;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                operation = destination switch
                {
                    Destination.Tracks => view.NavigateLibraryTracksCommand.ExecutionTask ?? Task.CompletedTask,
                    Destination.Albums => view.OpenMusicGridCommand.ExecutionTask ?? Task.CompletedTask,
                    _ => Task.CompletedTask
                };
            });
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
                await scheduler.ApplyOnDispatcherAsync(scheduled.Callback.Apply);
                scheduled.Callback.Completed.SetResult();
                await scheduled.Read.Operation.WaitAsync(TestContext.Current.CancellationToken);
            }
        }

        public Projection Observe() => Dispatcher.UIThread.Invoke(() =>
        {
            Window.UpdateLayout();
            var grid = Find<DataGrid>("Library.Details");
            var status = Find<TextBlock>("Library.Status");
            var retry = Find<Button>("Library.RetryCatalog");
            var code = view.Failure?.Code;
            Assert.Equal(code is not null, retry.IsEffectivelyVisible && retry.IsEffectivelyEnabled);
            if (code is not null)
            {
                Assert.True(status.IsEffectivelyVisible);
                Assert.Equal(code, status.Text);
            }
            var selected = view.RequestedMusicView?.Category == CatalogCategory.Albums ? Destination.Albums : Destination.Tracks;
            var selectedTab = Find<Button>($"Library.{selected}");
            Assert.True(selectedTab.IsEffectivelyVisible);
            var rows = grid.ItemsSource?.Cast<LibraryView.LibraryDetail>().Where(row => row.IsLoaded).Select(row => row.Catalog.Title).ToArray() ?? [];
            return new Projection(selected, rows, code is null ? null : new(status.Text!));
        });

        private T Find<T>(string id) where T : Control => Assert.Single(Window.GetVisualDescendants().OfType<T>(),
            control => AutomationProperties.GetAutomationId(control) == id);

        public void Dispose()
        {
            draft.Dispose();
            view.Dispose();
        }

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
        private readonly AvaloniaUiScheduler production = new();
        internal Channel<ScheduledCallback> Callbacks { get; } = Channel.CreateUnbounded<ScheduledCallback>();

        internal Task ApplyOnDispatcherAsync(Action apply) => production.PostAsync(() =>
        {
            Assert.True(Dispatcher.UIThread.CheckAccess());
            apply();
        }, CancellationToken.None);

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
