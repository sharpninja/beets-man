using System.Collections.Concurrent;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Checks the visible search query and Details rows when responses arrive out of order.</summary>
/// <remarks>2026-11-27: Verify STB12 against the existing SCR09 controls for FR-DISPATCH-001#ac-update and TEST-DISPATCH-002.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class SearchResultScreenTests
{
    private const string Older = "lena";
    private const string Newer = "juniper";
    private const string OlderTitle = "Harbor Lights";
    private const string NewerTitle = "Low Current";
    private static readonly CatalogSort TrackOrder = new(CatalogSortKey.TrackNumber);

    /// <summary>Proves the assertion rejects swapped inputs, premature presentation and a stale result.</summary>
    /// <remarks>2026-11-27: Verify the STB12 readback against independent responses before binding the actual search actions.</remarks>
    [Theory]
    [InlineData(null, null)]
    [InlineData("wrong request", "dispatch both displayed queries")]
    [InlineData("old input", "show the replacement query")]
    [InlineData("early result", "wait for an acknowledged result")]
    [InlineData("wrong result", "show the Juniper result")]
    [InlineData("stale result", "retain the latest result")]
    public void SearchObservationRejectsAnIncorrectOrder(string? defect, string? rejected)
    {
        var before = new SearchFrame(Older, []);
        var replacing = new SearchFrame(Newer, []);
        var accepted = new SearchFrame(Newer, [NewerTitle]);
        var observed = new SearchObservation([Request(Older), Request(Newer)], before, replacing, accepted, accepted);
        observed = defect switch
        {
            "wrong request" => observed with { Requests = [Request(Older), Request(Older)] },
            "old input" => observed with { Replacing = before },
            "early result" => observed with { Replacing = accepted },
            "wrong result" => observed with { Accepted = accepted with { Titles = [OlderTitle] } },
            "stale result" => observed with { AfterLate = accepted with { Titles = [OlderTitle] } },
            _ => observed
        };
        void Check() => AssertSearch(observed);
        if (rejected is null)
            Check();
        else
            Assert.Contains(rejected, Assert.ThrowsAny<XunitException>(Check).Message, StringComparison.Ordinal);
    }

    /// <summary>Submits both visible searches and delivers the older response after the new result.</summary>
    /// <remarks>2026-11-27: Bind STB12 to the actual SCR09 grid, existing Toolkit Search command and action-only RemoteControl for TEST-DISPATCH-002.</remarks>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheVisibleGridKeepsTheNewerSearchResult()
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch<bool>(async () =>
        {
            var port = new HeldSearchResponses();
            var services = new PresentationServices(ContinuousTestCatalog.Register(new RequestDispatcher.Builder(), port).Build(),
                new AvaloniaUiScheduler());
            var initial = new ShellState(Guid.NewGuid(), 0, new(Workspace.Library), PresentationMode.Normal, PresentationMode.Normal, Guid.NewGuid(), []);
            var playback = new PlaybackPresentation(initial.PlaybackSessionId);
            using var shell = new ShellViewModel(services, initial.WindowId, initial);
            using var player = new PlaybackViewModel(services, playback);
            using var queue = new QueueViewModel(services, playback);
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            await library.BrowseCommand.ExecuteAsync(new(CatalogCategory.Library, new(), TrackOrder));
            await player.ReceiveAsync(new PlaybackState(initial.PlaybackSessionId, 1, new(1, [], false),
                PlaybackCapabilities.Transport | PlaybackCapabilities.Seek, TransportStatus.Playing,
                HeldSearchResponses.TrackId, TimeSpan.FromSeconds(102), TimeSpan.FromSeconds(266)));
            var window = new Window { Width = 1120, Height = 690, Content = new LibraryView(library, draft, shell: shell, player: player, queue: queue) };
            try
            {
                await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
                {
                    async Task Click(string id)
                    {
                        window.UpdateLayout();
                        var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                        var node = Assert.Single(tree.Nodes, item => item.AutomationId == id && item.IsVisible && item.IsEnabled);
                        var response = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
                        Assert.True(response.Succeeded, response.Message);
                    }

                    await Click("Library.Search");
                    await library.OpenMusicGridCommand.ExecutionTask!.WaitAsync(token);
                    var input = Assert.Single(window.GetVisualDescendants().OfType<TextBox>(),
                        control => AutomationProperties.GetAutomationId(control) == "Library.SearchText");
                    var grid = Assert.Single(window.GetVisualDescendants().OfType<DataGrid>(),
                        control => AutomationProperties.GetAutomationId(control) == "Library.Details");

                    async Task<Task> StartSearch(string value, Task requestSeen)
                    {
                        input.Text = value;
                        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
                        await Click("Library.SubmitSearch");
                        await requestSeen.WaitAsync(TimeSpan.FromSeconds(5), token);
                        var execution = Assert.IsAssignableFrom<Task>(library.SearchMusicCommand.ExecutionTask);
                        Assert.False(execution.IsCompleted);
                        return execution;
                    }

                    SearchFrame Record(string frame)
                    {
                        window.UpdateLayout();
                        var readback = new SearchFrame(input.Text!,
                            [.. grid.GetVisualDescendants().OfType<DataGridRow>().Where(row => row.IsEffectivelyVisible)
                                .Select(row => row.DataContext).OfType<LibraryView.LibraryDetail>().Select(row => row.Title)]);
                        RemoteControlIntegrationTests.CaptureEvidence(window, frame);
                        return readback;
                    }

                    var older = await StartSearch(Older, port.OlderSeen.Task);
                    var before = Record("stb12-01-lena-pending.png");
                    var newer = await StartSearch(Newer, port.NewerSeen.Task);
                    var replacing = Record("stb12-02-juniper-pending.png");
                    port.NewerReply.SetResult(NewerTitle);
                    await newer.WaitAsync(token);
                    var applied = Record("stb12-03-juniper-rendered.png");
                    port.OlderReply.SetResult(OlderTitle);
                    await port.OlderDelivered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                    await older.WaitAsync(token);
                    var late = Record("stb12-04-late-lena-ignored.png");
                    AssertSearch(new(port.Requests.ToArray(), before, replacing, applied, late));
                    Assert.Equal(HeldSearchResponses.TrackId, playback.State?.ActiveTrackId);
                }, token);
            }
            finally
            {
                port.OlderReply.TrySetCanceled();
                port.NewerReply.TrySetCanceled();
            }
            return true;
        }, token);
    }

    /// <summary>Checks the exact query requests and visible frames around their acknowledgments.</summary>
    /// <remarks>2026-11-27: Use the same assertions for both STB12 mock observations and the real view.</remarks>
    private static void AssertSearch(SearchObservation observed)
    {
        Assert.True(observed.Requests.SequenceEqual([Request(Older), Request(Newer)]), "Search must dispatch both displayed queries in order.");
        Assert.Equal(Older, observed.Before.Input);
        Assert.True(observed.Replacing.Input == Newer, "Search must show the replacement query while it is pending.");
        Assert.True(observed.Before.Titles.Length == 0 && observed.Replacing.Titles.Length == 0,
            "Search must wait for an acknowledged result.");
        Assert.True(observed.Accepted.Input == Newer && observed.Accepted.Titles.SequenceEqual([NewerTitle]),
            "The visible grid must show the Juniper result after it completes.");
        Assert.True(observed.AfterLate.Input == Newer && observed.AfterLate.Titles.SequenceEqual(observed.Accepted.Titles),
            "The visible grid must retain the latest result after the older search returns.");
    }

    private static BrowseCatalog Request(string value) => new(CatalogCategory.Search, new(Text: value), TrackOrder);

    private sealed record SearchFrame(string Input, string[] Titles);
    private sealed record SearchObservation(BrowseCatalog[] Requests, SearchFrame Before, SearchFrame Replacing, SearchFrame Accepted, SearchFrame AfterLate);

    /// <summary>Supplies independent same-revision search responses and holds each after admission.</summary>
    /// <remarks>2026-11-27: Deliberately finish the older request after the newer result so TEST-DISPATCH-002 tests the actual projection.</remarks>
    private sealed class HeldSearchResponses : IQueryHandler<BrowseCatalog, CatalogPage>
    {
        internal static readonly Guid TrackId = Guid.Parse("c3120000-0000-0000-0000-000000000001");
        internal ConcurrentQueue<BrowseCatalog> Requests { get; } = new();
        internal TaskCompletionSource OlderSeen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource NewerSeen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource OlderDelivered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<string> OlderReply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<string> NewerReply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<Outcome<CatalogPage>> HandleAsync(BrowseCatalog query, RequestContext context, CancellationToken cancellationToken)
        {
            const long revision = 3;
            var value = query.Filter.Text;
            if (string.IsNullOrEmpty(value))
            {
                var initial = query.Category == CatalogCategory.Library
                    ? new[] { new CatalogRow(TrackId, OlderTitle, [TrackId], "Lena Vale") } : [];
                return new Outcome<CatalogPage>.Success(new(query.Category, query.Filter, query.Sort, revision, [.. initial]));
            }

            var old = value == Older;
            Requests.Enqueue(query);
            (old ? OlderSeen : NewerSeen).SetResult();
            var title = await (old ? OlderReply : NewerReply).Task;
            if (old)
                OlderDelivered.SetResult();
            var id = old ? TrackId : Guid.Parse("c3120000-0000-0000-0000-000000000002");
            return new Outcome<CatalogPage>.Success(new(query.Category, query.Filter, query.Sort, revision,
                [new(id, title, [id], old ? "Lena Vale" : "Juniper Static", title, TrackNumber: 1)]));
        }
    }
}
