using System.ComponentModel;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Tests;
using BeetsMan.Desktop.Views;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class PlayerPresentationScreenTests
{
    /// <summary>Clicks one saved-playlist repeat and observes it through both mounted full-screen queues and an explicit reload.</summary>
    /// <remarks>2026-12-29: Bind FR-PLAYQUEUE-001#ac-fullscreen-queue and ac-check-persistence to real playback and queue commands.</remarks>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task PlaylistRepeatCheckSurvivesBothFullScreenTogglesUntilReload()
    {
        var token = TestContext.Current.CancellationToken;
        var ui = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await ui.Dispatch(async () =>
        {
            var folder = Directory.CreateTempSubdirectory("beets-fullscreen-playlist-queue-");
            try
            {
                using var store = LiteDbDesktopPlaylistStore.Open(Path.Combine(folder.FullName, "queue.db"), true);
                using var audio = new PLAYERAcceptanceTests.AudioClock(duration: TimeSpan.FromMinutes(3));
                var saved = PLAYERAcceptanceTests.Fixture();
                var order = saved.Entries.Select(entry => entry.EntryId).ToArray();
                Assert.Equal(saved.Entries[0].TrackId, saved.Entries[1].TrackId);
                var origin = Guid.NewGuid();
                var initial = new PlaybackState(SessionId, 0, new(0, [], false), PlaybackCapabilities.Transport, TransportStatus.Stopped);
                var owner = new PlaybackSessionHandlers(initial, DeckId.A, audio, store, queuePlaylists: new(saved, saved, store, origin));
                var shellPort = new ShellHandlers(Initial, null);
                var dispatcher = owner.Register(new RequestDispatcher.Builder()
                    .RegisterCommand<ChangePresentation, ShellState>(shellPort)).Build();
                var services = new PresentationServices(dispatcher, new AvaloniaUiScheduler());
                var playback = new PlaybackPresentation(SessionId);
                using var shell = new ShellViewModel(services, WindowId, Initial);
                using var player = new PlaybackViewModel(services, playback);
                using var queue = new QueueViewModel(services, playback);
                using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
                using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
                var view = new LibraryView(library, draft, shell: shell, player: player, queue: queue);
                var window = new Window { Width = 1080, Height = 690, Content = view };

                _ = await Send(new LoadPlaylistQueue(SessionId, saved.Version.PlaylistId, saved.Version.Revision));
                _ = await Send(new Transport(SessionId, TransportAction.Play));
                audio.SetPosition(DeckId.A, 21);
                var playing = await Send(new AdvancePlayback(SessionId));
                Assert.Equal(TimeSpan.FromSeconds(21), playing.Position);
                await player.ReceiveAsync(playing);

                await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
                {
                    const string now = "Player.FullNowPlaying";
                    const string visualizer = "Player.FullVisualization";
                    await Enter(PresentationMode.FullNowPlaying);
                    await Click(now + ".QueueToggle");
                    VerifyPanel(now, [true, true, true]);

                    var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    PropertyChangedEventHandler observe = (_, args) =>
                    {
                        if (args.PropertyName == nameof(QueueViewModel.Queue) && queue.Queue?.Entries[1].IsChecked == false)
                            changed.TrySetResult();
                    };
                    queue.PropertyChanged += observe;
                    try
                    {
                        await Click($"Queue.Occurrence.{order[1]}.Checked");
                        await changed.Task.WaitAsync(token);
                    }
                    finally
                    {
                        queue.PropertyChanged -= observe;
                    }
                    VerifyPanel(now, [true, false, true]);
                    await Click(now + ".QueueToggle");
                    Assert.False(Panel(now).IsEffectivelyVisible);
                    await Click(now + ".QueueToggle");
                    VerifyPanel(now, [true, false, true]);

                    await Enter(PresentationMode.FullVisualization);
                    Assert.False(Panel(visualizer).IsEffectivelyVisible);
                    await Click(visualizer + ".QueueToggle");
                    VerifyPanel(visualizer, [true, false, true]);
                    await Click(visualizer + ".QueueToggle");
                    Assert.False(Panel(visualizer).IsEffectivelyVisible);
                    await Click(visualizer + ".QueueToggle");
                    VerifyPanel(visualizer, [true, false, true]);
                    await Enter(PresentationMode.FullNowPlaying);
                    VerifyPanel(now, [true, false, true]);
                    Assert.Equal(1, saved.Reads);
                    Assert.Equal(new[] { "A:Playing" }, audio.Events);

                    await queue.LoadPlaylistCommand.ExecuteAsync(saved.Version);
                    VerifyPanel(now, [true, true, true], expectPlaying: false);
                    Assert.Equal(2, saved.Reads);
                    Assert.Equal(0, saved.TotalAttempts);
                    Assert.Equal(order, saved.Entries.Select(entry => entry.EntryId));

                    async Task Enter(PresentationMode mode)
                    {
                        await shell.ChangePresentationCommand.ExecuteAsync(new ModeSelection(mode));
                        window.UpdateLayout();
                        Assert.Equal(WindowState.FullScreen, window.WindowState);
                        Assert.Equal(SessionId, shell.State!.PlaybackSessionId);
                    }

                    async Task Click(string automationId)
                    {
                        window.UpdateLayout();
                        var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                        var node = Assert.Single(snapshot.Nodes, item => item.AutomationId == automationId && item.IsVisible && item.IsEnabled);
                        var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
                        Assert.True(result.Succeeded, result.Message);
                    }

                    QueueView Panel(string surface) => Assert.Single(view.GetVisualDescendants().OfType<QueueView>(),
                        item => AutomationProperties.GetAutomationId(item) == surface + ".Queue");

                    void VerifyPanel(string surface, bool[] checks, bool expectPlaying = true)
                    {
                        window.UpdateLayout();
                        Assert.Equal(WindowState.FullScreen, window.WindowState);
                        var panel = Panel(surface);
                        Assert.True(panel.IsEffectivelyVisible);
                        var snapshot = Assert.IsType<PlaybackState>(player.State);
                        Assert.Same(snapshot.Queue, queue.Queue);
                        Assert.Equal(saved.Version, snapshot.Queue.BackingPlaylist);
                        Assert.Equal(order, snapshot.Queue.Entries.Select(entry => entry.EntryId));
                        Assert.Equal(checks, snapshot.Queue.Entries.Select(entry => entry.IsChecked));
                        for (var i = 0; i < order.Length; i++)
                        {
                            var row = Assert.Single(panel.GetVisualDescendants().OfType<CheckBox>(),
                                item => item.IsEffectivelyVisible &&
                                    AutomationProperties.GetAutomationId(item) == $"Queue.Occurrence.{order[i]}.Checked");
                            Assert.Equal(checks[i], row.IsChecked);
                        }
                        if (expectPlaying)
                        {
                            Assert.Equal(TransportStatus.Playing, snapshot.Status);
                            Assert.Equal(order[0], snapshot.ActiveQueueEntryId);
                            Assert.Equal(playing.Position, snapshot.Position);
                        }
                    }
                }, token);

                async Task<PlaybackState> Send(ICommand<PlaybackState> command) =>
                    Assert.IsType<Outcome<PlaybackState>.Success>(await dispatcher.SendAsync(command,
                        new(new(Guid.NewGuid(), origin), Guid.NewGuid()), token)).Value;
            }
            finally
            {
                folder.Delete(recursive: true);
            }
            return true;
        }, token);
    }
}
