using System.Collections.Immutable;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Extensions;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Verifies that the approved SCR12 waveform comes from the current audio session.</summary>
/// <remarks>2026-11-27: Exercise STB03-6 and its visible playback state for FR-PLAYER-001#ac-transport, FR-PLUGINS-001#ac-visualize, and TEST-PLAYER-002.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class NowPlayingWaveformScreenTests
{
    private static readonly Guid Harbor = new("03120000-0000-0000-0000-000000000001");
    private static readonly Guid Night = new("03120000-0000-0000-0000-000000000002");
    private static readonly Guid HarborEntry = new("03120000-0000-0000-0000-000000000003");
    private static readonly Guid NightEntry = new("03120000-0000-0000-0000-000000000004");
    private static readonly ImmutableArray<float> HarborFrame = [.. Enumerable.Range(0, PlaybackVisualizationFrame.WaveformPoints)
        .Select(index => (float)Math.Sin(index * Math.PI / 8) * 0.65f)];
    private static readonly ImmutableArray<float> NightFrame = [.. HarborFrame.Select(value => -value * 0.75f)];

    /// <summary>Checks exact incoming samples and discards old frames at the playback and view boundaries.</summary>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("read while hidden", "A hidden view must not query audio")]
    [InlineData("substitute values", "Now Playing must draw the current audio samples")]
    [InlineData("stale frame", "The old track frame must not reappear")]
    [InlineData("production", null)]
    [Trait("Category", "Integration")]
    public async Task ShowsFreshWaveformForTheVisiblePlaybackContext(string fixture, string? rejected)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch<bool>(async () =>
        {
            var sessionId = Guid.NewGuid();
            var port = new WaveformPort(sessionId);
            var dispatcher = new RequestDispatcher.Builder().RegisterQuery<GetVisualizationPreview, VisualizationState>(port).Build();
            var services = new PresentationServices(dispatcher, new AvaloniaUiScheduler());
            var playback = new PlaybackPresentation(sessionId);
            using var player = new PlaybackViewModel(services, playback);
            var initial = new PlaybackState(sessionId, 1, new(1, [new(HarborEntry, Harbor), new(NightEntry, Night)], false),
                PlaybackCapabilities.Transport | PlaybackCapabilities.Seek | PlaybackCapabilities.Visualization,
                TransportStatus.Playing, Harbor, Duration: TimeSpan.FromMinutes(4), ActiveQueueEntryId: HarborEntry);
            playback.Apply(initial);
            var shellState = new ShellState(Guid.NewGuid(), 0, new(Workspace.NowPlaying), PresentationMode.Normal,
                PresentationMode.Normal, sessionId, []);
            using var shell = new ShellViewModel(services, shellState.WindowId, shellState);
            var driver = fixture == "production" ? BindProduction(player, shell, dispatcher, token)
                : BindMock(player, dispatcher, fixture, token);
            driver.Root.IsVisible = false;
            var window = new Window { Content = new Grid { Children = { driver.Root } }, Width = 1140, Height = 710 };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                async Task Check()
                {
                    await driver.PollAsync();
                    Assert.True(port.Reads.Count == 0, "A hidden view must not query audio.");
                    driver.Root.IsVisible = true;
                    window.UpdateLayout();
                    await driver.PollAsync();
                    var request = Assert.Single(port.Reads);
                    Assert.Equal(new GetVisualizationPreview(sessionId, VisualizationChoice.Waveform), request);
                    Assert.True(driver.Surface.Levels.SequenceEqual(HarborFrame), "Now Playing must draw the current audio samples.");
                    var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                    Assert.Contains(tree.Nodes, node => node.AutomationId == "Player.NowPlaying.Waveform" && node.IsVisible);
                    if (fixture == "production")
                        RemoteControlIntegrationTests.CaptureEvidence(window, "now-playing-live-waveform.png");

                    var delayed = port.HoldNext();
                    var oldPoll = driver.PollAsync();
                    await delayed.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                    try
                    {
                        await player.ReceiveAsync(initial with { Revision = 2, ActiveTrackId = Night, ActiveQueueEntryId = NightEntry });
                        Assert.Empty(driver.Surface.Levels);
                        delayed.Complete.TrySetResult();
                        await oldPoll;
                    }
                    finally { delayed.Complete.TrySetResult(); }
                    Assert.True(driver.Surface.Levels.IsEmpty, "The old track frame must not reappear.");

                    port.Frame = NightFrame;
                    await driver.PollAsync();
                    Assert.Equal(NightFrame, driver.Surface.Levels);
                    await player.ReceiveAsync(initial with { Revision = 3, ActiveTrackId = Night, ActiveQueueEntryId = NightEntry,
                        Status = TransportStatus.Paused });
                    Assert.Empty(driver.Surface.Levels);
                    var before = port.Reads.Count;
                    await driver.PollAsync();
                    Assert.Equal(before, port.Reads.Count);

                    await player.ReceiveAsync(initial with { Revision = 4 });
                    await driver.PollAsync();
                    Assert.NotEmpty(driver.Surface.Levels);
                    driver.Root.IsVisible = false;
                    Assert.Empty(driver.Surface.Levels);
                    before = port.Reads.Count;
                    await driver.PollAsync();
                    Assert.Equal(before, port.Reads.Count);
                }

                if (rejected is null)
                    await Check();
                else
                    Assert.Contains(rejected, (await Assert.ThrowsAnyAsync<XunitException>(Check)).Message, StringComparison.Ordinal);
            }, token);
            return true;
        }, token);
    }

    /// <summary>Uses the real waveform control and the same query step that runs in the desktop monitor.</summary>
    /// <remarks>2026-11-27: Bind the approved SCR12 audio waveform for TEST-PLAYER-002.</remarks>
    private static Driver BindProduction(PlaybackViewModel player, ShellViewModel shell, IRequestDispatcher dispatcher,
        CancellationToken token)
    {
        var root = new NowPlayingView(player, shell, track => new CatalogRow(track, track == Harbor ? "Harbor Lights" : "Night Crossing",
            [track], Artist: "Lena Vale", Album: "Northern Lines"));
        var origin = Guid.NewGuid();
        return new(root, () => Assert.Single(root.GetVisualDescendants().OfType<VisualizationSurface>()),
            () => DesktopPluginMonitor.ObserveNowPlayingWaveformAsync(dispatcher, origin, player, token));
    }

    /// <summary>Supplies a scripted waveform view with deliberately incorrect inactive, invented or late samples.</summary>
    /// <remarks>2026-11-27: Verify meaningful negatives for the approved playback waveform under TEST-PLAYER-002.</remarks>
    private static Driver BindMock(PlaybackViewModel player, IRequestDispatcher dispatcher, string fixture, CancellationToken token)
    {
        var surface = new VisualizationSurface { Height = 140 };
        AutomationProperties.SetAutomationId(surface, "Player.NowPlaying.Waveform");
        var root = new Border { Child = surface };
        var windowVersion = 0;
        root.PropertyChanged += (_, args) =>
        {
            if (args.Property == Control.IsVisibleProperty)
                Reset();
        };
        player.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(PlaybackViewModel.State))
                Reset();
        };
        return new(root, () => surface, async () =>
        {
            if ((!root.IsEffectivelyVisible && fixture != "read while hidden") || player.State is not { Status: TransportStatus.Playing } state)
                return;
            var version = windowVersion;
            var request = new GetVisualizationPreview(state.SessionId, VisualizationChoice.Waveform);
            var reply = await dispatcher.QueryAsync(request, new(Guid.NewGuid(), Guid.NewGuid()), token);
            if (version != windowVersion && fixture != "stale frame" || reply is not Outcome<VisualizationState>.Success accepted)
                return;
            var incoming = fixture == "substitute values" ? accepted.Value with { Frame = new(2, [0, 0]) } : accepted.Value;
            surface.Project(incoming);
        });

        void Reset()
        {
            windowVersion++;
            surface.Project(null);
        }
    }

    private sealed record Driver(Control Root, Func<VisualizationSurface> ResolveSurface, Func<Task> PollAsync)
    {
        internal VisualizationSurface Surface => ResolveSurface();
    }

    /// <summary>Returns literal test audio windows and can keep an old one in flight across a track transition.</summary>
    /// <remarks>2026-11-27: Model the existing typed sample feed independently for FR-PLUGINS-001#ac-visualize.</remarks>
    private sealed class WaveformPort(Guid sessionId) : IQueryHandler<GetVisualizationPreview, VisualizationState>
    {
        private HeldRead? held;
        internal ImmutableArray<float> Frame { get; set; } = HarborFrame;
        internal List<GetVisualizationPreview> Reads { get; } = [];
        internal HeldRead HoldNext() => held = new();

        public async Task<Outcome<VisualizationState>> HandleAsync(GetVisualizationPreview query, RequestContext context, CancellationToken token)
        {
            Reads.Add(query);
            var frame = Frame;
            var sequence = Reads.Count;
            if (held is { } delay)
            {
                held = null;
                delay.Started.TrySetResult();
                await delay.Complete.Task.WaitAsync(token);
            }
            return new Outcome<VisualizationState>.Success(new(sessionId, sequence, VisualizationChoice.Waveform, true, new(sequence, frame)));
        }
    }

    private sealed class HeldRead
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Complete { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
