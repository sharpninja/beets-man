using System.Collections.Immutable;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Extensions;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises the approved extension form in Now Playing and checks its pinned worker context.</summary>
/// <remarks>2026-11-26: Verify SCR26 for FR-PLUGINS-001#ac-visualize and FR-DISPATCH-001#ac-wait-pointer.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class PluginPanelScreenTests
{
    private const string Plugin = "example.notes";
    private const string Version = "1.4.2";
    private const string Panel = "listening-notes";
    private const string ActionId = "save-note";
    private const string Note = "Check the mix at 1:42";
    private const string TrackLabel = "Harbor Lights · Lena Vale";
    private const string Message = "Note saved to listening history";
    private static readonly Guid Session = new("26000000-0000-0000-0000-000000000001");
    private static readonly Guid Activation = new("26000000-0000-0000-0000-000000000002");
    private static readonly Guid Track = new("26000000-0000-0000-0000-000000000003");
    private static readonly PluginPanelReference Reference = new(Session, Plugin, Version, Panel, Activation, Track);
    private static readonly PluginPanelDefinition Definition = new("Listening Notes", ActionId,
        [new("track", "Current track", PluginPanelFieldKind.CurrentTrack, true, 0),
            new("note", "Listening note", PluginPanelFieldKind.Text, true, 64)]);

    /// <summary>Checks the received form, required editable field, exact dispatch, and late-result handling.</summary>
    [Theory]
    [InlineData("save", false, null)]
    [InlineData("detach", true, null)]
    [InlineData("forged track", false, "send only the editable field")]
    [InlineData("wrong activation", false, "send the displayed worker activation")]
    [InlineData("premature receipt", false, "wait for the worker receipt")]
    [InlineData("stale panel remains", true, "retire the disconnected panel")]
    [InlineData("production save", false, null)]
    [InlineData("production detach", true, null)]
    [Trait("Category", "Integration")]
    public async Task PreservesPinnedContextUntilTheWorkerResponds(string fixture, bool detach, string? rejection)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch<bool>(async () =>
        {
            using var wait = new Cursor(StandardCursorType.Wait);
            var worker = new WorkerScript(fixture);
            var initial = new ShellState(Guid.NewGuid(), 0, new(Workspace.Library), PresentationMode.Normal, PresentationMode.Normal, Session, []);
            var bus = new ShellHandlers(initial, null).Register(new RequestDispatcher.Builder())
                .RegisterQuery<GetPluginState, PluginState>(worker)
                .RegisterQuery<GetPluginPanel, PluginPanelSnapshot>(worker)
                .RegisterQuery<BrowseCatalog, CatalogPage>(worker)
                .RegisterQuery<GetPlaybackState, PlaybackState>(worker)
                .RegisterCommand<SubmitPluginPanel, PluginActionReceipt>(worker).Build();
            var services = new PresentationServices(bus, new AvaloniaUiScheduler());
            var playback = new PlaybackPresentation(Session);
            using var shell = new ShellViewModel(services, initial.WindowId, initial);
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            using var player = new PlaybackViewModel(services, playback);
            using var extensions = new ExtensionsViewModel(services, Guid.NewGuid(), playback);
            var production = fixture.StartsWith("production", StringComparison.Ordinal);
            if (production)
            {
                await library.BrowseCommand.ExecuteAsync(new CatalogBrowseInput(CatalogCategory.Library, new(), new(CatalogSortKey.Title)));
                await player.LoadCommand.ExecuteAsync(null);
            }
            var driver = production ? BindProduction(shell, library, draft, player, extensions, worker) : Mock(worker, wait);
            var window = new Window { Width = 1120, Height = 690, Content = driver.Root };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                T Find<T>(string id) where T : Control => Assert.Single(driver.Root.GetVisualDescendants().OfType<T>(),
                    control => AutomationProperties.GetAutomationId(control) == id);

                async Task Click(string id)
                {
                    var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                    var node = Assert.Single(snapshot.Nodes, item => item.AutomationId == id && item.IsVisible && item.IsEnabled);
                    var reply = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
                    Assert.True(reply.Succeeded, reply.Message);
                }

                async Task Check()
                {
                    await Click("Workspace.NowPlaying");
                    await driver.Settle();
                    await Click("Player.NowPlaying.Extensions");
                    await driver.Settle();
                    await Click($"Player.Extensions.{Plugin}.{Version}.{Panel}");
                    await driver.Settle();
                    Assert.Equal(new GetPluginPanel(Session, Plugin, Version, Panel), Assert.Single(worker.Opens));
                    var form = Find<Control>("Player.Extensions.Form");
                    var text = Find<TextBlock>("Player.Extensions.Field.track");
                    var edit = Find<TextBox>("Player.Extensions.Field.note");
                    var run = Find<Button>("SCR26.C01");
                    var result = Find<TextBlock>("Player.Extensions.Result");
                    Assert.True(form.IsEffectivelyVisible);
                    Assert.Equal(TrackLabel, text.Text);
                    Assert.Equal(64, edit.MaxLength);
                    Assert.False(run.IsEffectivelyEnabled);
                    edit.Text = Note;
                    await Click("SCR26.C01");
                    await worker.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                    var submission = Assert.Single(worker.Submissions);
                    Assert.True(submission.Panel == Reference, "Submit must send the displayed worker activation and track scope.");
                    Assert.True(submission.Fields.Count == 1 && submission.Fields.GetValueOrDefault("note") == Note,
                        "Submit must send only the editable field.");
                    Assert.True(string.IsNullOrEmpty(result.Text), "The form must wait for the worker receipt before showing success.");
                    Assert.True(form.IsEffectivelyVisible);
                    Assert.Equal(wait.ToString(), form.Cursor?.ToString());
                    Assert.False(edit.IsEffectivelyEnabled);
                    Assert.False(Find<Button>("SCR26.C02").IsEffectivelyEnabled);
                    Assert.True(Find<Control>("Player.Seek").IsEffectivelyVisible);
                    if (detach)
                    {
                        await driver.Detach();
                        Assert.True(!form.IsEffectivelyVisible, "The workspace must retire the disconnected panel.");
                        worker.Finish.TrySetResult();
                        await driver.Settle();
                        Assert.False(form.IsEffectivelyVisible);
                        Assert.False(result.IsEffectivelyVisible);
                        Assert.True(Find<Control>("Player.Seek").IsEffectivelyVisible);
                        return;
                    }

                    worker.Finish.TrySetResult();
                    await driver.Settle();
                    Assert.True(form.IsEffectivelyVisible);
                    Assert.Equal(Message, result.Text);
                    Assert.Equal(Note, edit.Text);
                    Assert.Equal(TrackLabel, text.Text);
                    Assert.Null(form.Cursor);
                    await Click("SCR26.C02");
                    await driver.Settle();
                    Assert.False(form.IsEffectivelyVisible);
                    Assert.True(Find<Control>("Player.Seek").IsEffectivelyVisible);
                    Assert.Single(worker.Submissions);
                }

                try
                {
                    if (rejection is null)
                        await Check();
                    else
                        Assert.Contains(rejection, (await Assert.ThrowsAnyAsync<XunitException>(Check)).Message, StringComparison.Ordinal);
                }
                finally
                {
                    worker.Finish.TrySetResult();
                    await driver.Settle();
                }
            }, token);
            return true;
        }, token);
    }

    /// <summary>Runs the same assertions through the normal Now Playing route and its actual Toolkit bindings.</summary>
    /// <remarks>2026-11-26: Exercise SCR26, the shared transport, and stale result rejection for FR-PLUGINS-001#ac-visualize.</remarks>
    private static Driver BindProduction(ShellViewModel shell, LibraryViewModel library, PlaylistDraftViewModel draft,
        PlaybackViewModel player, ExtensionsViewModel extensions, WorkerScript worker) =>
        new(new LibraryView(library, draft, shell: shell, player: player, extensions: extensions),
            async () =>
            {
                await Task.WhenAll(shell.NavigateCommand.ExecutionTask ?? Task.CompletedTask,
                    extensions.LoadCommand.ExecutionTask ?? Task.CompletedTask, extensions.OpenPanelCommand.ExecutionTask ?? Task.CompletedTask,
                    extensions.SubmitPanelCommand.ExecutionTask ?? Task.CompletedTask);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            },
            () => extensions.ReceiveAsync(worker.Disconnect()));

    /// <summary>Proves the form assertions with independent positive and deliberately invalid worker scenarios.</summary>
    private static Driver Mock(WorkerScript worker, Cursor wait)
    {
        var root = new StackPanel();
        var now = new StackPanel { IsVisible = false };
        var extensions = new StackPanel { IsVisible = false };
        var form = Named(new StackPanel { IsVisible = false }, "Player.Extensions.Form");
        var result = Named(new TextBlock(), "Player.Extensions.Result");
        var edit = Named(new TextBox { MaxLength = 64 }, "Player.Extensions.Field.note");
        var readOnly = Named(new TextBlock { Text = TrackLabel }, "Player.Extensions.Field.track");
        root.Children.Add(now);
        root.Children.Add(Named(new Slider(), "Player.Seek"));
        now.Children.Add(extensions);
        extensions.Children.Add(form);
        form.Children.Add(readOnly);
        form.Children.Add(edit);
        form.Children.Add(result);
        AddButton(root, "Workspace.NowPlaying", () => now.IsVisible = true);
        AddButton(now, "Player.NowPlaying.Extensions", () => extensions.IsVisible = true);
        AddButton(extensions, $"Player.Extensions.{Plugin}.{Version}.{Panel}", () =>
        {
            worker.Opens.Add(new(Session, Plugin, Version, Panel));
            form.IsVisible = true;
        });
        AddButton(form, "SCR26.C02", () => form.IsVisible = false);
        var pending = Task.CompletedTask;
        var run = AddButton(form, "SCR26.C01", () => pending = SubmitAsync());
        run.IsEnabled = false;
        edit.TextChanged += (_, _) => run.IsEnabled = !string.IsNullOrWhiteSpace(edit.Text);
        return new(root, () => pending, () =>
        {
            if (worker.Fixture != "stale panel remains")
                form.IsVisible = false;
            return Task.CompletedTask;
        });

        async Task SubmitAsync()
        {
            form.Cursor = wait;
            form.IsEnabled = false;
            var values = ImmutableDictionary<string, string>.Empty.Add("note", edit.Text!);
            if (worker.Fixture == "forged track")
                values = values.Add("track", Track.ToString("D"));
            if (worker.Fixture == "premature receipt")
                result.Text = Message;
            await worker.SubmitAsync(new(worker.Fixture == "wrong activation" ? Reference with { ActivationId = Session } : Reference,
                values), TestContext.Current.CancellationToken);
            if (form.IsVisible)
                result.Text = Message;
            form.IsEnabled = true;
            form.Cursor = null;
        }
    }

    private static Button AddButton(Panel parent, string id, Action action)
    {
        var button = Named(new Button { Content = id }, id);
        button.Click += (_, _) => action();
        parent.Children.Add(button);
        return button;
    }

    private static T Named<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }

    private sealed record Driver(Control Root, Func<Task> Settle, Func<Task> Detach);

    /// <summary>Records exact worker requests and holds submission open for deterministic UI checks.</summary>
    private sealed class WorkerScript(string fixture) : IQueryHandler<GetPluginState, PluginState>, IQueryHandler<GetPluginPanel, PluginPanelSnapshot>,
        IQueryHandler<BrowseCatalog, CatalogPage>, IQueryHandler<GetPlaybackState, PlaybackState>, ICommandHandler<SubmitPluginPanel, PluginActionReceipt>
    {
        private static readonly PluginInfo Ready = new(Plugin, Version, PluginTrust.Local, true, PluginWorkerStatus.Ready,
            [new(Panel, PluginContributionKind.Panel, Panel: Definition), new(ActionId, PluginContributionKind.Action)], ActivationId: Activation);
        private PluginState state = new(1, [Ready]);
        public string Fixture { get; } = fixture;
        public List<GetPluginPanel> Opens { get; } = [];
        public List<SubmitPluginPanel> Submissions { get; } = [];
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task SubmitAsync(SubmitPluginPanel command, CancellationToken token)
        {
            Submissions.Add(command);
            Started.TrySetResult();
            await Finish.Task.WaitAsync(token);
        }

        public PluginState Disconnect() => state = new(2, [Ready with { Worker = PluginWorkerStatus.Failed, Contributions = [], ActivationId = null }]);

        public Task<Outcome<PluginState>> HandleAsync(GetPluginState query, RequestContext context, CancellationToken token) => Accepted(state);

        public Task<Outcome<PluginPanelSnapshot>> HandleAsync(GetPluginPanel query, RequestContext context, CancellationToken token)
        {
            Opens.Add(query);
            return Accepted(new PluginPanelSnapshot(Reference, Definition));
        }

        public Task<Outcome<CatalogPage>> HandleAsync(BrowseCatalog query, RequestContext context, CancellationToken token) =>
            Accepted(new CatalogPage(query.Category, query.Filter, query.Sort, 1, [new(Track, "Harbor Lights", [Track], "Lena Vale")]));

        public Task<Outcome<PlaybackState>> HandleAsync(GetPlaybackState query, RequestContext context, CancellationToken token) =>
            Accepted(new PlaybackState(Session, 1, new(1, [], false), PlaybackCapabilities.Seek, TransportStatus.Playing, Track,
                TimeSpan.FromSeconds(102), TimeSpan.FromSeconds(266)));

        public async Task<Outcome<PluginActionReceipt>> HandleAsync(SubmitPluginPanel command, CommandContext context, CancellationToken token)
        {
            await SubmitAsync(command, token);
            return new Outcome<PluginActionReceipt>.Success(new(Plugin, Version, ActionId, Message));
        }

        private static Task<Outcome<T>> Accepted<T>(T value) => Task.FromResult<Outcome<T>>(new Outcome<T>.Success(value));
    }
}
