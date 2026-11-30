using System.Collections.Immutable;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Grpc.Core;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises the ten-band master equalizer and bypass from SCR15.</summary>
/// <remarks>2026-11-26: Verify FR-PLAYER-001#ac-mix and STB04 through the existing EQ commands.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class EqualizerScreenTests
{
    private static readonly Guid SessionId = Guid.Parse("d6110000-0000-0000-0000-000000000001");
    private static readonly ImmutableArray<double> AppliedBands = [0, 0, 0, 0, 0, -4, 0, 0, 0, 7];

    /// <summary>Checks live band edits, independent bypass, and flat reset.</summary>
    /// <remarks>2026-11-26: Reject deferred edits and incorrect frequencies for FR-PLAYER-001#ac-mix.</remarks>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("production", null)]
    [InlineData("wrong frequency", "keep the frequency order")]
    [InlineData("deferred bands", "apply as the band changes")]
    [Trait("Category", "Integration")]
    public async Task EqualizerAppliesBandChangesLiveAndPreservesBandOrder(string fixture, string? rejected)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var port = new EqualizerPort();
            var bus = new RequestDispatcher.Builder().RegisterCommand<SetEqualizer, PlaybackState>(port).Build();
            var services = new PresentationServices(bus, new AvaloniaUiScheduler());
            using var model = new PlaybackViewModel(services, new PlaybackPresentation(SessionId));
            using var shell = new ShellViewModel(services, Guid.NewGuid());
            var driver = fixture == "production" ? BindProduction(model, shell) : BindMock(model, fixture);
            await model.ReceiveAsync(port.State);
            var window = new Window { Content = driver.Root, Width = 1060, Height = 670 };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                Task Check() => VerifyAsync(driver, model, port, client, headers, deadline, token);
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

    /// <summary>Observes the actual EQ dialog, band positions and acknowledged bypass switch.</summary>
    /// <remarks>2026-11-26: Bind the SCR15 harness to the production control tree.</remarks>
    private static Driver BindProduction(PlaybackViewModel model, ShellViewModel shell)
    {
        var view = new NowPlayingView(model, shell, _ => null);
        T Find<T>(string id) where T : Control
        {
            view.UpdateLayout();
            return Assert.Single(view.GetVisualDescendants().OfType<T>(), control => AutomationProperties.GetAutomationId(control) == id);
        }
        Slider Band(int index) => Find<Slider>($"Player.Equalizer.Band.{index}");
        return new(view, () => Find<Border>("Player.Equalizer.Dialog").IsEffectivelyVisible,
            () => Enumerable.Range(0, 10).Select(Band), () => Find<ToggleSwitch>("Player.Equalizer.Bypass").IsChecked == true,
            (index, value) => Band(index).Value = value);
    }

    /// <summary>Shares assertions about the EQ controls and requests between the mock and production bindings.</summary>
    private static async Task VerifyAsync(Driver driver, PlaybackViewModel model, EqualizerPort port,
        RemoteControl.RemoteControlClient client, Metadata headers, DateTime deadline, CancellationToken token)
    {
        async Task Click(string id)
        {
            var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
            var control = Assert.Single(snapshot.Nodes.Where(node => node.IsEnabled && node.IsVisible).Select(node => (node.AutomationId, node.Id)), entry => entry.AutomationId == id);
            var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = control.Id }, headers, deadline, token);
            Assert.True(result.Succeeded, result.Message);
        }
        await Click("Player.NowPlaying.Equalizer");
        Assert.True(driver.Open());
        Assert.Equal(10, driver.Bands().Count());
        Assert.All(driver.Bands(), band => Assert.Equal((-12d, 12d, 0d), (band.Minimum, band.Maximum, band.Value)));
        driver.Change(9, 7);
        if (model.ApplyEqualizerCommand.ExecutionTask is { } first)
            await first.WaitAsync(token);
        Assert.True(port.Sends.Count == 1, "The equalizer must apply as the band changes.");
        Assert.True(port.Sends[0] is { Edit: EqualizerEdit.ApplyBands firstBand } &&
            firstBand.Bands.SequenceEqual([0d, 0, 0, 0, 0, 0, 0, 0, 0, 7]), "The master EQ must keep the frequency order.");
        driver.Change(5, -4);
        await Assert.IsAssignableFrom<Task>(model.ApplyEqualizerCommand.ExecutionTask).WaitAsync(token);
        Assert.True(port.Sends.Count == 2 && port.Sends[1] is { SessionId: var id, Edit: EqualizerEdit.ApplyBands sent } &&
            id == SessionId && sent.Bands.SequenceEqual(AppliedBands), "The master EQ must keep the frequency order during live edits.");
        Assert.Equal(AppliedBands, driver.Bands().Select(band => band.Value));

        await Click("Player.Equalizer.Bypass");
        await Assert.IsAssignableFrom<Task>(model.SetEqBypassCommand.ExecutionTask).WaitAsync(token);
        Assert.Equal(new SetEqualizer(SessionId, new EqualizerEdit.Bypass(true)), port.Sends.Last());
        Assert.True(driver.Bypass());
        Assert.Equal(AppliedBands, driver.Bands().Select(band => band.Value));
        await Click("SCR15.C02");
        await Assert.IsAssignableFrom<Task>(model.ResetEqualizerCommand.ExecutionTask).WaitAsync(token);
        Assert.Equal(new SetEqualizer(SessionId, new EqualizerEdit.ResetBands()), port.Sends.Last());
        Assert.True(driver.Bypass());
        Assert.All(driver.Bands(), band => Assert.Equal(0, band.Value));
        await Click("Player.Equalizer.Close");
        Assert.False(driver.Open());
        Assert.Equal(4, port.Sends.Count);
    }

    private static Driver BindMock(PlaybackViewModel model, string fixture)
    {
        Button Action(string id, Func<Task> run)
        {
            var button = new Button { Content = id };
            AutomationProperties.SetAutomationId(button, id);
            button.Click += async (_, _) => await run();
            return button;
        }
        var open = false;
        var bands = Enumerable.Range(0, 10).Select(_ => new Slider { Minimum = -12, Maximum = 12 }).ToArray();
        Task Apply() => model.ApplyEqualizerCommand.ExecuteAsync([.. bands.Select(band => band.Value)]);
        var root = new StackPanel { Children =
            {
                Action("Player.NowPlaying.Equalizer", () => { open = true; return Task.CompletedTask; }),
                Action("Player.Equalizer.Bypass", () => model.SetEqBypassCommand.ExecuteAsync(model.State?.Output?.EqualizerBypassed != true)),
                Action("SCR15.C02", () => model.ResetEqualizerCommand.ExecuteAsync(null)),
                Action("Player.Equalizer.Close", () => { open = false; return Task.CompletedTask; })
            } };
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(PlaybackViewModel.State) || model.State?.Output is not { } output)
                return;
            for (var index = 0; index < bands.Length; index++)
                bands[index].Value = output.EqualizerBands[index];
        };
        return new(root, () => open, () => bands, () => model.State?.Output?.EqualizerBypassed == true, (index, value) =>
        {
            bands[fixture == "wrong frequency" && index == 9 ? 8 : index].Value = value;
            if (fixture != "deferred bands")
                _ = Apply();
        });
    }

    private sealed record Driver(Control Root, Func<bool> Open, Func<IEnumerable<Slider>> Bands, Func<bool> Bypass, Action<int, double> Change);

    /// <summary>Applies each typed EQ request to an isolated scripted snapshot.</summary>
    private sealed class EqualizerPort : ICommandHandler<SetEqualizer, PlaybackState>
    {
        internal List<SetEqualizer> Sends { get; } = [];
        internal PlaybackState State { get; private set; } = new(SessionId, 1, new QueueSnapshot(1, [], false),
            PlaybackCapabilities.Transport | PlaybackCapabilities.Equalizer, TransportStatus.Stopped,
            Output: new MasterOutput(1, 0, false, false, PlaybackMixSettings.Default.EqualizerBands, false));

        public Task<Outcome<PlaybackState>> HandleAsync(SetEqualizer command, CommandContext context, CancellationToken token)
        {
            Sends.Add(command);
            var output = State.Output!;
            State = State with { Revision = State.Revision + 1, Output = command.Edit switch
            {
                EqualizerEdit.ApplyBands applied => output with { EqualizerBands = applied.Bands },
                EqualizerEdit.Bypass bypass => output with { EqualizerBypassed = bypass.Enabled },
                EqualizerEdit.ResetBands => output with { EqualizerBands = PlaybackMixSettings.Default.EqualizerBands },
                _ => throw new InvalidOperationException("Unexpected EQ command.")
            } };
            return Task.FromResult<Outcome<PlaybackState>>(new Outcome<PlaybackState>.Success(State));
        }
    }
}
