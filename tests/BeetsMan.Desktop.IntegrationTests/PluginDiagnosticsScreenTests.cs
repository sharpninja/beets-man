using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Extensions;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Verifies diagnostics and worker recovery alongside the same active player.</summary>
/// <remarks>2026-11-26: Exercise SCR24 and STB16 for FR-PLUGINS-001#ac-recovery and FR-DISPATCH-001#ac-wait-pointer.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class PluginDiagnosticsScreenTests
{
    private const string Plugin = "example.scope";
    private const string Version = "2.0.0";
    private const string Failure = "plugin-worker-timeout";
    private const string OpenId = "Player.Visualization.Diagnostics";
    private const string DialogId = "Plugins.Diagnostics.Dialog";
    private const string StatusId = "Plugins.Diagnostics.Worker";
    private const string ResponseId = "Plugins.Diagnostics.Response";
    private const string CorrelationId = "Plugins.Diagnostics.Correlation";
    private const string ContributionId = "Plugins.Diagnostics.Contribution";
    private static readonly Guid Session = new("24000000-0000-0000-0000-000000000001");
    private static readonly Guid TrackId = new("24000000-0000-0000-0000-000000000002");
    private static readonly Guid Correlation = new("24000000-0000-0000-0000-000000000003");
    private static readonly Guid Activation = new("24000000-0000-0000-0000-000000000004");
    private static readonly DateTimeOffset Response = new(2026, 7, 14, 11, 8, 6, TimeSpan.Zero);
    private static readonly VisualizationChoice Choice = new("levels", Plugin, Version);

    /// <summary>Rejects false recovery, fabricated diagnostics and a disabled shared player through RemoteControl.</summary>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("wrong version", "the exact failed version")]
    [InlineData("fake response", "no worker response was observed")]
    [InlineData("wrong correlation", "match the logged failure")]
    [InlineData("premature ready", "Starting until the worker reports Ready")]
    [InlineData("transport disabled", "shared seek remains available")]
    [InlineData("contribution still detached", "the visualization is attached")]
    [InlineData("production", null)]
    [InlineData("production settings", null)]
    [Trait("Category", "Integration")]
    public async Task DiagnosticsKeepsPlayingAndReportsObservedRecovery(string fixture, string? rejection)
    {
        var token = TestContext.Current.CancellationToken;
        var ui = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await ui.Dispatch<bool>(async () =>
        {
            using var wait = new Cursor(StandardCursorType.Wait);
            var worker = new WorkerScript();
            var dispatcher = new RequestDispatcher.Builder()
                .RegisterQuery<GetPluginState, PluginState>(worker)
                .RegisterCommand<RestartPluginWorker, PluginState>(worker).Build();
            var services = new PresentationServices(dispatcher, new AvaloniaUiScheduler());
            var playback = new PlaybackPresentation(Session);
            var settingsRoute = fixture == "production settings";
            var mode = settingsRoute ? PresentationMode.Normal : PresentationMode.BoundedVisualization;
            var initial = new ShellState(Guid.NewGuid(), 0, new(settingsRoute ? Workspace.Extensions : Workspace.NowPlaying), mode, mode, Session, []);
            using var shell = new ShellViewModel(services, initial.WindowId, initial);
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            using var player = new PlaybackViewModel(services, playback);
            using var extensions = new ExtensionsViewModel(services, Guid.NewGuid(), playback);
            using var settings = settingsRoute ? new SettingsViewModel(services, Guid.NewGuid()) : null;
            var driver = fixture.StartsWith("production", StringComparison.Ordinal)
                ? await BindProduction(shell, library, draft, player, extensions, worker, settings) : Mock(worker, wait, fixture);
            var window = new Window { Width = 1120, Height = 690, Content = driver.Root };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                T Find<T>(string id) where T : Control => Assert.Single(driver.Root.GetVisualDescendants().OfType<T>(),
                    item => AutomationProperties.GetAutomationId(item) == id);

                async Task Click(string id)
                {
                    var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                    var node = Assert.Single(snapshot.Nodes, item => item.AutomationId == id && item.IsVisible && item.IsEnabled);
                    var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
                    Assert.True(result.Succeeded, result.Message);
                    await driver.Settle();
                }

                async Task Check()
                {
                    await driver.Settle();
                    Capture("04b-visualization-detached.png");
                    await Click(settingsRoute ? "Plugins.Selected.Diagnostics" : OpenId);
                    Assert.True(Assert.Single(worker.Reads, request => request.PluginId is not null) == new GetPluginState(Plugin, Version),
                        "Read diagnostics for the exact failed version.");
                    var modal = Find<Control>(DialogId);
                    var status = Find<TextBlock>(StatusId);
                    var response = Find<TextBlock>(ResponseId);
                    var correlation = Find<TextBlock>(CorrelationId);
                    var contribution = Find<TextBlock>(ContributionId);
                    var seek = Find<Slider>("Player.Seek");
                    Assert.True(modal.IsEffectivelyVisible);
                    Assert.Equal("Worker stopped", status.Text);
                    Assert.True(response.Text == "Last worker response unavailable", "Report that no worker response was observed.");
                    Assert.True(correlation.Text == Correlation.ToString(), "The correlation ID must match the logged failure.");
                    Assert.Equal("Visualization detached", contribution.Text);
                    Assert.Equal(Failure, Find<TextBlock>("Plugins.Diagnostics.Event").Text);
                    Assert.Equal("1:41", Find<TextBlock>("Player.Elapsed").Text);
                    Capture("05-worker-failure.png");

                    await Click("SCR24.C01");
                    Assert.Equal(new RestartPluginWorker(Plugin, Version), Assert.Single(worker.Restarts));
                    Assert.True(modal.IsEffectivelyVisible);
                    Assert.True(status.Text == "Worker starting", "Show Starting until the worker reports Ready.");
                    Assert.False(Find<Button>("SCR24.C01").IsEffectivelyEnabled);
                    Assert.Equal(wait.ToString(), modal.Cursor?.ToString());
                    Assert.True(seek.IsEffectivelyVisible && seek.IsEffectivelyEnabled, "The shared seek remains available during restart.");
                    await driver.AdvancePlayback();
                    Assert.Equal("1:42", Find<TextBlock>("Player.Elapsed").Text);
                    Capture("06-worker-starting.png");

                    await driver.Ready();
                    Assert.True(modal.IsEffectivelyVisible);
                    Assert.Equal("Worker ready", status.Text);
                    Assert.Equal(Response.ToLocalTime().ToString("T", System.Globalization.CultureInfo.CurrentCulture), response.Text);
                    Assert.Equal(Correlation.ToString(), correlation.Text);
                    Assert.True(contribution.Text == "Visualization restored", "Only show restoration after the visualization is attached.");
                    Assert.Null(modal.Cursor);
                    Capture("07-worker-ready.png");
                    await Click("SCR24.C02");
                    Assert.False(modal.IsEffectivelyVisible);
                    Assert.True(seek.IsEffectivelyEnabled);
                }

                void Capture(string fileName)
                {
                    if (fixture == "production")
                        RemoteControlIntegrationTests.CaptureEvidence(window, fileName);
                }

                if (rejection is null)
                    await Check();
                else
                    Assert.Contains(rejection, (await Assert.ThrowsAnyAsync<XunitException>(Check)).Message, StringComparison.Ordinal);
            }, token);
            return true;
        }, token);
    }

    /// <summary>Binds the same observations to the actual visualization workspace and worker commands.</summary>
    /// <remarks>2026-11-26: Bind runtime updates to the SCR24 screen and shared transport for FR-PLUGINS-001#ac-recovery.</remarks>
    private static async Task<Driver> BindProduction(ShellViewModel shell, LibraryViewModel library, PlaylistDraftViewModel draft,
        PlaybackViewModel player, ExtensionsViewModel extensions, WorkerScript worker, SettingsViewModel? settings)
    {
        var playback = new PlaybackState(Session, 1, new(0, [], false), PlaybackCapabilities.Transport | PlaybackCapabilities.Seek,
            TransportStatus.Playing, TrackId, TimeSpan.FromSeconds(101), TimeSpan.FromMinutes(4));
        var visualization = new VisualizationState(Session, 1, Choice, true, DetachedReason: Failure);
        await player.ReceiveAsync(playback);
        await extensions.ReceiveAsync(visualization);
        return new(new LibraryView(library, draft, shell: shell, player: player, extensions: extensions, settings: settings), async () =>
        {
            await Task.WhenAll(extensions.LoadCommand.ExecutionTask ?? Task.CompletedTask, extensions.InspectDiagnosticsCommand.ExecutionTask ?? Task.CompletedTask,
                extensions.RestartWorkerCommand.ExecutionTask ?? Task.CompletedTask);
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
        }, () => player.ReceiveAsync(playback with { Revision = 2, Position = TimeSpan.FromSeconds(102) }), async () =>
        {
            await extensions.ReceiveAsync(worker.State(PluginWorkerStatus.Ready));
            await extensions.ReceiveAsync(visualization with { Revision = 2, DetachedReason = null, Frame = new(1, [0.5f]) });
        });
    }

    /// <summary>Scripts independent controls and faults to prove each recovery observation discriminates.</summary>
    private static Driver Mock(WorkerScript worker, Cursor wait, string fixture)
    {
        var root = new StackPanel();
        var modal = Named(new StackPanel { IsVisible = false }, DialogId);
        var status = Named(new TextBlock { Text = "Worker stopped" }, StatusId);
        var response = Named(new TextBlock { Text = fixture == "fake response" ? "11:08:06" : "Last worker response unavailable" }, ResponseId);
        var correlation = Named(new TextBlock { Text = (fixture == "wrong correlation" ? Guid.Empty : Correlation).ToString() }, CorrelationId);
        var contribution = Named(new TextBlock { Text = "Visualization detached" }, ContributionId);
        var elapsed = Named(new TextBlock { Text = "1:41" }, "Player.Elapsed");
        var seek = Named(new Slider(), "Player.Seek");
        var open = Named(new Button { Content = "Diagnostics" }, OpenId);
        var restart = Named(new Button { Content = "Restart" }, "SCR24.C01");
        var close = Named(new Button { Content = "Close" }, "SCR24.C02");
        root.Children.Add(open);
        root.Children.Add(modal);
        root.Children.Add(elapsed);
        root.Children.Add(seek);
        modal.Children.Add(status);
        modal.Children.Add(response);
        modal.Children.Add(correlation);
        modal.Children.Add(contribution);
        modal.Children.Add(Named(new TextBlock { Text = Failure }, "Plugins.Diagnostics.Event"));
        modal.Children.Add(restart);
        modal.Children.Add(close);
        open.Click += (_, _) =>
        {
            worker.Reads.Add(new GetPluginState(Plugin, fixture == "wrong version" ? "1.9.0" : Version));
            modal.IsVisible = true;
        };
        restart.Click += (_, _) =>
        {
            worker.Restarts.Add(new RestartPluginWorker(Plugin, Version));
            status.Text = fixture == "premature ready" ? "Worker ready" : "Worker starting";
            modal.Cursor = wait;
            restart.IsEnabled = false;
            seek.IsEnabled = fixture != "transport disabled";
        };
        close.Click += (_, _) => modal.IsVisible = false;
        return new(root, () => Task.CompletedTask, () =>
        {
            elapsed.Text = "1:42";
            return Task.CompletedTask;
        }, () =>
        {
            status.Text = "Worker ready";
            response.Text = Response.ToLocalTime().ToString("T", System.Globalization.CultureInfo.CurrentCulture);
            if (fixture != "contribution still detached")
                contribution.Text = "Visualization restored";
            modal.Cursor = null;
            return Task.CompletedTask;
        });
    }

    private static T Named<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }

    private sealed record Driver(Control Root, Func<Task> Settle, Func<Task> AdvancePlayback, Func<Task> Ready);

    /// <summary>Supplies observed lifecycle and diagnostic values through the production command boundary.</summary>
    /// <remarks>2026-11-26: Verify the exact worker queries and restart requests for FR-PLUGINS-001#ac-recovery.</remarks>
    private sealed class WorkerScript : IQueryHandler<GetPluginState, PluginState>, ICommandHandler<RestartPluginWorker, PluginState>
    {
        internal List<GetPluginState> Reads { get; } = [];
        internal List<RestartPluginWorker> Restarts { get; } = [];

        internal PluginState State(PluginWorkerStatus worker) => new(worker switch
        {
            PluginWorkerStatus.Starting => 2,
            PluginWorkerStatus.Ready => 3,
            _ => 1
        }, [new PluginInfo(Plugin, Version, PluginTrust.Local, true, worker,
            worker == PluginWorkerStatus.Ready ? [new(Choice.ContributionId, PluginContributionKind.Visualization)] : [],
            worker == PluginWorkerStatus.Failed ? Failure : null,
            ActivationId: worker == PluginWorkerStatus.Ready ? Activation : null,
            Visualizations: worker == PluginWorkerStatus.Ready ? [Choice.ContributionId] : [])
        {
            LastFailure = new(Failure, Correlation, Response.AddSeconds(-4)),
            LastResponseAt = worker == PluginWorkerStatus.Ready ? Response : null
        }]);

        public Task<Outcome<PluginState>> HandleAsync(GetPluginState request, RequestContext context, CancellationToken token)
        {
            Reads.Add(request);
            return Task.FromResult<Outcome<PluginState>>(new Outcome<PluginState>.Success(State(PluginWorkerStatus.Failed)));
        }

        public Task<Outcome<PluginState>> HandleAsync(RestartPluginWorker request, CommandContext context, CancellationToken token)
        {
            Restarts.Add(request);
            return Task.FromResult<Outcome<PluginState>>(new Outcome<PluginState>.Success(State(PluginWorkerStatus.Starting)));
        }
    }
}
