using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Verifies the shared transport and seek slider on one playback session.</summary>
/// <remarks>2026-11-26: Exercise FR-PLAYER-001#ac-transport and TEST-PLAYER-002 against the approved shared player.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class SharedPlayerScreenTests
{
    private static readonly Guid Session = Guid.Parse("4da00000-0000-0000-0000-000000000021");
    private static readonly Guid First = Guid.Parse("4da00000-0000-0000-0000-000000000022");
    private static readonly Guid Next = Guid.Parse("4da00000-0000-0000-0000-000000000023");

    /// <summary>Proves that programmatic ticks, intermediate drag values and a stale track never send a seek.</summary>
    /// <remarks>2026-11-26: Run mock controls and intentional early-commit and retargeting failures before binding the native slider.</remarks>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("intermediate seek", "while the slider is being dragged")]
    [InlineData("retarget seek", "track that replaced the original")]
    [InlineData("production", null)]
    [Trait("Category", "Integration")]
    public async Task SeekSliderMatchesSharedTransport(string fixture, string? rejection)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var output = new ScriptedOutput();
            var router = new RequestDispatcher.Builder().RegisterCommand<Seek, PlaybackState>(output)
                .RegisterCommand<Transport, PlaybackState>(output).Build();
            var presentation = new PlaybackPresentation(Session);
            using var player = new PlaybackViewModel(new(router, new AvaloniaUiScheduler()), presentation);
            await player.ReceiveAsync(State(1, First, 31));
            var view = fixture == "production" ? BindProduction(player) : MakeMock(player, fixture);
            var window = new Window { Width = 900, Height = 220, Content = view.Root };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                async Task Verify()
                {
                    var slider = view.Slider();
                    Assert.Equal((31d, 244d), (slider.Value, slider.Maximum));
                    view.Begin();
                    slider.Value = 70;
                    slider.Value = 90;
                    Assert.True(output.Seeks.Count == 0, "Do not dispatch a seek while the slider is being dragged.");
                    await view.End();
                    Assert.Equal(new Seek(Session, First, TimeSpan.FromSeconds(90)), Assert.Single(output.Seeks));
                    await player.ReceiveAsync(State(3, First, 100));
                    Assert.Equal(100, slider.Value);
                    Assert.Single(output.Seeks);
                    view.Begin();
                    slider.Value = 160;
                    await player.ReceiveAsync(State(4, Next, 5));
                    await view.End();
                    Assert.True(output.Seeks.Count == 1, "Do not seek the track that replaced the original during the drag.");
                    Assert.Equal(5, slider.Value);
                    var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                    var action = Assert.Single(snapshot.Nodes, node => node.AutomationId == "Player.PlayPause" && node.IsVisible && node.IsEnabled);
                    var click = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = action.Id }, headers, deadline, token);
                    Assert.True(click.Succeeded, click.Message);
                    await Assert.IsAssignableFrom<Task>(player.PlayPauseCommand.ExecutionTask).WaitAsync(token);
                    Assert.Equal(new Transport(Session, TransportAction.Pause), Assert.Single(output.TransportActions));
                }

                if (rejection is null)
                    await Verify();
                else
                {
                    var failed = await Assert.ThrowsAnyAsync<XunitException>(Verify);
                    Assert.Contains(rejection, failed.Message, StringComparison.Ordinal);
                }
            }, token);
            return true;
        }, token);
    }

    /// <summary>Observes the same timeline and routed actions on the production playback bar.</summary>
    /// <remarks>2026-11-26: Bind the green seek fixtures to the actual Avalonia Slider for TEST-PLAYER-002.</remarks>
    private static Surface BindProduction(PlaybackViewModel player)
    {
        var bar = new PlaybackBar(player, _ => null);
        return new(bar, () => Assert.Single(bar.GetVisualDescendants().OfType<Slider>(),
            slider => AutomationProperties.GetAutomationId(slider) == "Player.Seek"), bar.BeginSeek, bar.EndSeekAsync);
    }

    private static Surface MakeMock(PlaybackViewModel player, string fixture)
    {
        var play = new Button { Content = "Play/pause", Command = player.PlayPauseCommand };
        AutomationProperties.SetAutomationId(play, "Player.PlayPause");
        var slider = new Slider { Minimum = 0, Maximum = 244, Value = 31 };
        Guid? track = null;
        var lastGesture = 0d;
        player.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(PlaybackViewModel.State) && player.State is { } state && track != state.ActiveTrackId)
                slider.Value = state.Position.TotalSeconds;
        };
        if (fixture == "intermediate seek")
            slider.ValueChanged += (_, _) =>
            {
                if (track is { } id)
                    player.CommitSeekCommand.Execute(new(id, TimeSpan.FromSeconds(slider.Value)));
            };
        return new(new StackPanel { Children = { play, slider } }, () => slider,
            () => track = player.State?.ActiveTrackId,
            async () =>
            {
                lastGesture = slider.Value;
                var target = fixture == "retarget seek" ? player.State?.ActiveTrackId : track;
                track = null;
                if (target is { } id && player.CommitSeekCommand.CanExecute(new(id, TimeSpan.FromSeconds(lastGesture))))
                    await player.CommitSeekCommand.ExecuteAsync(new(id, TimeSpan.FromSeconds(lastGesture)));
            });
    }

    private static PlaybackState State(long revision, Guid track, double seconds) => new(Session, revision, new(0, [], false),
        PlaybackCapabilities.Transport | PlaybackCapabilities.Seek, TransportStatus.Playing, track, TimeSpan.FromSeconds(seconds), TimeSpan.FromSeconds(244));

    private sealed record Surface(Control Root, Func<Slider> Slider, Action Begin, Func<Task> End);

    private sealed class ScriptedOutput : ICommandHandler<Seek, PlaybackState>, ICommandHandler<Transport, PlaybackState>
    {
        public List<Seek> Seeks { get; } = [];
        public List<Transport> TransportActions { get; } = [];

        public Task<Outcome<PlaybackState>> HandleAsync(Seek command, CommandContext context, CancellationToken token)
        {
            Seeks.Add(command);
            return Success(State(command.ActiveTrackId == First ? 2 : 5, command.ActiveTrackId, command.Position.TotalSeconds));
        }

        public Task<Outcome<PlaybackState>> HandleAsync(Transport command, CommandContext context, CancellationToken token)
        {
            TransportActions.Add(command);
            return Success(State(6, Next, 5) with { Status = TransportStatus.Paused });
        }

        private static Task<Outcome<PlaybackState>> Success(PlaybackState state) =>
            Task.FromResult<Outcome<PlaybackState>>(new Outcome<PlaybackState>.Success(state));
    }
}
