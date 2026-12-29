using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Extensions;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeTrackDetailsBindingTests
{
    /// <summary>Restores the exact saved video action without discovery and clears its readback in the mounted dialog.</summary>
    /// <remarks>2026-12-29: Verify saved and cleared recording preference for FR-MUSICVIDEO-001#ac-video-choice.</remarks>
    [Fact]
    public async Task SavedVideoCanBeReopenedWithoutSearchAndClearedInTrackDetails()
    {
        var token = TestContext.Current.CancellationToken;
        var ui = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await ui.Dispatch(async () =>
        {
            var folder = Directory.CreateTempSubdirectory("beets-saved-video-details-");
            try
            {
                var fixture = await OpenAsync(folder, token, withAlternate: true);
                using var database = fixture.Database;
                using var model = fixture.Model;
                using var player = new PlaybackViewModel(fixture.Services, fixture.Playback);
                await model.OpenCommand.ExecuteAsync(fixture.Track);
                var snapshot = Assert.IsType<NativeTrackDetailsSnapshot>(model.Snapshot);
                var key = VideoChoiceView.RecordingOf(snapshot);
                var other = key with { RecordingId = Assert.IsType<Guid>(fixture.Alternate) };
                var saved = Assert.IsType<Outcome<VideoPreference>.Success>(await database.SaveVideoPreferenceAsync(
                    key, "fixture_002", 0, token, "Studio performance")).Value;
                var foreign = Assert.IsType<Outcome<VideoPreference>.Success>(await database.SaveVideoPreferenceAsync(
                    other, "fixture_001", 0, token, "Official music video")).Value;

                var plugin = new EnabledVideoPlugin();
                var bus = new RequestDispatcher.Builder().RegisterQuery<GetPluginState, PluginState>(plugin).Build();
                await using var workers = new PluginWorkerSupervisor(new NoWorkerStart());
                var before = Assert.IsType<PlaybackState>(player.State);
                var handlers = new PlaybackSessionHandlers(before, DeckId.A, new NoVideoSeek());
                var video = new VideoChoiceView(new(bus, Guid.NewGuid(), workers, database, handlers,
                    Path.Combine(folder.FullName, "video-browser")), player);
                var details = new NativeTrackDetailsDialog(model, () => [], video.OpenFromDetailsAsync, video.ReadPreferenceAsync);
                video.PreferenceChanged += details.ShowVideoPreference;
                var window = new Window { Width = 1140, Height = 710, Content = new Grid { Children = { details.Dialog, video.Dialog } } };
                await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
                {
                    plugin.Ready = false;
                    await details.OpenAsync(fixture.Track);
                    Assert.Equal("Preferred video: Studio performance", Text(details.Dialog, "TrackDetails.Video.Preference"));
                    plugin.Ready = true;
                    details.ShowVideoPreference(foreign);
                    Assert.Equal("Preferred video: Studio performance", Text(details.Dialog, "TrackDetails.Video.Preference"));
                    await video.OpenFromDetailsAsync(Assert.IsType<NativeTrackDetailsSnapshot>(model.Snapshot));
                    Assert.Equal("Preferred video: Studio performance", Text(video.Dialog, "Video.Status"));
                    var nodes = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                    Assert.Single(nodes.Nodes, node => node.AutomationId == "Video.Preferred.Open" && node.IsVisible && node.IsEnabled);
                    Assert.DoesNotContain(nodes.Nodes, node => node.AutomationId == "Video.Candidates" && node.IsVisible);
                    var clear = Assert.Single(nodes.Nodes, node => node.AutomationId == "Video.Preference.Clear" && node.IsVisible && node.IsEnabled);
                    var clicked = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = clear.Id }, headers, deadline, token);
                    Assert.True(clicked.Succeeded, clicked.Message);
                    for (var tries = 0; tries < 100 && Text(details.Dialog, "TrackDetails.Video.Preference") != "Preferred video: None"; tries++)
                        await Task.Delay(20, token);
                    Assert.Equal("Preferred video: None", Text(details.Dialog, "TrackDetails.Video.Preference"));
                    details.ShowVideoPreference(saved);
                    Assert.Equal("Preferred video: None", Text(details.Dialog, "TrackDetails.Video.Preference"));
                    Assert.Equal(before, player.State);
                    Assert.Equal(foreign, Assert.IsType<Outcome<VideoPreference>.Success>(await database.ReadVideoPreferenceAsync(other, token)).Value);
                }, token, maxSnapshotBytes: 16 * 1024 * 1024);
                return true;
            }
            finally
            {
                folder.Delete(recursive: true);
            }
        }, token);
    }

    /// <summary>Reads the mounted output for the exact automation target.</summary>
    private static string? Text(Control root, string id) =>
        Assert.Single(root.GetVisualDescendants().OfType<TextBlock>(), item => AutomationProperties.GetAutomationId(item) == id).Text;

    /// <summary>Supplies the already-enabled choice affordance without negotiating a new worker or contacting a provider.</summary>
    private sealed class EnabledVideoPlugin : IQueryHandler<GetPluginState, PluginState>
    {
        private static readonly PluginPackage Package = new("example.video", "1.0.0", 1, 1, "fixture.dll",
            [new("music-video", PluginContributionKind.Video)], new string('a', 64));

        internal bool Ready { get; set; }

        /// <inheritdoc />
        public Task<Outcome<PluginState>> HandleAsync(GetPluginState query, RequestContext context, CancellationToken token) =>
            Task.FromResult<Outcome<PluginState>>(new Outcome<PluginState>.Success(new(1,
                [new(Package.PluginId, Package.Version, PluginTrust.Local, true, Ready ? PluginWorkerStatus.Ready : PluginWorkerStatus.Stopped,
                    Ready ? Package.Contributions : [], ActivationId: Ready ? Guid.NewGuid() : null) { VerifiedPackage = Package }])));
    }

    /// <summary>Rejects a worker start during preference readback.</summary>
    private sealed class NoWorkerStart : IPluginWorkerFactory
    {
        /// <inheritdoc />
        public Task<Outcome<IPluginWorker>> StartAsync(InstalledPluginPackage package, CancellationToken token) =>
            throw new InvalidOperationException("Reading the saved preference must not start a worker.");
    }

    /// <summary>Rejects a change to the retained local audio position during preference readback.</summary>
    private sealed class NoVideoSeek : IPlaybackSeekTarget
    {
        /// <inheritdoc />
        public Task<Outcome<DeckState>> SeekAsync(DeckId deck, Guid trackId, TimeSpan position, CancellationToken token) =>
            throw new InvalidOperationException("Reading the saved preference must not seek.");
    }
}
