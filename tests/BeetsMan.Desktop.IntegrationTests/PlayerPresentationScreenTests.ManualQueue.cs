using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Tests;
using BeetsMan.Desktop.Views;
using BeetsMan.Testing;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class PlayerPresentationScreenTests
{
    /// <summary>Starts a checked Manual occurrence through the mounted queue action and real playback dispatcher.</summary>
    /// <remarks>2026-12-29: Bind the queue-manual storyboard for FR-PLAYQUEUE-001#ac-checked-occurrence and ac-mode-order.</remarks>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task ManualQueueShowsModeAndExplicitPlayChecked()
    {
        var token = TestContext.Current.CancellationToken;
        var ui = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await ui.Dispatch(async () =>
        {
            var folder = Directory.CreateTempSubdirectory("beets-manual-queue-screen-");
            try
            {
                using var store = LiteDbDesktopPlaylistStore.Open(Path.Combine(folder.FullName, "queue.db"), true);
                using var audio = new PLAYERAcceptanceTests.AudioClock();
                var initial = new PlaybackState(SessionId, 0, new(0, [], false), PlaybackCapabilities.Transport, TransportStatus.Stopped);
                var dispatcher = new PlaybackSessionHandlers(initial, DeckId.A, audio, store).Register(new()).Build();
                var services = new PresentationServices(dispatcher, new AvaloniaUiScheduler());
                var playback = new PlaybackPresentation(SessionId);
                using var player = new PlaybackViewModel(services, playback);
                using var queue = new QueueViewModel(services, playback);
                using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
                var view = new QueueView(queue, draft, _ => null, compact: false, () => { });
                var window = new Window { Width = 1080, Height = 690, Content = view };

                var state = await Send(new EnqueueTracks(SessionId, [TrackId, TrackId], EnqueueMode.Append));
                var order = state.Queue.Entries.Select(entry => entry.EntryId).ToArray();
                foreach (var entry in order)
                    state = await Send(new SetQueueOccurrenceCheck(SessionId, entry, state.Queue.QueueRevision, false));
                await player.ReceiveAsync(state);

                await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
                {
                    window.UpdateLayout();
                    var caption = Assert.Single(view.GetVisualDescendants().OfType<TextBlock>(),
                        control => AutomationProperties.GetAutomationId(control) == "Queue.Caption");
                    var button = Assert.Single(view.GetVisualDescendants().OfType<Button>(),
                        control => AutomationProperties.GetAutomationId(control) == "Queue.PlayChecked");
                    var enabledBeforeRecheck = button.IsEffectivelyEnabled;
                    var label = Assert.IsType<string>(button.Content);
                    var visible = button.IsEffectivelyVisible;

                    state = await Send(new SetQueueOccurrenceCheck(SessionId, order[1], state.Queue.QueueRevision, true));
                    await player.ReceiveAsync(state);
                    var startsBeforeClick = audio.Events.Count(item => item == "A:Playing");
                    var enabledAfterRecheck = button.IsEffectivelyEnabled;
                    var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                    var node = Assert.Single(snapshot.Nodes, item => item.AutomationId == "Queue.PlayChecked" && item.IsVisible && item.IsEnabled);
                    var click = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
                    Assert.True(click.Succeeded, click.Message);
                    await Assert.IsAssignableFrom<Task>(queue.PlayCheckedCommand.ExecutionTask).WaitAsync(token);
                    var playing = Assert.IsType<PlaybackState>(player.State);
                    ManualQueueScreenAssertions.Verify(new(caption.Text!, label, visible, enabledBeforeRecheck, enabledAfterRecheck,
                        startsBeforeClick, audio.Events.Count(item => item == "A:Playing"), playing.ActiveQueueEntryId?.ToString()), order[1].ToString());
                    Assert.Equal(order, playing.Queue.Entries.Select(entry => entry.EntryId));
                    Assert.Equal(new[] { false, true }, playing.Queue.Entries.Select(entry => entry.IsChecked));
                }, token);

                async Task<PlaybackState> Send(ICommand<PlaybackState> command) =>
                    Assert.IsType<Outcome<PlaybackState>.Success>(await dispatcher.SendAsync(command,
                        new(new(Guid.NewGuid(), null), Guid.NewGuid()), token)).Value;
            }
            finally
            {
                folder.Delete(recursive: true);
            }
            return true;
        }, token);
    }
}
