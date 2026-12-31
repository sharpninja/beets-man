using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Testing;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeTrackDetailsBindingTests
{
    /// <summary>Retries a stale local option through the mounted dialog after an explicit Reload.</summary>
    /// <remarks>2026-12-29: Bind the explicit retry to TEST-PLAYBACKPROFILE-001#ac-mounted-playback-reload-save.</remarks>
    [Fact]
    public Task MountedReloadThenSaveRetriesOnlyTheRejectedPlaybackOptions() =>
        NativeLibraryRetainedBindingTests.VerifyMountedRetryAgainstNativeOwnerAsync(TestContext.Current.CancellationToken);
}

public sealed partial class NativeLibraryRetainedBindingTests
{
    /// <summary>Operates the mounted dialog against a writable Direct native catalog, local options, and a live paused player.</summary>
    /// <remarks>2026-12-29: Verify TEST-PLAYBACKPROFILE-001#ac-mounted-playback-reload-save from each authoritative owner.</remarks>
    /// <remarks>2026-12-30: Bound each RemoteControl call independently of the native save and verification work between calls.</remarks>
    internal static async Task VerifyMountedRetryAgainstNativeOwnerAsync(CancellationToken token)
    {
        var ui = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await ui.Dispatch(async () =>
        {
                using var fixture = new RetainedCatalogFixture();
                await fixture.SeedDirectAsync(token, trackDetailsTags: true, useWritableAudio: true);
                using var database = LiteDbDesktopPlaylistStore.Open(fixture.AppStore, false);
                var direct = await fixture.AttachDirectAsync(database, token);
                var owner = direct.Context.DirectCatalog!.Value;
                var track = Key(32);
                var played = Accepted(await direct.Routes.SendAsync(new PlayQueueEntry(direct.Session, Key(1032)),
                    new(direct.Context, Guid.NewGuid()), token));
                Assert.Equal(track, played.ActiveTrackId);
                var paused = Accepted(await direct.Routes.SendAsync(new Transport(direct.Session, TransportAction.Pause),
                    new(direct.Context, Guid.NewGuid()), token));
                var baseline = await ObserveTrackDetailsPlayerAsync(direct, token);
                var playback = new PlaybackPresentation(direct.Session);
                playback.Apply(paused);
                var services = new PresentationServices(direct.Routes, new AvaloniaUiScheduler(), direct.Context.OriginInstanceId);
                using var model = new NativeTrackDetailsViewModel(services, Guid.NewGuid(), () => owner.LocalCatalogId, playback, () => owner);
                var options = (INativePlaybackPolicyStore)database;
                var dialog = new NativeTrackDetailsDialog(model, () => []);
                var window = new Window { Width = 1140, Height = 710, Content = new Grid { Children = { dialog.Dialog } } };
                await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, _) =>
                {
                    await dialog.OpenAsync(track);
                    var opened = Assert.IsType<NativeTrackDetailsSnapshot>(model.Snapshot);
                    Assert.Equal("Jazz", opened.CatalogTags.Tags["genre"]);
                    var embedded = Assert.IsType<NativeTrackDetailsMedia>(opened.Embedded);
                    Assert.Equal("Fixture embedded genre", embedded.Tags["genre"]);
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
                    var published = await VerifyOwnersAsync(winner.Revision, winner.CrossfadeOffsetTicks);
                    Assert.Equal(opened.Options.Revision, model.FindRejectedDraft(published.File.Identity)?.Options?.Revision);

                    await ClickAsync("TrackDetails.Reload", () => model.ReloadCommand.ExecutionTask);
                    Assert.Equal(winner, await StoredAsync());
                    Assert.Equal(winner.Revision, model.Snapshot?.Options.Revision);
                    var reloaded = await VerifyOwnersAsync(winner.Revision, winner.CrossfadeOffsetTicks);
                    Assert.Equal(TimeSpan.FromSeconds(1).Ticks, model.FindRejectedDraft(reloaded.File.Identity)?.Options?.CrossfadeOffsetTicks);

                    await ClickAsync("TrackDetails.Save", () => model.SaveCommand.ExecutionTask);
                    var retry = Assert.IsType<NativeTrackDetailsSaveResult>(model.SaveResult);
                    Assert.Equal(TrackDetailsSaveDisposition.Unchanged, retry.NativeTags.Disposition);
                    Assert.Equal(TrackDetailsSaveDisposition.Saved, retry.PlaybackOptions.Disposition);
                    var persisted = await StoredAsync();
                    Assert.Equal(winner.Revision + 1, persisted.Revision);
                    Assert.Equal(TimeSpan.FromSeconds(1).Ticks, persisted.CrossfadeOffsetTicks);
                    Assert.Null(model.FindRejectedDraft(reloaded.File.Identity));
                    Assert.Equal("Alternative Rock", model.Snapshot?.CatalogTags.Tags["genre"]);
                    await VerifyOwnersAsync(winner.Revision + 1, TimeSpan.FromSeconds(1).Ticks);

                    async Task<NativeTrackPlaybackOptions> StoredAsync() => Assert.IsType<Outcome<NativeTrackPlaybackOptions>.Success>(
                        await options.ReadTrackAsync(opened.File.Identity.LibraryId, track, token)).Value;

                    async Task<NativeTrackDetailsSnapshot> VerifyOwnersAsync(long revision, long? fadeTicks)
                    {
                        var current = Accepted(await direct.Routes.QueryAsync(new GetNativeTrackDetails(track, owner.LocalCatalogId),
                            direct.Context, token));
                        var publicationCount = fixture.NativeWriteOperations.Count(operation => operation == NativeWorkerOperation.Apply);
                        var observed = new TrackDetailsSaveAssertions.Owners(current.CatalogTags.CatalogRevision, publicationCount,
                            current.Options.Revision, current.Options.CrossfadeOffsetTicks);
                        TrackDetailsSaveAssertions.Verify(baseline, await ObserveTrackDetailsPlayerAsync(direct, token),
                            new(opened.CatalogTags.CatalogRevision + 1, 1, revision, fadeTicks), observed);
                        Assert.Equal("Alternative Rock", current.CatalogTags.Tags["genre"]);
                        var media = Assert.IsType<NativeTrackDetailsMedia>(current.Embedded);
                        Assert.Equal(embedded.Tags.OrderBy(pair => pair.Key), media.Tags.OrderBy(pair => pair.Key));
                        return current;
                    }

                    async Task ClickAsync(string id, Func<Task?> completion)
                    {
                        var node = await FindAsync(id);
                        var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers,
                            DateTime.UtcNow.AddSeconds(15), token);
                        Assert.True(result.Succeeded, result.Message);
                        await Assert.IsAssignableFrom<Task>(completion()).WaitAsync(token);
                    }

                    async Task SetAsync(string id, string property, string value)
                    {
                        var node = await FindAsync(id);
                        var result = await client.SetPropertyAsync(new SetPropertyRequest { NodeId = node.Id, PropertyName = property, Value = value },
                            headers, DateTime.UtcNow.AddSeconds(15), token);
                        Assert.True(result.Succeeded, result.Message);
                    }

                    async Task<TreeNode> FindAsync(string id)
                    {
                        window.UpdateLayout();
                        var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, DateTime.UtcNow.AddSeconds(15), token);
                        return Assert.Single(snapshot.Nodes, node => node.AutomationId == id && node.IsVisible && node.IsEnabled);
                    }
                }, token, ["Text", "IsSelected"]);
            return true;
        }, token);
    }
}
