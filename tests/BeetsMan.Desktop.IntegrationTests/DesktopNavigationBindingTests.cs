using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Threading.Channels;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using BeetsMan.Host.Contracts.V1;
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
    public Task RapidNavigationKeepsLatestResult(bool oldRequestFails) =>
        WithBindingAsync(oldRequestFails, false, binding => VerifyLatestResult(binding, oldRequestFails));

    /// <summary>Visits three views backed by Tracks and revisits Albums through a failed refresh.</summary>
    /// <remarks>2026-12-15: Bind TEST-DESKTOPNAV-001 and FR-DESKTOPNAV-001#ac-latest-navigation to the actual shared Toolkit commands.</remarks>
    [Fact]
    public Task GroupedNavigationRetainsItsOwnAcceptedResult() =>
        WithBindingAsync(false, true, VerifyGroupedDestinationRetention);

    /// <summary>Exercises native and ordinary routes on one mounted Library window.</summary>
    /// <remarks>2026-12-24: TEST-DESKTOPNAV-001 and FR-DESKTOPNAV-001#ac-latest-navigation reuse the accepted mock assertions through the production native query command and mounted Retry action.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task NativeNavigationFencesLateRepliesAndRetriesExactQuery(bool obsoleteFails) =>
        WithBindingAsync(obsoleteFails, false, binding => VerifyNativeNavigation(binding, obsoleteFails), nativeNavigation: true);

    private static async Task WithBindingAsync(bool oldRequestFails, bool useGroupingCommands, Func<INavigationObservation, Task> verify,
        bool nativeNavigation = false)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            using var binding = new NavigationBinding(oldRequestFails, useGroupingCommands, nativeNavigation);
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(binding.Window, async (client, headers, _) =>
            {
                binding.Click = async id =>
                {
                    var tree = await client.GetSnapshotAsync(new(), headers, DateTime.UtcNow.AddSeconds(8), token);
                    var target = Assert.Single(tree.Nodes, node => node.AutomationId == id && node.IsVisible && node.IsEnabled);
                    var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = target.Id }, headers, DateTime.UtcNow.AddSeconds(8), token);
                    Assert.True(result.Succeeded, result.Message);
                };
                await Task.Run(() => verify(binding), token);
            }, token);
            return true;
        }, token);
    }

    private sealed class NavigationBinding : INavigationObservation, IDisposable
    {
        private readonly ControlledCatalog catalog = new();
        private readonly ControlledScheduler scheduler = new();
        private readonly NavigationLog log;
        private readonly LibraryViewModel view;
        private readonly NativeLibraryViewModel native;
        private Destination? lastNativeRoute;
        private readonly PlaylistDraftViewModel draft;
        private readonly string evidenceVariant;
        private readonly bool useGroupingCommands;
        private readonly Dictionary<Guid, PendingRead> requests = [];
        private readonly Queue<ScheduledRead> delivered = [];
        private int observation;

        internal NavigationBinding(bool oldRequestFails, bool useGroupingCommands, bool nativeNavigation)
        {
            evidenceVariant = nativeNavigation ? $"native-obsolete-{(oldRequestFails ? "failure" : "success")}" :
                useGroupingCommands ? "grouped-destination" : oldRequestFails ? "obsolete-failure" : "obsolete-success";
            this.useGroupingCommands = useGroupingCommands;
            var dispatcher = new RequestDispatcher.Builder()
                .RegisterQuery<OpenMusicGrid, MusicGridResult>(catalog)
                .RegisterQuery<OpenNativeMusicGrid, MusicGridResult>(catalog)
                .Build();
            log = new(catalog.NativeRoutes);
            var services = new PresentationServices(dispatcher, scheduler, logger: log);
            var playback = new PlaybackPresentation(Guid.NewGuid());
            view = new(services, Guid.NewGuid(), playback);
            draft = new(services, Guid.NewGuid(), playback);
            native = new(services, view.Scope.OwnerId, view);
            var owner = NativeRouteFor(Destination.NativeCedar)!;
            native.SelectCatalog(new(owner.Library, owner.Catalog, owner.Revision), null);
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

        public Task<Request> NavigateAsync(Destination destination) => NativeRouteFor(destination) is { } route
            ? StartNativeAsync(route)
            : StartAsync($"Library.{destination}", destination);

        /// <summary>Starts the actual native command and observes the request sent to the controlled catalog boundary.</summary>
        /// <remarks>2026-12-24: TEST-DESKTOPNAV-001 reads the real owner, query terms, sort and cancellation token.</remarks>
        private async Task<Request> StartNativeAsync(NativeRoute route)
        {
            var query = new OpenNativeMusicGrid(Guid.NewGuid(), new(route.Library, route.Catalog, route.Revision), NativeEntityKind.Item, [route.Term])
            {
                DisplaySort = new(Enum.Parse<CatalogSortKey>(route.Sort), route.Descending)
            };
            var operation = Dispatcher.UIThread.Invoke(() => native.OpenQueryCommand.ExecuteAsync(query));
            var pending = await catalog.Calls.Reader.ReadAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
            lastNativeRoute = pending.Request.Destination;
            requests.Add(pending.Request.Id, pending with { Operation = operation });
            return pending.Request;
        }

        public Task<Request> RetryAsync() => StartAsync("Library.RetryCatalog", null);

        private async Task<Request> StartAsync(string id, Destination? destination)
        {
            var grouping = destination switch
            {
                Destination.Artists => CatalogGrouping.Artist,
                Destination.Albums => CatalogGrouping.Album,
                _ => CatalogGrouping.None
            };
            if (useGroupingCommands && grouping != CatalogGrouping.None)
                await Dispatcher.UIThread.InvokeAsync(() => view.NavigateLibraryGroupCommand.Execute(grouping));
            else
                await Click(id);
            var pending = await catalog.Calls.Reader.ReadAsync(TestContext.Current.CancellationToken);
            if (useGroupingCommands && destination is not null)
            {
                Assert.Equal(CatalogCategory.Tracks, pending.Query.Category);
                Assert.Equal(grouping, pending.Query.Sort.Grouping);
            }
            var operation = Task.CompletedTask;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                operation = grouping != CatalogGrouping.None && pending.Query.Sort.Grouping == grouping
                    ? view.NavigateLibraryGroupCommand.ExecutionTask ?? Task.CompletedTask
                    : destination switch
                {
                    Destination.Tracks => view.NavigateLibraryTracksCommand.ExecutionTask ?? Task.CompletedTask,
                    Destination.Albums => view.OpenMusicGridCommand.ExecutionTask ?? Task.CompletedTask,
                    _ => Task.CompletedTask
                };
            });
            lastNativeRoute = pending.Request.NativeInput is null ? null : pending.Request.Destination;
            requests.Add(pending.Request.Id, pending with { Operation = operation });
            return pending.Request;
        }

        public async Task DeliverAsync(Request request, RouteRead read)
        {
            var pending = requests[request.Id];
            if (read is RouteFailure { Code: "catalog-unavailable" })
            {
                var existing = Observe();
                Assert.Equal(Destination.Albums, existing.Selected);
                Assert.Equal(new[] { "Existing album" }, existing.Rows);
                Assert.Null(existing.Feedback);
            }
            pending.Result.SetResult(read switch
            {
                RouteFailure failed => new Outcome<MusicGridResult>.DependencyFailure(failed.Code, Retryable: true),
                RouteRows rows => CreateRows(pending, rows.Values),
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
            Assert.True(Window.IsVisible);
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
            var selectedTab = Assert.Single(Window.GetVisualDescendants().OfType<Button>(), button =>
                button.IsEffectivelyVisible && button.Classes.Contains("workspace-navigation-selected") &&
                AutomationProperties.GetAutomationId(button) is "Library.Artists" or "Library.Albums" or "Library.Tracks");
            var selected = AutomationProperties.GetAutomationId(selectedTab) switch
            {
                "Library.Artists" => Destination.Artists,
                "Library.Albums" => Destination.Albums,
                "Library.Tracks" => Destination.Tracks,
                var id => throw new InvalidOperationException($"Unexpected selected navigation item: {id}.")
            };
            Assert.True(selectedTab.BorderThickness.Left > 0);
            Assert.True(selectedTab.BorderBrush is ISolidColorBrush { Color.A: > 0 });
            Assert.True(grid.IsEffectivelyVisible);
            var rows = grid.GetVisualDescendants().OfType<DataGridRow>()
                .Where(row => row.IsEffectivelyVisible && row.DataContext is LibraryView.LibraryDetail { IsLoaded: true })
                .OrderBy(row => row.Index)
                .Select(row => Assert.Single(row.GetVisualDescendants().OfType<TextBlock>(), text =>
                    text.IsEffectivelyVisible && text.Text == ((LibraryView.LibraryDetail)row.DataContext!).Catalog.Title).Text!)
                .ToArray();
            RemoteControlIntegrationTests.CaptureEvidence(Window, $"slice-002-navigation-{evidenceVariant}-{++observation}.png");
            return new Projection(lastNativeRoute ?? selected, rows, code is null ? null : new(status.Text!),
                view.MusicResult?.ResultId, view.HasActionableMusicResult);
        });

        private T Find<T>(string id) where T : Control => Assert.Single(Window.GetVisualDescendants().OfType<T>(),
            control => AutomationProperties.GetAutomationId(control) == id);

        public void Dispose()
        {
            native.Dispose();
            draft.Dispose();
            view.Dispose();
        }

        private static Outcome<MusicGridResult> CreateRows(PendingRead pending, string[] titles)
        {
            var query = pending.Query;
            var id = Guid.NewGuid();
            var rows = titles.Select(title =>
            {
                var track = Guid.NewGuid();
                return new MusicGridRow(new(track), new CatalogRow(track, title, [track]));
            }).ToImmutableArray();
            ImmutableArray<MusicGridGroup> groups = query.Sort.Grouping == CatalogGrouping.None || rows.IsEmpty
                ? [] : [new(0, query.Sort.Grouping.ToString(), 0, rows.Length)];
            return new Outcome<MusicGridResult>.Success(new MusicGridResult(id, query.SurfaceId, query.Category, query.Filter,
                query.Sort, 1, rows.Length, groups, new(id, 0, rows), IsOffline: false)
            {
                NativeQuery = pending.Native is { } nativeQuery
                    ? new(nativeQuery.Kind, nativeQuery.Terms) { DisplaySort = nativeQuery.DisplaySort }
                    : null
            });
        }
    }

    private sealed class ControlledCatalog : IQueryHandler<OpenMusicGrid, MusicGridResult>, IQueryHandler<OpenNativeMusicGrid, MusicGridResult>
    {
        internal Channel<PendingRead> Calls { get; } = Channel.CreateUnbounded<PendingRead>();
        internal ConcurrentDictionary<Guid, Destination> NativeRoutes { get; } = new();

        public Task<Outcome<MusicGridResult>> HandleAsync(OpenMusicGrid query, RequestContext context, CancellationToken cancellationToken)
        {
            var destination = query.Sort.Grouping switch
            {
                CatalogGrouping.Artist => Destination.Artists,
                CatalogGrouping.Album => Destination.Albums,
                _ when query.Category == CatalogCategory.Albums => Destination.Albums,
                _ => Destination.Tracks
            };
            var request = new Request(context.CorrelationId, destination, cancellationToken);
            var pending = new PendingRead(request, query, new(TaskCreationOptions.RunContinuationsAsynchronously), Task.CompletedTask);
            Assert.True(Calls.Writer.TryWrite(pending));
            return pending.Result.Task;
        }

        /// <summary>Holds a native read until the shared assertion explicitly releases it.</summary>
        /// <remarks>2026-12-24: TEST-DESKTOPNAV-001 independently records the native request for exact retry and late completion checks.</remarks>
        public Task<Outcome<MusicGridResult>> HandleAsync(OpenNativeMusicGrid query, RequestContext context, CancellationToken cancellationToken)
        {
            Assert.Equal(NativeEntityKind.Item, query.Kind);
            var term = Assert.Single(query.Terms);
            var sort = Assert.IsType<CatalogSort>(query.DisplaySort);
            var destination = term switch
            {
                "artist:Cedar" => Destination.NativeCedar,
                "artist:Maple" => Destination.NativeMaple,
                _ => throw new InvalidOperationException($"Unexpected native query term: {term}.")
            };
            var scope = query.ExpectedOwner;
            var route = new NativeRoute(scope.LibraryId, scope.LocalCatalogId, scope.BindingRevision, term, sort.Key.ToString(), sort.Descending);
            Assert.True(NativeRoutes.TryAdd(context.CorrelationId, destination));
            var request = new Request(context.CorrelationId, destination, cancellationToken, route);
            var normalized = new OpenMusicGrid(query.SurfaceId, CatalogCategory.Tracks, new(), sort);
            var pending = new PendingRead(request, normalized, new(TaskCreationOptions.RunContinuationsAsynchronously), Task.CompletedTask, query);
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

    private sealed class NavigationLog(IReadOnlyDictionary<Guid, Destination> nativeRoutes) : ILogger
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
            if (values.GetValueOrDefault("Destination") is not string destination ||
                values.GetValueOrDefault("FailureCode") is not string failure)
                return;
            if (Enum.TryParse<Destination>(destination, out var route))
                Diagnostics.Add(new(route, failure));
            if (string.Equals(destination, nameof(OpenNativeMusicGrid), StringComparison.Ordinal) &&
                values.GetValueOrDefault("CorrelationId") is Guid requestId && nativeRoutes.TryGetValue(requestId, out var nativeRoute))
                Diagnostics.Add(new(nativeRoute, failure, requestId));
        }
    }

    private sealed record PendingRead(Request Request, OpenMusicGrid Query, TaskCompletionSource<Outcome<MusicGridResult>> Result, Task Operation,
        OpenNativeMusicGrid? Native = null);
    private sealed record ScheduledCallback(Action Apply, TaskCompletionSource Completed);
    private sealed record ScheduledRead(PendingRead Read, ScheduledCallback Callback);
}
