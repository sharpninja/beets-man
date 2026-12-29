using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Views;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeTrackDetailsBindingTests
{
    /// <summary>Retries a stale local option through the mounted dialog after an explicit Reload.</summary>
    /// <remarks>2026-12-29: Bind the explicit retry to TEST-PLAYBACKPROFILE-001#ac-mounted-playback-reload-save.</remarks>
    [Fact]
    public async Task MountedReloadThenSaveRetriesOnlyTheRejectedPlaybackOptions()
    {
        var token = TestContext.Current.CancellationToken;
        var ui = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await ui.Dispatch(async () =>
        {
            var folder = Directory.CreateTempSubdirectory("beets-track-details-mounted-retry-");
            try
            {
                var fixture = await OpenAsync(folder, token, direct: true);
                using var database = fixture.Database;
                using var model = fixture.Model;
                fixture.Native.PublishEdits = true;
                var options = (INativePlaybackPolicyStore)database;
                var dialog = new NativeTrackDetailsDialog(model, () => []);
                var window = new Window { Width = 1140, Height = 710, Content = new Grid { Children = { dialog.Dialog } } };
                await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
                {
                    await dialog.OpenAsync(fixture.Track);
                    var opened = Assert.IsType<NativeTrackDetailsSnapshot>(model.Snapshot);
                    var paused = fixture.Playback.State;
                    var winner = Assert.IsType<Outcome<NativeTrackPlaybackOptions>.Success>(
                        await options.SaveTrackAsync(opened.Options with { CrossfadeOffsetTicks = TimeSpan.FromMilliseconds(500).Ticks }, token)).Value;

                    await SetAsync("TrackDetails.Tags.genre", "Text", "Alternative Rock");
                    await SetAsync("TrackDetails.Playback", "IsSelected", "true");
                    await SetAsync("TrackDetails.Playback.FadeSeconds", "Text", "1");
                    await ClickAsync("TrackDetails.Save", () => model.SaveCommand.ExecutionTask);
                    var first = Assert.IsType<NativeTrackDetailsSaveResult>(model.SaveResult);
                    Assert.Equal(TrackDetailsSaveDisposition.Saved, first.NativeTags.Disposition);
                    Assert.Equal(TrackDetailsSaveDisposition.Stale, first.PlaybackOptions.Disposition);
                    Assert.Equal(winner, await StoredAsync());
                    Assert.Equal(opened.Options.Revision, model.FindRejectedDraft(opened.File.Identity)?.Options?.Revision);
                    Assert.Single(fixture.Native.Requests);

                    await ClickAsync("TrackDetails.Reload", () => model.ReloadCommand.ExecutionTask);
                    Assert.Equal(winner, await StoredAsync());
                    Assert.Equal(winner.Revision, model.Snapshot?.Options.Revision);
                    Assert.Single(fixture.Native.Requests);
                    Assert.Equal(TimeSpan.FromSeconds(1).Ticks, model.FindRejectedDraft(opened.File.Identity)?.Options?.CrossfadeOffsetTicks);

                    await ClickAsync("TrackDetails.Save", () => model.SaveCommand.ExecutionTask);
                    var retry = Assert.IsType<NativeTrackDetailsSaveResult>(model.SaveResult);
                    Assert.Equal(TrackDetailsSaveDisposition.Unchanged, retry.NativeTags.Disposition);
                    Assert.Equal(TrackDetailsSaveDisposition.Saved, retry.PlaybackOptions.Disposition);
                    var persisted = await StoredAsync();
                    Assert.Equal(winner.Revision + 1, persisted.Revision);
                    Assert.Equal(TimeSpan.FromSeconds(1).Ticks, persisted.CrossfadeOffsetTicks);
                    Assert.Null(model.FindRejectedDraft(opened.File.Identity));
                    Assert.Equal("Alternative Rock", model.Snapshot?.CatalogTags.Tags["genre"]);
                    Assert.Single(fixture.Native.Requests);
                    Assert.Equal(paused, fixture.Playback.State);

                    async Task<NativeTrackPlaybackOptions> StoredAsync() => Assert.IsType<Outcome<NativeTrackPlaybackOptions>.Success>(
                        await options.ReadTrackAsync(opened.File.Identity.LibraryId, fixture.Track, token)).Value;

                    async Task ClickAsync(string id, Func<Task?> completion)
                    {
                        var node = await FindAsync(id);
                        var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
                        Assert.True(result.Succeeded, result.Message);
                        await Assert.IsAssignableFrom<Task>(completion()).WaitAsync(token);
                    }

                    async Task SetAsync(string id, string property, string value)
                    {
                        var node = await FindAsync(id);
                        var result = await client.SetPropertyAsync(new SetPropertyRequest { NodeId = node.Id, PropertyName = property, Value = value },
                            headers, deadline, token);
                        Assert.True(result.Succeeded, result.Message);
                    }

                    async Task<TreeNode> FindAsync(string id)
                    {
                        window.UpdateLayout();
                        var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                        return Assert.Single(snapshot.Nodes, node => node.AutomationId == id && node.IsVisible && node.IsEnabled);
                    }
                }, token, ["Text", "IsSelected"]);
            }
            finally
            {
                folder.Delete(recursive: true);
            }
            return true;
        }, token);
    }
}
