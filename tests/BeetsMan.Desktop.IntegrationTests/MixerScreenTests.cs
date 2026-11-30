using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Grpc.Core;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Verifies that the Mixer changes the requested deck and keeps the acknowledged output across both decks.</summary>
/// <remarks>2026-11-26: Exercise SCR14, STB04 and STB14 for FR-PLAYER-001#ac-transport, ac-mix and ac-fade.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class MixerScreenTests
{
    private static readonly Guid Session = new("d6120000-0000-0000-0000-000000000001");
    private static readonly Guid Harbor = new("d6120000-0000-0000-0000-000000000002");
    private static readonly Guid Current = new("d6120000-0000-0000-0000-000000000003");
    private const PlaybackCapabilities Supported = PlaybackCapabilities.Transport | PlaybackCapabilities.Seek | PlaybackCapabilities.Mixer | PlaybackCapabilities.Equalizer;

    /// <summary>Checks deck identity, normalized gain, fade feedback and the active engine's capabilities.</summary>
    /// <remarks>2026-11-26: Negative controls send a cue to A, an early gain, a delayed fader, or leave stale controls enabled.</remarks>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("wrong deck", "selected track on Deck B")]
    [InlineData("early gain", "finish moving the deck gain")]
    [InlineData("late fader", "manual takeover during movement")]
    [InlineData("stale engine", "disable the unsupported mixer")]
    [InlineData("production", null)]
    [Trait("Category", "Integration")]
    public async Task MixerPreservesBothDecksAndTakesOverAnActiveFade(string fixture, string? rejected)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var port = new MixerPort();
            var bus = new RequestDispatcher.Builder().RegisterCommand<CueDeck, PlaybackState>(port)
                .RegisterCommand<Transport, PlaybackState>(port).RegisterCommand<Seek, PlaybackState>(port)
                .RegisterCommand<SetMix, PlaybackState>(port).RegisterQuery<GetPreference, EffectivePreference>(port).Build();
            var services = new PresentationServices(bus, new AvaloniaUiScheduler());
            using var model = new PlaybackViewModel(services, new PlaybackPresentation(Session));
            using var settings = new SettingsViewModel(services, Guid.NewGuid());
            using var shell = new ShellViewModel(services, Guid.NewGuid());
            var driver = fixture == "production" ? BindProduction(model, settings, shell) : BindMock(model, settings, port, fixture);
            await model.ReceiveAsync(port.State);
            var window = new Window { Width = 1060, Height = 680, Content = driver.Root };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                Task Verify() => VerifyAsync(driver, model, settings, port, client, headers, deadline, token);
                if (rejected is null)
                    await Verify();
                else
                    Assert.Contains(rejected, (await Assert.ThrowsAnyAsync<XunitException>(Verify)).Message, StringComparison.Ordinal);
            }, token);
            return true;
        }, token);
    }

    /// <summary>Drives the actual Now Playing Mixer and observes each visible deck and master control.</summary>
    /// <remarks>2026-11-26: Bind the same SCR14 assertions to the rendered Avalonia controls.</remarks>
    private static Driver BindProduction(PlaybackViewModel model, SettingsViewModel settings, ShellViewModel shell)
    {
        CatalogRow? FindTrack(Guid id) => id == Harbor ? new(id, "Harbor Lights", [id], "Lena Vale") :
            id == Current ? new(id, "Low Current", [id], "Juniper Static") : null;
        var view = new NowPlayingView(model, shell, FindTrack, settings);
        T Find<T>(string id) where T : Control
        {
            view.UpdateLayout();
            return Assert.Single(view.GetVisualDescendants().OfType<T>(), control => AutomationProperties.GetAutomationId(control) == id);
        }
        string Read(string id) => Find<TextBlock>(id).Text!;
        string DeckText(DeckId deck, string property) => Read($"Player.Mixer.Deck.{deck}.{property}");
        PlaybackValueSlider Slider(string id) => Find<PlaybackValueSlider>(id);
        return new(view, (deck, id) =>
        {
            var choice = Find<ComboBox>($"Player.Mixer.Deck.{deck}.Track");
            choice.SelectedItem = Assert.Single(choice.Items, item => item?.ToString() == FindTrack(id)?.Title);
        }, deck => DeckText(deck, "Title"), deck => DeckText(deck, "Status"), deck => DeckText(deck, "Clock"),
            () => Read("Player.Mixer.FadeDuration"), () => Read("Player.Mixer.FadeStatus"), id => Slider(id).Value,
            id => Slider(id).Begin(), (id, value) => Slider(id).Value = value, id => Slider(id).EndAsync(),
            () => Find<Button>("SCR14.C01").IsEffectivelyEnabled, () => Slider("Player.Mixer.Crossfader").IsEffectivelyEnabled);
    }

    /// <summary>Checks exact requests and the controls' delivered state against the documented mixer paths.</summary>
    private static async Task VerifyAsync(Driver driver, PlaybackViewModel model, SettingsViewModel settings, MixerPort port,
        RemoteControl.RemoteControlClient client, Metadata headers, DateTime deadline, CancellationToken token)
    {
        async Task Click(string id)
        {
            var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
            var node = Assert.Single(tree.Nodes.Where(node => node.IsEnabled && node.IsVisible).Select(node => (node.AutomationId, node.Id)), entry => entry.AutomationId == id);
            var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
            Assert.True(result.Succeeded, result.Message);
        }
        async Task WaitFor(Func<bool> condition)
        {
            for (var attempt = 0; attempt < 40 && !condition(); attempt++)
                await Task.Delay(10, token);
        }
        Task Wait(Task? task) => Assert.IsAssignableFrom<Task>(task).WaitAsync(token);

        await Click("Player.NowPlaying.Mixer");
        await Wait(settings.RefreshPreferenceCommand.ExecutionTask);
        Assert.Equal(new GetPreference(PlaybackPreferences.AutomaticFadeDuration), Assert.Single(port.Reads));
        Assert.Equal("4 s", driver.Duration());
        Assert.Equal("Harbor Lights", driver.Title(DeckId.A));
        Assert.Equal("Playing", driver.Status(DeckId.A));
        Assert.Equal("Empty", driver.Status(DeckId.B));
        driver.Select(DeckId.B, Current);
        await Click("SCR14.C01");
        await Wait(model.CueDeckCommand.ExecutionTask);
        Assert.True(Assert.Single(port.Writes) is CueDeck { SessionId: var id, DeckId: DeckId.B, TrackId: var track } && id == Session && track == Current,
            "Cue the selected track on Deck B.");
        Assert.Equal("Low Current", driver.Title(DeckId.B));
        Assert.Equal("Cued", driver.Status(DeckId.B));

        await Click("Player.Mixer.Deck.B.Transport");
        await WaitFor(() => model.State?.Decks[1].Status == TransportStatus.Playing);
        Assert.Equal(new Transport(Session, TransportAction.TogglePlayPause, DeckId.B), port.Writes.Last());
        Assert.Equal("Playing", driver.Status(DeckId.B));
        Assert.Equal("Playing", driver.Status(DeckId.A));
        await Click("Player.Mixer.Deck.B.Transport");
        await WaitFor(() => model.State?.Decks[1].Status == TransportStatus.Paused);
        Assert.Equal(new Transport(Session, TransportAction.TogglePlayPause, DeckId.B), port.Writes.Last());
        Assert.Equal("Paused", driver.Status(DeckId.B));
        await Click("Player.Mixer.Deck.B.SeekStart");
        await Wait(model.CommitSeekCommand.ExecutionTask);
        Assert.Equal(new Seek(Session, Current, TimeSpan.Zero, DeckId.B), port.Writes.Last());
        Assert.Equal("0:00 / 3:43", driver.Clock(DeckId.B));

        var beforeGain = port.Writes.Count;
        driver.Begin("Player.Mixer.Deck.B.Gain");
        driver.Change("Player.Mixer.Deck.B.Gain", 63);
        Assert.True(port.Writes.Count == beforeGain, "Must finish moving the deck gain before sending.");
        await driver.Finish("Player.Mixer.Deck.B.Gain");
        Assert.Equal(new SetMix(Session, new MixEdit.DeckGain(DeckId.B, 0.63)), port.Writes.Last());
        Assert.Equal(100, driver.Slider("Player.Mixer.Deck.A.Gain"));
        Assert.Equal(63, driver.Slider("Player.Mixer.Deck.B.Gain"));

        await Click("SCR14.C02");
        await Wait(model.ToggleAutoFadeCommand.ExecutionTask);
        Assert.Equal(new SetMix(Session, new MixEdit.AutoFadeEnabled(true)), port.Writes.Last());
        Assert.Equal("Auto-fade on", driver.Fade());
        await model.ReceiveAsync(port.ReportFade(0.22));
        Assert.Equal("Auto-fade active", driver.Fade());
        Assert.Equal(22, driver.Slider("Player.Mixer.Crossfader"));
        driver.Begin("Player.Mixer.Crossfader");
        driver.Change("Player.Mixer.Crossfader", 71);
        await WaitFor(() => port.Writes.Last() is SetMix { Edit: MixEdit.CrossfaderPosition });
        Assert.True(port.Writes.Last() is SetMix { SessionId: var outputSession, Edit: MixEdit.CrossfaderPosition { Position: 0.71 } } && outputSession == Session,
            "The crossfader requires manual takeover during movement.");
        await Wait(model.MoveCrossfaderCommand.ExecutionTask);
        await driver.Finish("Player.Mixer.Crossfader");
        Assert.Equal("Auto-fade on", driver.Fade());
        Assert.Equal(71, driver.Slider("Player.Mixer.Crossfader"));

        await model.ReceiveAsync(port.ReportFailure());
        Assert.Equal("Playing", driver.Status(DeckId.A));
        Assert.Contains("read-error", driver.Status(DeckId.B), StringComparison.Ordinal);
        Assert.Equal(0, driver.Slider("Player.Mixer.Crossfader"));
        await model.ReceiveAsync(port.State with { Revision = port.State.Revision + 1, Capabilities = PlaybackCapabilities.Transport });
        Assert.True(!driver.CueEnabled() && !driver.FaderEnabled(), "The engine change must disable the unsupported mixer.");
    }

    /// <summary>Emulates the independently specified controls and supplies deliberately incorrect variants.</summary>
    private static Driver BindMock(PlaybackViewModel model, SettingsViewModel settings, MixerPort port, string fixture)
    {
        var root = new StackPanel();
        Guid selected = Guid.Empty;
        double gain = 0;
        var fader = 0d;
        Button Action(string id, Func<Task> execute)
        {
            var button = new Button { Content = id };
            AutomationProperties.SetAutomationId(button, id);
            button.Click += async (_, _) => await execute();
            root.Children.Add(button);
            return button;
        }
        DeckState Deck(DeckId id) => model.State!.Decks[(int)id];
        Task Gain() => model.SetDeckGainCommand.ExecuteAsync(new(DeckId.B, gain / 100));
        Task Fade() => model.MoveCrossfaderCommand.ExecuteAsync(fader / 100);
        Action("Player.NowPlaying.Mixer", () => settings.RefreshPreferenceCommand.ExecuteAsync(PlaybackPreferences.AutomaticFadeDuration));
        Action("SCR14.C01", () => model.CueDeckCommand.ExecuteAsync(new(fixture == "wrong deck" ? DeckId.A : DeckId.B, selected)));
        Action("Player.Mixer.Deck.B.Transport", async () => await model.ReceiveAsync(port.Toggle(DeckId.B)));
        Action("Player.Mixer.Deck.B.SeekStart", () => model.CommitSeekCommand.ExecuteAsync(new(Current, TimeSpan.Zero, DeckId.B)));
        Action("SCR14.C02", () => model.ToggleAutoFadeCommand.ExecuteAsync(model.State!.Output?.AutoFadeEnabled != true));
        return new(root, (deck, id) => selected = id, deck => Deck(deck).TrackId == Harbor ? "Harbor Lights" : "Low Current",
            deck => Deck(deck).ErrorCode ?? (Deck(deck).TrackId is null ? "Empty" : Deck(deck).Status == TransportStatus.Stopped ? "Cued" : Deck(deck).Status.ToString()),
            _ => $"{Deck(DeckId.B).Position:m\\:ss} / 3:43", () => ((PreferenceValue.Duration)settings.Preference!.Value).Value.TotalSeconds + " s",
            () => model.State!.Output is { FadeActive: true } ? "Auto-fade active" : "Auto-fade on",
            id => id.EndsWith("Crossfader", StringComparison.Ordinal) ? model.State!.Output!.CrossfaderPosition * 100 :
                Deck(id.Contains(".B.", StringComparison.Ordinal) ? DeckId.B : DeckId.A).Gain * 100,
            _ => { }, (id, value) =>
            {
                if (id.EndsWith("Crossfader", StringComparison.Ordinal))
                {
                    fader = value;
                    if (fixture != "late fader") _ = Fade();
                }
                else
                {
                    gain = value;
                    if (fixture == "early gain") _ = Gain();
                }
            }, id => id.EndsWith("Crossfader", StringComparison.Ordinal) ? fixture == "late fader" ? Fade() : Task.CompletedTask : Gain(),
            () => fixture == "stale engine" || model.CueDeckCommand.CanExecute(new DeckCue(DeckId.B, Current)),
            () => fixture == "stale engine" || model.MoveCrossfaderCommand.CanExecute(0.5));
    }

    private sealed record Driver(Control Root, Action<DeckId, Guid> Select, Func<DeckId, string> Title, Func<DeckId, string> Status,
        Func<DeckId, string> Clock, Func<string> Duration, Func<string> Fade, Func<string, double> Slider, Action<string> Begin,
        Action<string, double> Change, Func<string, Task> Finish, Func<bool> CueEnabled, Func<bool> FaderEnabled);

    /// <summary>Produces controlled facts and outcomes at the existing typed request boundary.</summary>
    private sealed class MixerPort : ICommandHandler<CueDeck, PlaybackState>, ICommandHandler<Transport, PlaybackState>, ICommandHandler<Seek, PlaybackState>,
        ICommandHandler<SetMix, PlaybackState>, IQueryHandler<GetPreference, EffectivePreference>
    {
        internal List<object> Writes { get; } = [];
        internal List<GetPreference> Reads { get; } = [];
        internal PlaybackState State { get; private set; } = new(Session, 1, new QueueSnapshot(1,
            [new(Guid.NewGuid(), Harbor), new(Guid.NewGuid(), Current)], false), Supported, TransportStatus.Playing, Harbor, TimeSpan.FromSeconds(102),
            TimeSpan.FromSeconds(266), [new(DeckId.A, Harbor, TimeSpan.FromSeconds(102), TimeSpan.FromSeconds(266), TransportStatus.Playing, true, 1),
                new(DeckId.B, null, TimeSpan.Zero, null, TransportStatus.Stopped, false, 1)], new(1, 0, false, false, PlaybackMixSettings.Default.EqualizerBands, false));

        public Task<Outcome<EffectivePreference>> HandleAsync(GetPreference query, RequestContext context, CancellationToken token)
        {
            Reads.Add(query);
            return Task.FromResult<Outcome<EffectivePreference>>(new Outcome<EffectivePreference>.Success(new(query.Key,
                new PreferenceValue.Duration(TimeSpan.FromSeconds(4)), PreferenceSource.LocalOverride, 5, true, false)));
        }

        public Task<Outcome<PlaybackState>> HandleAsync(CueDeck command, CommandContext context, CancellationToken token) => Record(command,
            Replace(command.DeckId, deck => deck with { TrackId = command.TrackId, Ready = true, Status = TransportStatus.Stopped, Position = TimeSpan.Zero, Duration = TimeSpan.FromSeconds(223) }));

        public Task<Outcome<PlaybackState>> HandleAsync(Transport command, CommandContext context, CancellationToken token) =>
            Record(command, TransportSnapshot(command.DeckId!.Value));

        public Task<Outcome<PlaybackState>> HandleAsync(Seek command, CommandContext context, CancellationToken token) =>
            Record(command, Replace(command.DeckId!.Value, deck => deck with { Position = command.Position }));

        public Task<Outcome<PlaybackState>> HandleAsync(SetMix command, CommandContext context, CancellationToken token) => Record(command, command.Edit switch
        {
            MixEdit.DeckGain change => Replace(change.DeckId, deck => deck with { Gain = change.Gain }),
            MixEdit.CrossfaderPosition change => State with { Output = State.Output! with { CrossfaderPosition = change.Position, FadeActive = false } },
            MixEdit.AutoFadeEnabled change => State with { Output = State.Output! with { AutoFadeEnabled = change.Enabled } },
            _ => throw new InvalidOperationException("Unexpected mix request.")
        });

        internal PlaybackState Toggle(DeckId id)
        {
            Writes.Add(new Transport(Session, TransportAction.TogglePlayPause, id));
            return Accept(TransportSnapshot(id));
        }

        internal PlaybackState ReportFade(double position) => Accept(State with { Output = State.Output! with { CrossfaderPosition = position, FadeActive = true } });

        internal PlaybackState ReportFailure() => Accept(Replace(DeckId.B, deck => deck with { Ready = false, Status = TransportStatus.Stopped, ErrorCode = "read-error" }) with
            { Output = State.Output! with { CrossfaderPosition = 0, FadeActive = false, FadeErrorCode = "read-error" } });

        private PlaybackState TransportSnapshot(DeckId id) => Replace(id, deck => deck with
        {
            Status = deck.Status == TransportStatus.Playing ? TransportStatus.Paused : TransportStatus.Playing,
            Position = TimeSpan.FromSeconds(17)
        });

        private PlaybackState Replace(DeckId id, Func<DeckState, DeckState> edit) => State with { Decks = State.Decks.SetItem((int)id, edit(State.Decks[(int)id])) };

        private Task<Outcome<PlaybackState>> Record(object command, PlaybackState result)
        {
            Writes.Add(command);
            return Task.FromResult<Outcome<PlaybackState>>(new Outcome<PlaybackState>.Success(Accept(result)));
        }

        private PlaybackState Accept(PlaybackState candidate) => State = candidate with { Revision = State.Revision + 1 };
    }
}
