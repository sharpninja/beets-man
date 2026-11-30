using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.VisualTree;
using Avalonia.Controls.Primitives;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Grpc.Core;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises SCR12 playback policies and output gain on the shared playback session.</summary>
/// <remarks>2026-11-26: Bind FR-PLAYER-001#ac-transport and STB04 through Now Playing and its existing Toolkit commands.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class NowPlayingScreenTests
{
    private static readonly Guid WindowId = Guid.Parse("d6100000-0000-0000-0000-000000000001");
    private static readonly Guid SessionId = Guid.Parse("d6100000-0000-0000-0000-000000000002");
    private static readonly Guid TrackA = Guid.Parse("d6100000-0000-0000-0000-000000000003");
    private static readonly Guid TrackB = Guid.Parse("d6100000-0000-0000-0000-000000000004");
    private static readonly Guid ActiveEntry = Guid.Parse("d6100000-0000-0000-0000-000000000005");
    private const PlaybackCapabilities Capabilities = PlaybackCapabilities.Transport | PlaybackCapabilities.Seek | PlaybackCapabilities.Volume;

    /// <summary>Verifies the explicit policies, the volume gesture, and capability-based availability.</summary>
    /// <remarks>2026-11-26: Reject the wrong repeat order, early volume writes, and leaving unsupported gain editable.</remarks>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("production", null)]
    [InlineData("wrong repeat", "cycle Off, All, One, Off")]
    [InlineData("deferred gain", "apply while the volume gesture is active")]
    [InlineData("unsupported gain", "unavailable volume must be disabled")]
    [Trait("Category", "Integration")]
    public async Task NowPlayingPublishesAcceptedControls(string fixture, string? rejected)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var port = new PlayerPort();
            var routes = new RequestDispatcher.Builder()
                .RegisterQuery<BrowseCatalog, CatalogPage>(port)
                .RegisterCommand<NavigateWorkspace, ShellState>(port)
                .RegisterCommand<SetQueuePlaybackOptions, PlaybackState>(port)
                .RegisterCommand<SetMix, PlaybackState>(port).Build();
            var services = new PresentationServices(routes, new AvaloniaUiScheduler());
            var playback = new PlaybackPresentation(SessionId);
            using var model = new PlaybackViewModel(services, playback);
            using var shell = new ShellViewModel(services, WindowId, PlayerPort.InitialShell);
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            var driver = fixture == "production" ? BindProduction(model, shell, library, draft) : BindMock(model, shell, fixture);
            await library.BrowseCommand.ExecuteAsync(new(CatalogCategory.Tracks, new(), new(CatalogSortKey.TrackNumber)));
            await model.ReceiveAsync(port.State);
            var window = new Window { Content = driver.Root, Width = 1060, Height = 660 };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                Task Check() => ObserveAsync(driver, model, shell, port, client, headers, deadline, token);
                if (rejected is null)
                    await Check();
                else
                {
                    var error = await Assert.ThrowsAnyAsync<XunitException>(Check);
                    Assert.Contains(rejected, error.Message, StringComparison.Ordinal);
                }
            }, token);
            return true;
        }, token);
    }

    /// <summary>Observes the actual Now Playing surface and the unchanged shared transport underneath it.</summary>
    /// <remarks>2026-11-26: Bind mock-gated behavior to the production controls for SCR12.</remarks>
    private static Driver BindProduction(PlaybackViewModel model, ShellViewModel shell, LibraryViewModel library, PlaylistDraftViewModel draft)
    {
        var view = new LibraryView(library, draft, shell: shell, player: model);
        T Find<T>(string id) where T : Control
        {
            view.UpdateLayout();
            return Assert.Single(view.GetVisualDescendants().OfType<T>(), control => AutomationProperties.GetAutomationId(control) == id);
        }
        PlaybackValueSlider Volume() => Find<PlaybackValueSlider>("Player.NowPlaying.Volume");
        return new(view, () => Find<NowPlayingView>("NowPlaying.Workspace").IsEffectivelyVisible,
            () => Find<TextBlock>("Player.NowPlaying.Title").Text!, () => Find<TextBlock>("Player.NowPlaying.UpNext").Text!,
            () => Find<Slider>("Player.Seek").IsEffectivelyVisible,
            () => Find<ToggleButton>("Player.NowPlaying.Shuffle").IsChecked == true,
            () => AutomationProperties.GetName(Find<ToggleButton>("Player.NowPlaying.Repeat"))!,
            () => Volume().Value, () => Volume().IsEnabled, () => Volume().Begin(), value => Volume().Value = value, () => Volume().EndAsync());
    }

    /// <summary>Checks typed requests and visible state without using OS keyboard or mouse input.</summary>
    private static async Task ObserveAsync(Driver driver, PlaybackViewModel model, ShellViewModel shell, PlayerPort port,
        RemoteControl.RemoteControlClient client, Metadata headers, DateTime deadline, CancellationToken token)
    {
        async Task Click(string id)
        {
            var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
            var node = Assert.Single(tree.Nodes.Where(node => node.IsEnabled && node.IsVisible).Select(node => (node.AutomationId, node.Id)), item => item.AutomationId == id);
            var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
            Assert.True(result.Succeeded, result.Message);
        }
        await Click("Workspace.NowPlaying");
        await Assert.IsAssignableFrom<Task>(shell.NavigateCommand.ExecutionTask).WaitAsync(token);
        Assert.Equal(new NavigateWorkspace(WindowId, new(Workspace.NowPlaying)), Assert.Single(port.Navigation));
        Assert.True(driver.IsOpen());
        Assert.Equal("Harbor Lights", driver.Title());
        Assert.Equal("Night Crossing", driver.UpNext());
        Assert.True(driver.SharedSeekVisible());
        Assert.Equal(72, driver.Gain());
        Assert.False(driver.Shuffle());
        Assert.Equal("Repeat off", driver.RepeatCaption());
        await Click("Player.NowPlaying.Shuffle");
        await Assert.IsAssignableFrom<Task>(model.SetShuffleCommand.ExecutionTask).WaitAsync(token);
        Assert.Equal(new SetQueuePlaybackOptions(SessionId, new QueuePlaybackEdit.Shuffle(true)), Assert.Single(port.Options));
        Assert.True(driver.Shuffle());

        foreach (var (mode, label) in new[] { (RepeatMode.All, "Repeat all"), (RepeatMode.One, "Repeat one"), (RepeatMode.Off, "Repeat off") })
        {
            await Click("Player.NowPlaying.Repeat");
            await Assert.IsAssignableFrom<Task>(model.SetRepeatCommand.ExecutionTask).WaitAsync(token);
            Assert.True(port.Options.Last() == new SetQueuePlaybackOptions(SessionId, new QueuePlaybackEdit.Repeat(mode)),
                "Repeat must cycle Off, All, One, Off using the accepted state.");
            Assert.Equal(label, driver.RepeatCaption());
        }

        driver.BeginVolume();
        driver.ChangeVolume(50);
        if (model.SetVolumeCommand.ExecutionTask is { } firstGain)
            await firstGain.WaitAsync(token);
        Assert.True(port.Gains.SequenceEqual([new SetMix(SessionId, new MixEdit.MasterGain(0.50))]),
            "The first adjustment must apply while the volume gesture is active.");
        driver.ChangeVolume(34);
        await model.SetVolumeCommand.ExecutionTask!.WaitAsync(token);
        Assert.Equal(new SetMix(SessionId, new MixEdit.MasterGain(0.34)), port.Gains.Last());
        await driver.EndVolume();
        Assert.Equal(2, port.Gains.Count);
        Assert.Equal(34, driver.Gain());
        await model.ReceiveAsync(port.State with { Revision = port.State.Revision + 1, Capabilities = Capabilities & ~PlaybackCapabilities.Volume });
        Assert.True(!driver.GainEnabled(), "An unavailable volume must be disabled.");
        Assert.Equal(2, port.Gains.Count);
    }

    /// <summary>Drives the independently authored UI behavior and deliberately wrong controls.</summary>
    private static Driver BindMock(PlaybackViewModel model, ShellViewModel shell, string fixture)
    {
        Button Action(string id, Func<Task> execute)
        {
            var button = new Button { Content = id };
            AutomationProperties.SetAutomationId(button, id);
            button.Click += async (_, _) => await execute();
            return button;
        }
        var volume = 72d;
        Task SetVolume() => model.SetVolumeCommand.ExecuteAsync(volume / 100);
        var view = new StackPanel { Children =
            {
                Action("Workspace.NowPlaying", () => shell.NavigateCommand.ExecuteAsync(new(Workspace.NowPlaying))),
                Action("Player.NowPlaying.Shuffle", () => model.SetShuffleCommand.ExecuteAsync(model.State?.Queue.Shuffle != true)),
                Action("Player.NowPlaying.Repeat", () => model.SetRepeatCommand.ExecuteAsync(fixture == "wrong repeat" ? RepeatMode.One :
                    model.State?.Queue.Repeat switch { RepeatMode.All => RepeatMode.One, RepeatMode.One => RepeatMode.Off, _ => RepeatMode.All }))
            } };
        return new(view, () => shell.State?.Route.Workspace == Workspace.NowPlaying, () => "Harbor Lights", () => "Night Crossing", () => true,
            () => model.State?.Queue.Shuffle == true,
            () => model.State?.Queue.Repeat switch { RepeatMode.All => "Repeat all", RepeatMode.One => "Repeat one", _ => "Repeat off" },
            () => volume, () => fixture == "unsupported gain" || model.SetVolumeCommand.CanExecute(volume / 100), () => { }, next =>
            {
                volume = next;
                if (fixture != "deferred gain")
                    model.SetVolumeCommand.Execute(volume / 100);
            }, fixture == "deferred gain" ? SetVolume : () => Task.CompletedTask);
    }

    private sealed record Driver(Control Root, Func<bool> IsOpen, Func<string> Title, Func<string> UpNext, Func<bool> SharedSeekVisible,
        Func<bool> Shuffle, Func<string> RepeatCaption, Func<double> Gain, Func<bool> GainEnabled, Action BeginVolume,
        Action<double> ChangeVolume, Func<Task> EndVolume);

    /// <summary>Pins the expected catalog and returns accepted playback state for the same session.</summary>
    private sealed class PlayerPort : IQueryHandler<BrowseCatalog, CatalogPage>, ICommandHandler<NavigateWorkspace, ShellState>,
        ICommandHandler<SetQueuePlaybackOptions, PlaybackState>, ICommandHandler<SetMix, PlaybackState>
    {
        internal static ShellState InitialShell { get; } = new(WindowId, 1, new(Workspace.Library), PresentationMode.Normal, PresentationMode.Normal, SessionId, []);
        internal List<NavigateWorkspace> Navigation { get; } = [];
        internal List<SetQueuePlaybackOptions> Options { get; } = [];
        internal List<SetMix> Gains { get; } = [];
        internal PlaybackState State { get; private set; } = new(SessionId, 1,
            new QueueSnapshot(1, [new(ActiveEntry, TrackA), new(Guid.NewGuid(), TrackB)], false), Capabilities,
            TransportStatus.Playing, TrackA, TimeSpan.FromSeconds(42), TimeSpan.FromSeconds(244),
            [new(DeckId.A, TrackA, TimeSpan.FromSeconds(42), TimeSpan.FromSeconds(244), TransportStatus.Playing, true, 1)],
            new MasterOutput(0.72, 0, false, false, [], false), ActiveEntry);

        public Task<Outcome<CatalogPage>> HandleAsync(BrowseCatalog query, RequestContext context, CancellationToken token) =>
            Good(new CatalogPage(query.Category, query.Filter, query.Sort, 1,
                [new(TrackA, "Harbor Lights", [TrackA], "Lena Vale", "Northern Lines"), new(TrackB, "Night Crossing", [TrackB], "Lena Vale")]));

        public Task<Outcome<ShellState>> HandleAsync(NavigateWorkspace command, CommandContext context, CancellationToken token)
        {
            Navigation.Add(command);
            return Good(InitialShell with { Route = command.Route, Revision = 1 + Navigation.Count });
        }

        public Task<Outcome<PlaybackState>> HandleAsync(SetQueuePlaybackOptions command, CommandContext context, CancellationToken token)
        {
            Options.Add(command);
            var queue = command.Edit switch
            {
                QueuePlaybackEdit.Shuffle shuffle => State.Queue with { Shuffle = shuffle.Enabled },
                QueuePlaybackEdit.Repeat repeat => State.Queue with { Repeat = repeat.Mode },
                _ => throw new InvalidOperationException("Unexpected queue policy.")
            };
            State = State with { Queue = queue, Revision = State.Revision + 1 };
            return Good(State);
        }

        public Task<Outcome<PlaybackState>> HandleAsync(SetMix command, CommandContext context, CancellationToken token)
        {
            Gains.Add(command);
            var gain = Assert.IsType<MixEdit.MasterGain>(command.Edit).Gain;
            State = State with { Output = State.Output! with { Gain = gain }, Revision = State.Revision + 1 };
            return Good(State);
        }

        private static Task<Outcome<T>> Good<T>(T value) => Task.FromResult<Outcome<T>>(new Outcome<T>.Success(value));
    }
}
