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
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Verifies the live preview, staged choices, and explicit apply action in SCR25.</summary>
/// <remarks>2026-11-26: Exercise FR-PLUGINS-001#ac-visualize and FR-DISPATCH-001#ac-wait-pointer through the STB16 picker.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class VisualizationPickerScreenTests
{
    private const string Open = "Player.Visualization.Picker.Open";
    private const string Dialog = "Player.Visualization.Picker";
    private const string Preview = "Player.Visualization.Picker.Preview";
    private const string Active = "Player.Visualization.Values";
    private const string Apply = "SCR25.C01";
    private const string Cancel = "SCR25.C02";
    private static readonly Guid Session = new("25000000-0000-0000-0000-000000000001");
    private static readonly VisualizationChoice Plugin = new("studio-spectrum", "example.scope", "2.0.0");
    private static readonly VisualizationChoice Untrusted = new("spectrum", "example.other", "1.0.0");
    private static readonly ImmutableArray<float> BuiltInValues = [0.1f, 0.3f];
    private static readonly ImmutableArray<float> PluginValues = [0.6f, 0.9f];

    /// <summary>Runs the same observations through honest and deliberately incorrect picker behaviors.</summary>
    [Theory]
    [InlineData("apply", false, null)]
    [InlineData("cancel", true, null)]
    [InlineData("bad offer", false, "hide an untrusted worker")]
    [InlineData("changes on stage", false, "keep the active visualization until Apply")]
    [InlineData("wrong preview", false, "preview for the exact candidate")]
    [InlineData("stale preview", false, "draw the candidate's own frame")]
    [InlineData("wait closes dialog", false, "keep the dialog open while Apply waits")]
    [InlineData("cancel applies", true, "cancel without applying")]
    [InlineData("production apply", false, null)]
    [InlineData("production cancel", true, null)]
    [Trait("Category", "Integration")]
    public async Task StagesPreviewsUntilExplicitApply(string fixture, bool cancel, string? rejection)
    {
        var token = TestContext.Current.CancellationToken;
        var ui = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await ui.Dispatch<bool>(async () =>
        {
            using var wait = new Cursor(StandardCursorType.Wait);
            var port = new PickerPort();
            var services = new PresentationServices(new RequestDispatcher.Builder()
                .RegisterQuery<GetPluginState, PluginState>(port).RegisterQuery<GetVisualization, VisualizationState>(port)
                .RegisterQuery<GetVisualizationPreview, VisualizationState>(port).RegisterCommand<SelectVisualization, VisualizationState>(port)
                .Build(), new AvaloniaUiScheduler());
            var state = new ShellState(Guid.NewGuid(), 0, new(Workspace.NowPlaying), PresentationMode.BoundedVisualization,
                PresentationMode.BoundedVisualization, Session, []);
            var playback = new PlaybackPresentation(Session);
            using var shell = new ShellViewModel(services, state.WindowId, state);
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            using var player = new PlaybackViewModel(services, playback);
            using var extensions = new ExtensionsViewModel(services, Guid.NewGuid(), playback);
            var driver = fixture.StartsWith("production", StringComparison.Ordinal)
                ? await BindProduction(shell, library, draft, player, extensions, port) : Mock(port, wait, fixture);
            var window = new Window { Width = 1120, Height = 690, Content = driver.Root };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                T Find<T>(string id) where T : Control => Assert.Single(driver.Root.GetVisualDescendants().OfType<T>(),
                    element => AutomationProperties.GetAutomationId(element) == id);

                async Task Click(string id)
                {
                    var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                    var node = Assert.Single(snapshot.Nodes, item => item.AutomationId == id && item.IsVisible && item.IsEnabled);
                    var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
                    Assert.True(result.Succeeded, result.Message);
                }

                async Task Check()
                {
                    await Click(Open);
                    await driver.SettleOpen();
                    var picker = Find<Control>(Dialog);
                    var preview = Find<VisualizationSurface>(Preview);
                    var active = Find<VisualizationSurface>(Active);
                    var seek = Find<Slider>("Player.Seek");
                    Assert.True(picker.IsEffectivelyVisible);
                    Assert.Equal(BuiltInValues, preview.Levels);
                    Assert.Equal(BuiltInValues, active.Levels);
                    var choices = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                    Assert.Contains(choices.Nodes, node => node.AutomationId == ChoiceId(VisualizationChoice.Waveform) && node.IsVisible);
                    Assert.True(!choices.Nodes.Any(node => node.AutomationId == ChoiceId(Untrusted) && node.IsVisible), "The picker must hide an untrusted worker.");
                    Assert.True(seek.IsEffectivelyVisible && seek.IsEffectivelyEnabled);
                    Capture("01-built-in-preview.png");

                    await Click(ChoiceId(Plugin));
                    await driver.SettlePreview();
                    Assert.True(port.Previews.Count == 1 && port.Previews[0] == (Session, Plugin), "Read a preview for the exact candidate.");
                    Assert.True(port.Applies.Count == 0 && active.Levels.SequenceEqual(BuiltInValues), "The picker must keep the active visualization until Apply.");
                    Assert.True(preview.Levels.SequenceEqual(PluginValues), "The preview must draw the candidate's own frame.");
                    Capture("02-staged-plugin-preview.png");
                    if (cancel)
                    {
                        await Click(Cancel);
                        await driver.SettleApply();
                        Assert.True(!picker.IsEffectivelyVisible && port.Applies.Count == 0 && active.Levels.SequenceEqual(BuiltInValues),
                            "The picker must cancel without applying any selection.");
                        if (fixture == "production cancel")
                            RemoteControlIntegrationTests.CaptureEvidence(window, "08-preview-cancelled.png");
                        return;
                    }

                    await Click(Apply);
                    await port.Applying.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                    Assert.Equal(new SelectVisualization(Session, Plugin), Assert.Single(port.Applies));
                    Assert.True(picker.IsEffectivelyVisible, "The view must keep the dialog open while Apply waits.");
                    Assert.Equal(wait.ToString(), picker.Cursor?.ToString());
                    Assert.False(Find<Button>(Apply).IsEffectivelyEnabled);
                    Assert.True(seek.IsEffectivelyVisible && seek.IsEffectivelyEnabled);
                    Assert.Equal(BuiltInValues, active.Levels);
                    Capture("03-applying-visualization.png");
                    port.Release.TrySetResult();
                    await driver.SettleApply();
                    Assert.False(picker.IsEffectivelyVisible);
                    Assert.Equal(PluginValues, active.Levels);
                    Assert.Null(picker.Cursor);
                    Capture("04-visualization-applied.png");
                }

                void Capture(string fileName)
                {
                    if (fixture == "production apply")
                        RemoteControlIntegrationTests.CaptureEvidence(window, fileName);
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
                    port.Release.TrySetResult();
                    await driver.SettleApply();
                }
            }, token);
            return true;
        }, token);
    }

    /// <summary>Uses the existing player, picker commands and RemoteControl test assertions on the production view.</summary>
    /// <remarks>2026-11-26: Bind SCR25 against the registered request types for FR-PLUGINS-001#ac-visualize.</remarks>
    private static async Task<Driver> BindProduction(ShellViewModel shell, LibraryViewModel library, PlaylistDraftViewModel draft,
        PlaybackViewModel player, ExtensionsViewModel extensions, PickerPort port)
    {
        await player.ReceiveAsync(new PlaybackState(Session, 1, new(0, [], false), PlaybackCapabilities.Transport | PlaybackCapabilities.Seek,
            TransportStatus.Playing, Guid.NewGuid(), TimeSpan.FromSeconds(26), TimeSpan.FromMinutes(4)));
        await extensions.ReceiveAsync(port.BuiltIn);
        return new(new LibraryView(library, draft, shell: shell, player: player, extensions: extensions),
            () => Settle(extensions.OpenVisualizationPickerCommand.ExecutionTask), () => Settle(extensions.StageVisualizationCommand.ExecutionTask),
            () => Settle(extensions.SelectVisualizationCommand.ExecutionTask));

        static async Task Settle(Task? operation)
        {
            await (operation ?? Task.CompletedTask);
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
        }
    }

    /// <summary>Drives independent choice, preview and application transitions with test data.</summary>
    private static Driver Mock(PickerPort port, Cursor wait, string fixture)
    {
        var root = new StackPanel();
        var picker = Named(new StackPanel { IsVisible = false }, Dialog);
        var preview = Named(new VisualizationSurface(), Preview);
        var active = Named(new VisualizationSurface(), Active);
        var open = Named(new Button { Content = "Choose visualization" }, Open);
        var plugin = Named(new Button { Content = "Studio Spectrum" }, ChoiceId(Plugin));
        var apply = Named(new Button { Content = "Apply" }, Apply);
        var cancel = Named(new Button { Content = "Cancel" }, Cancel);
        root.Children.Add(active);
        root.Children.Add(open);
        root.Children.Add(picker);
        root.Children.Add(Named(new Slider(), "Player.Seek"));
        picker.Children.Add(Named(new Button { Content = "Waveform" }, ChoiceId(VisualizationChoice.Waveform)));
        picker.Children.Add(plugin);
        picker.Children.Add(preview);
        picker.Children.Add(apply);
        picker.Children.Add(cancel);
        if (fixture == "bad offer")
            picker.Children.Add(Named(new Button { Content = "Untrusted" }, ChoiceId(Untrusted)));

        var builtIn = new VisualizationState(Session, 1, VisualizationChoice.Spectrum, true, new(5, BuiltInValues));
        var staged = new VisualizationState(Session, 2, Plugin, true, new(6, PluginValues));
        active.Project(builtIn);
        open.Click += (_, _) => { picker.IsVisible = true; preview.Project(builtIn); };
        plugin.Click += (_, _) =>
        {
            port.Previews.Add((Session, fixture == "wrong preview" ? Untrusted : Plugin));
            preview.Project(fixture == "stale preview" ? builtIn : staged);
            if (fixture == "changes on stage")
            {
                port.Applies.Add(new(Session, Plugin));
                active.Project(staged);
            }
        };
        cancel.Click += (_, _) =>
        {
            if (fixture == "cancel applies")
                port.Applies.Add(new(Session, Plugin));
            picker.IsVisible = false;
        };
        Task? applying = null;
        apply.Click += (_, _) => applying = CompleteApplyAsync();
        return new(root, () => Task.CompletedTask, () => Task.CompletedTask, () => applying ?? Task.CompletedTask);

        async Task CompleteApplyAsync()
        {
            port.Applies.Add(new(Session, Plugin));
            apply.IsEnabled = false;
            picker.Cursor = wait;
            picker.IsVisible = fixture != "wait closes dialog";
            port.Applying.TrySetResult();
            await port.Release.Task;
            active.Project(staged);
            picker.Cursor = null;
            picker.IsVisible = false;
        }
    }

    private static string ChoiceId(VisualizationChoice choice) => choice.PluginId is null
        ? $"Player.Visualization.Picker.Choice.{choice.ContributionId}"
        : $"Player.Visualization.Picker.Choice.{choice.PluginId}.{choice.Version}.{choice.ContributionId}";

    private static T Named<T>(T element, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(element, id);
        return element;
    }

    private sealed record Driver(Control Root, Func<Task> SettleOpen, Func<Task> SettlePreview, Func<Task> SettleApply);

    /// <summary>Returns known distinct frames and holds Apply until its simulated acknowledgement.</summary>
    /// <remarks>2026-11-26: Supply independent SCR25 results for FR-PLUGINS-001#ac-visualize.</remarks>
    private sealed class PickerPort : IQueryHandler<GetPluginState, PluginState>, IQueryHandler<GetVisualization, VisualizationState>,
        IQueryHandler<GetVisualizationPreview, VisualizationState>, ICommandHandler<SelectVisualization, VisualizationState>
    {
        internal List<(Guid SessionId, VisualizationChoice Choice)> Previews { get; } = [];
        internal List<SelectVisualization> Applies { get; } = [];
        internal TaskCompletionSource Applying { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal VisualizationState BuiltIn { get; } = new(Session, 1, VisualizationChoice.Spectrum, true, new(5, BuiltInValues));
        private static VisualizationState PluginFrame => new(Session, 2, Plugin, true, new(6, PluginValues));

        public Task<Outcome<PluginState>> HandleAsync(GetPluginState request, RequestContext context, CancellationToken token) =>
            Task.FromResult<Outcome<PluginState>>(new Outcome<PluginState>.Success(new(1, [Offer(Plugin, PluginTrust.Local), Offer(Untrusted, PluginTrust.Untrusted)])));

        public Task<Outcome<VisualizationState>> HandleAsync(GetVisualization request, RequestContext context, CancellationToken token) =>
            Task.FromResult<Outcome<VisualizationState>>(new Outcome<VisualizationState>.Success(BuiltIn));

        public Task<Outcome<VisualizationState>> HandleAsync(GetVisualizationPreview request, RequestContext context, CancellationToken token)
        {
            Previews.Add((request.SessionId, request.Choice));
            return Task.FromResult<Outcome<VisualizationState>>(new Outcome<VisualizationState>.Success(PluginFrame));
        }

        public async Task<Outcome<VisualizationState>> HandleAsync(SelectVisualization request, CommandContext context, CancellationToken token)
        {
            Applies.Add(request);
            Applying.TrySetResult();
            await Release.Task.WaitAsync(token);
            return new Outcome<VisualizationState>.Success(PluginFrame);
        }

        private static PluginInfo Offer(VisualizationChoice choice, PluginTrust trust) => new(choice.PluginId!, choice.Version!, trust,
            true, PluginWorkerStatus.Ready, [new(choice.ContributionId, PluginContributionKind.Visualization)],
            ActivationId: Guid.NewGuid(), Visualizations: [choice.ContributionId]);
    }
}
