using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeTrackDetailsBindingTests
{
    /// <summary>Opens the stock Now Playing dialog for the audible recording and leaves the paused occurrence intact.</summary>
    /// <remarks>2026-12-27: Bind catalog scope and exact alternate selection for FR-PLAYBACKPROFILE-001#ac-track-details and FR-TRACKVERSION-001#ac-album-precedence.</remarks>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task NowPlayingTrackDetailsUsesTheAudibleRecording(bool direct, bool alternateSelected)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var folder = Directory.CreateTempSubdirectory("beets-track-details-audible-");
            try
            {
                var fixture = await OpenAsync(folder, token, withAlternate: true, direct: direct);
                using var database = fixture.Database;
                using var model = fixture.Model;
                using var shell = new ShellViewModel(fixture.Services, fixture.Shell.WindowId, fixture.Shell);
                using var library = new LibraryViewModel(fixture.Services, Guid.NewGuid(), fixture.Playback);
                using var draft = new PlaylistDraftViewModel(fixture.Services, Guid.NewGuid(), fixture.Playback);
                using var player = new PlaybackViewModel(fixture.Services, fixture.Playback);
                using var queue = new QueueViewModel(fixture.Services, fixture.Playback);
                var initial = Assert.IsType<PlaybackState>(fixture.Playback.State);
                var alternate = Assert.IsType<Guid>(fixture.Alternate);
                var paused = initial with
                {
                    Revision = initial.Revision + 1,
                    Position = TimeSpan.FromSeconds(23),
                    Recording = alternateSelected ? new(RecordingSelectionMode.Concert, alternate) : null
                };
                fixture.Playback.Apply(paused);
                var view = new LibraryView(library, draft, shell: shell, player: player, queue: queue, trackDetailsModel: model);
                var window = new Window { Width = 1120, Height = 700, Content = view };
                await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
                {
                    await model.OpenCommand.ExecuteAsync(fixture.Track);
                    var original = Assert.IsType<NativeTrackDetailsSnapshot>(model.Snapshot);
                    Assert.Equal("Night Drive", original.File.Title);
                    model.CloseCommand.Execute(null);
                    await ClickAsync("Workspace.NowPlaying");
                    await Assert.IsAssignableFrom<Task>(shell.NavigateCommand.ExecutionTask).WaitAsync(token);
                    await ClickAsync("Player.NowPlaying.TrackDetails");
                    await Assert.IsAssignableFrom<Task>(model.OpenCommand.ExecutionTask).WaitAsync(token);

                    var opened = Assert.IsType<NativeTrackDetailsSnapshot>(model.Snapshot);
                    Assert.Equal(alternateSelected ? alternate : fixture.Track, opened.File.Identity.StableEntityId);
                    Assert.Equal(original.File.Title, opened.File.Title);
                    Assert.Equal(original.File.Identity.LocalCatalogId, opened.File.Identity.LocalCatalogId);
                    Assert.Equal(original.File.Identity.LibraryId, opened.File.Identity.LibraryId);
                    if (direct)
                        Assert.Equal(paused.Queue.DirectCatalog?.LocalCatalogId, opened.File.Identity.LocalCatalogId);
                    Assert.Equal(alternateSelected ? 3L : 1L, opened.File.Identity.NativeKey);
                    Assert.Equal(alternateSelected ? "night-drive-live.wav" : "night-drive.wav", Path.GetFileName(opened.File.LocalPath));
                    Assert.Equal(paused, fixture.Playback.State);
                    Assert.Equal(fixture.Occurrence, fixture.Playback.State?.ActiveQueueEntryId);
                    Assert.Equal(fixture.Track, fixture.Playback.State?.ActiveTrackId);
                    Assert.Empty(fixture.Native.Requests);

                    async Task ClickAsync(string automationId)
                    {
                        window.UpdateLayout();
                        var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                        var control = Assert.Single(snapshot.Nodes, node => node.AutomationId == automationId && node.IsVisible && node.IsEnabled);
                        Assert.True((await client.InvokeClickAsync(new InvokeClickRequest { NodeId = control.Id }, headers, deadline, token)).Succeeded);
                    }
                }, token);
            }
            finally
            {
                folder.Delete(recursive: true);
            }
            return true;
        }, token);
    }
}
