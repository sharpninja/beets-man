using System.Collections.Immutable;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Verifies that a fresh window can reopen and retry its authorized persisted jobs.</summary>
/// <remarks>2026-11-26: Exercise the SCR38 history and exact recovery revision for FR-BEETS-001#ac-recover.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class LibraryJobsHistoryTests
{
    private static readonly Guid Library = Guid.Parse("88380000-0000-0000-0000-000000000001");
    private static readonly Guid Ready = Guid.Parse("88380000-0000-0000-0000-000000000002");
    private static readonly Guid Published = Guid.Parse("88380000-0000-0000-0000-000000000003");
    private static readonly Guid Interrupted = Guid.Parse("88380000-0000-0000-0000-000000000004");
    private static readonly Guid Foreign = Guid.Parse("88380000-0000-0000-0000-000000000005");
    private static readonly Guid Album = Guid.Parse("88380000-0000-0000-0000-000000000006");
    private static readonly JobRow[] FirstPage = [new(Ready, "Guided import", LibraryJobPhase.ReviewRequired, 6),
        new(Published, "Track tags", LibraryJobPhase.Published, 7)];
    private static readonly JobRow[] LastPage = [new(Interrupted, "Organize files", LibraryJobPhase.Failed, 9)];

    /// <summary>Demonstrates authorized restoration, paging, explicit inspection and exact recovery.</summary>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("foreign job", "only the desktop’s saved jobs")]
    [InlineData("lost page", "a subsequent job page must append")]
    [InlineData("wrong inspected job", "inspection must use the selected job")]
    [InlineData("wrong retry revision", "retry the exact failed job at its inspected revision")]
    [InlineData("production", null)]
    [Trait("Category", "Integration")]
    public async Task ReopensOwnedJobsAndRetriesOnlyTheSelectedRevision(string fixture, string? expectedDefect)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch<bool>(async () =>
        {
            var history = new HistoryPort();
            var windowId = Guid.NewGuid();
            var initial = new ShellState(windowId, 0, new(Workspace.Library), PresentationMode.Normal, PresentationMode.Normal, Guid.NewGuid(), []);
            var routes = new ShellHandlers(initial, null).Register(new RequestDispatcher.Builder()
                .RegisterQuery<GetHostLibraryState, HostLibraryState>(history)
                .RegisterQuery<ListLibraryJobs, LibraryJobsPage>(history)
                .RegisterQuery<GetLibraryJob, LibraryJobStatus>(history)
                .RegisterCommand<RetryLibraryJob, LibraryJobReceipt>(history));
            var services = new PresentationServices(routes.Build(), new AvaloniaUiScheduler());
            var playback = new PlaybackPresentation(initial.PlaybackSessionId);
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            using var player = new PlaybackViewModel(services, playback);
            using var host = new HostLibraryViewModel(services, Guid.NewGuid(), Library);
            using var shell = new ShellViewModel(services, windowId, initial);
            var root = fixture == "production" ? new LibraryView(library, draft, shell: shell, player: player, hasHost: true, importHost: host) :
                BindMock(history, fixture);
            var window = new Window { Content = root, Width = 1100, Height = 650 };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                async Task Click(string id)
                {
                    var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                    var node = Assert.Single(tree.Nodes.Where(node => node.AutomationId == id).Select(node => new { node.Id, node.IsVisible, node.IsEnabled }));
                    Assert.True(node.IsVisible && node.IsEnabled, $"{id} must be visible and enabled.");
                    var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
                    Assert.True(result.Succeeded, result.Message);
                    await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                }

                T Find<T>(string id) where T : Control => Assert.Single(root.GetVisualDescendants().OfType<T>(),
                    item => AutomationProperties.GetAutomationId(item) == id);

                async Task WaitFor(Func<bool> ready)
                {
                    for (var remaining = 100; remaining > 0 && !ready(); remaining--)
                    {
                        await Task.Delay(15, token);
                        window.UpdateLayout();
                    }
                    Assert.True(ready(), "The library jobs screen did not settle.");
                }

                async Task Check()
                {
                    await Click("Library.OpenJobs");
                    var rows = Find<DataGrid>("Library.Jobs.List");
                    var phase = Find<TextBlock>("Library.Jobs.Phase");
                    await WaitFor(() => rows.ItemsSource is not null);
                    Assert.True(Entries().Select(JobId).ToHashSet().SetEquals([Ready, Published]), "A fresh window must show only the desktop’s saved jobs.");
                    Assert.Equal([new PageRequest(Library, null)], history.Reads);
                    Assert.Empty(history.Inspected);
                    Assert.Empty(history.Retried);
                    var more = Find<Button>("Library.Jobs.NextPage");
                    await WaitFor(() => more.IsEffectivelyVisible && more.IsEffectivelyEnabled);
                    await Click("Library.Jobs.NextPage");
                    await WaitFor(() => history.Reads.Count == 2);
                    if (fixture == "production")
                        await WaitFor(() => !host.LoadJobsCommand.IsRunning);
                    Assert.True(Entries().Select(JobId).ToHashSet().SetEquals([Ready, Published, Interrupted]), "Reading a subsequent job page must append to the saved rows.");
                    Assert.Equal(new(Library, Published), history.Reads[1]);
                    if (fixture == "production")
                        RemoteControlIntegrationTests.CaptureEvidence(window, "library-jobs-reopened.png");

                    rows.SelectedItem = Entries().Single(row => JobId(row) == Ready);
                    await Click("SCR38.C02");
                    await WaitFor(() => history.Inspected.Count > 0);
                    Assert.True(history.Inspected[0] == Ready, "Job inspection must use the selected job identity.");
                    await WaitFor(() => Find<Border>("Import.Review").IsVisible);
                    Assert.Empty(history.Retried);
                    await Click("Import.Review.Close");
                    rows.SelectedItem = Entries().Single(row => JobId(row) == Interrupted);
                    await Click("SCR38.C02");
                    await WaitFor(() => phase.Text == nameof(LibraryJobPhase.Failed) && Find<Button>("SCR38.C01").IsEnabled);
                    Assert.Equal(Interrupted, history.Inspected.Last());
                    if (fixture == "production")
                    {
                        Assert.Contains(Interrupted.ToString("D"), Find<TextBlock>("Library.Jobs.Details").Text, StringComparison.Ordinal);
                        RemoteControlIntegrationTests.CaptureEvidence(window, "library-jobs-inspected.png");
                    }
                    await Click("SCR38.C01");
                    await WaitFor(() => history.Retried.Count == 1);
                    Assert.True(history.Retried[0] == new RetryLibraryJob(Interrupted, 9), "The operator must retry the exact failed job at its inspected revision.");
                    await WaitFor(() => phase.Text == nameof(LibraryJobPhase.Accepted));

                    object[] Entries() => rows.ItemsSource!.Cast<object>().ToArray();
                }

                if (expectedDefect is null)
                    await Check();
                else
                    Assert.Contains(expectedDefect, (await Assert.ThrowsAnyAsync<XunitException>(Check)).Message, StringComparison.OrdinalIgnoreCase);
            }, token);
            return true;
        }, token);
    }

    /// <summary>Reads the stable view row key without depending on a production grid row type.</summary>
    private static Guid JobId(object row) => Assert.IsType<Guid>(row.GetType().GetProperty(nameof(JobRow.JobId))?.GetValue(row));

    /// <summary>Uses independent controls with deliberate failures of ownership, paging or exact action identity.</summary>
    private static Control BindMock(HistoryPort port, string fixture)
    {
        var open = Name(new Button { Content = "Jobs" }, "Library.OpenJobs");
        var next = Name(new Button { Content = "Next" }, "Library.Jobs.NextPage");
        var inspect = Name(new Button { Content = "Inspect" }, "SCR38.C02");
        var retry = Name(new Button { Content = "Retry", IsEnabled = false }, "SCR38.C01");
        var close = Name(new Button { Content = "Close" }, "Import.Review.Close");
        var phase = Name(new TextBlock(), "Library.Jobs.Phase");
        var review = Name(new Border { IsVisible = false, Child = close }, "Import.Review");
        var rows = Name(new DataGrid { AutoGenerateColumns = false, IsReadOnly = true, Height = 155 }, "Library.Jobs.List");
        rows.Columns.Add(new DataGridTextColumn { Header = "Operation", Binding = new Binding(nameof(JobRow.Operation)) });
        open.Click += (_, _) => rows.ItemsSource = fixture == "foreign job"
            ? [.. port.Read(Library, null), new JobRow(Foreign, "Track tags", LibraryJobPhase.Running, 1)] : port.Read(Library, null);
        next.Click += (_, _) =>
        {
            var page = port.Read(Library, Published);
            rows.ItemsSource = fixture == "lost page" ? page : rows.ItemsSource!.Cast<JobRow>().Concat(page).ToArray();
        };
        close.Click += (_, _) => review.IsVisible = false;
        inspect.Click += (_, _) =>
        {
            if (rows.SelectedItem is not JobRow line)
                return;
            var job = port.Inspect(fixture == "wrong inspected job" ? Published : line.JobId);
            phase.Text = job.Phase.ToString();
            review.IsVisible = job.Review is not null;
            retry.IsEnabled = job.Retryable;
        };
        retry.Click += (_, _) =>
        {
            var receipt = port.Retry(new(Interrupted, fixture == "wrong retry revision" ? 8 : 9));
            phase.Text = port.Inspect(receipt.JobId).Phase.ToString();
        };
        return new StackPanel { Children = { open, rows, next, phase, inspect, retry, review } };
    }

    private static T Name<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }

    /// <summary>Retains deterministic host observations independently of the production presentation.</summary>
    private sealed class HistoryPort : IQueryHandler<ListLibraryJobs, LibraryJobsPage>, IQueryHandler<GetLibraryJob, LibraryJobStatus>,
        IQueryHandler<GetHostLibraryState, HostLibraryState>, ICommandHandler<RetryLibraryJob, LibraryJobReceipt>
    {
        internal List<PageRequest> Reads { get; } = [];
        internal List<Guid> Inspected { get; } = [];
        internal List<RetryLibraryJob> Retried { get; } = [];

        internal JobRow[] Read(Guid libraryId, Guid? after)
        {
            Reads.Add(new(libraryId, after));
            return after is null ? FirstPage : LastPage;
        }

        internal LibraryJobStatus Inspect(Guid job)
        {
            Inspected.Add(job);
            if (job == Ready)
                return new(job, Library, 6, LibraryJobPhase.ReviewRequired, new(Album, [], ["Harbor Lights.flac"]));
            if (job == Published)
                return new(job, Library, 7, LibraryJobPhase.Published, CatalogRevision: 185);
            return Retried.Count > 0 ? new(job, Library, 10, LibraryJobPhase.Accepted) :
                new(job, Library, 9, LibraryJobPhase.Failed, FailureCode: "file-move-interrupted", Retryable: true);
        }

        internal LibraryJobReceipt Retry(RetryLibraryJob request)
        {
            Retried.Add(request);
            return new(request.JobId, Library, 10);
        }

        public Task<Outcome<HostLibraryState>> HandleAsync(GetHostLibraryState request, RequestContext context, CancellationToken token) =>
            Task.FromResult<Outcome<HostLibraryState>>(new Outcome<HostLibraryState>.Success(new(request.LibraryId, 1, true, true, true)));

        public Task<Outcome<LibraryJobsPage>> HandleAsync(ListLibraryJobs request, RequestContext context, CancellationToken token)
        {
            var selected = Read(request.LibraryId, request.AfterJobId);
            var mapped = selected.Select(row => new LibraryJobListItem(row.JobId == Ready ? LibraryJobKind.GuidedImport :
                row.JobId == Published ? LibraryJobKind.TrackTags : LibraryJobKind.Organize,
                new(row.JobId, request.LibraryId, row.Revision, row.Phase, CatalogRevision: row.JobId == Published ? 185 : null,
                    Retryable: row.JobId == Interrupted)));
            return Task.FromResult<Outcome<LibraryJobsPage>>(new Outcome<LibraryJobsPage>.Success(
                new(request.LibraryId, [.. mapped], request.AfterJobId is null ? Published : null)));
        }

        public Task<Outcome<LibraryJobStatus>> HandleAsync(GetLibraryJob request, RequestContext context, CancellationToken token) =>
            Task.FromResult<Outcome<LibraryJobStatus>>(new Outcome<LibraryJobStatus>.Success(Inspect(request.JobId)));

        public Task<Outcome<LibraryJobReceipt>> HandleAsync(RetryLibraryJob request, CommandContext context, CancellationToken token) =>
            Task.FromResult<Outcome<LibraryJobReceipt>>(new Outcome<LibraryJobReceipt>.Success(Retry(request)));
    }

    private sealed record PageRequest(Guid LibraryId, Guid? After);
    private sealed record JobRow(Guid JobId, string Operation, LibraryJobPhase Phase, long Revision);
}
