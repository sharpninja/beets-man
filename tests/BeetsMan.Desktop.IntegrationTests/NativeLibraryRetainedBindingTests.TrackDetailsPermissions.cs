using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using BeetsMan.Testing;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeLibraryRetainedBindingTests
{
    /// <summary>Runs mounted Save after the actual Direct agreement revokes writes while keeping catalog reads.</summary>
    /// <remarks>2026-12-29: Verify independent local option persistence for TEST-PLAYBACKPROFILE-001#ac-mounted-direct-write-denial.</remarks>
    [Fact]
    public async Task MountedTrackDetailsPreservesNativeDraftWhenDirectWriteAuthorizationIsRevoked()
    {
        var token = TestContext.Current.CancellationToken;
        var ui = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await ui.Dispatch(async () =>
        {
            using var fixture = new RetainedCatalogFixture();
            await fixture.SeedDirectAsync(token, trackDetailsTags: true, revokeTagWrites: true);
            using var store = LiteDbDesktopPlaylistStore.Open(fixture.AppStore, false);
            var direct = await fixture.AttachDirectAsync(store, token);
            var owner = direct.Context.DirectCatalog!.Value;
            var track = Key(32);
            var played = Accepted(await direct.Routes.SendAsync(new PlayQueueEntry(direct.Session, Key(1032)), new(direct.Context, Guid.NewGuid()), token));
            Assert.Equal(track, played.ActiveTrackId);
            var paused = Accepted(await direct.Routes.SendAsync(new Transport(direct.Session, TransportAction.Pause), new(direct.Context, Guid.NewGuid()), token));
            var pausedPlayer = await ObserveTrackDetailsPlayerAsync(direct, token);
            var state = new PlaybackPresentation(direct.Session);
            state.Apply(paused);
            var services = new PresentationServices(direct.Routes, new AvaloniaUiScheduler(), direct.Context.OriginInstanceId);
            using var model = new NativeTrackDetailsViewModel(services, Guid.NewGuid(), () => owner.LocalCatalogId, state, () => owner);
            var dialog = new NativeTrackDetailsDialog(model, () => []);
            var window = new Window { Width = 1140, Height = 710, Content = new Grid { Children = { dialog.Dialog } } };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                await dialog.OpenAsync(track);
                var before = Assert.IsType<NativeTrackDetailsSnapshot>(model.Snapshot);
                Assert.Equal("Jazz", before.CatalogTags.Tags["genre"]);
                var embedded = Assert.IsType<NativeTrackDetailsMedia>(before.Embedded);
                Assert.Equal("Fixture embedded genre", embedded.Tags["genre"]);

                await SetAsync("TrackDetails.Tags.genre", "Text", "Proposed genre");
                await SetAsync("TrackDetails.Playback", "IsSelected", "true");
                await SetAsync("TrackDetails.Playback.FadeSeconds", "Text", "1");
                await ClickAsync("TrackDetails.Save");
                await Assert.IsAssignableFrom<Task>(model.SaveCommand.ExecutionTask).WaitAsync(token);
                var saved = Assert.IsType<NativeTrackDetailsSaveResult>(model.SaveResult);
                Assert.Equal(TrackDetailsSaveDisposition.Stale, saved.NativeTags.Disposition);
                Assert.Equal("direct-peer-agreement-revoked", saved.NativeTags.Code);
                Assert.Equal(TrackDetailsSaveDisposition.Saved, saved.PlaybackOptions.Disposition);
                await VerifyPausedAndOwnersAsync();
                await ClickAsync("TrackDetails.Close");
                await dialog.OpenAsync(track);
                var after = Assert.IsType<NativeTrackDetailsSnapshot>(model.Snapshot);
                Assert.Equal(before.File.Identity, after.File.Identity);
                Assert.Equal(before.CatalogTags.CatalogRevision, after.CatalogTags.CatalogRevision);
                Assert.Equal(before.CatalogTags.Tags.OrderBy(pair => pair.Key), after.CatalogTags.Tags.OrderBy(pair => pair.Key));
                Assert.Equal(embedded.Tags.OrderBy(pair => pair.Key), after.Embedded!.Tags.OrderBy(pair => pair.Key));
                Assert.Equal(before.Options.Revision + 1, after.Options.Revision);
                Assert.Equal(TimeSpan.FromSeconds(1).Ticks, after.Options.CrossfadeOffsetTicks);
                Assert.Equal("Proposed genre", model.FindRejectedDraft(after.File.Identity)?.Tags?["genre"]);
                Assert.Null(model.FindRejectedDraft(after.File.Identity)?.Options);
                Assert.Equal(paused, state.State);
                await VerifyPausedAndOwnersAsync();
                fixture.VerifyReadOnly();

                async Task VerifyPausedAndOwnersAsync()
                {
                    var current = Accepted(await direct.Routes.QueryAsync(new GetNativeTrackDetails(track, owner.LocalCatalogId), direct.Context, token));
                    var observed = new TrackDetailsSaveAssertions.Owners(current.CatalogTags.CatalogRevision, fixture.NativeWriteRequests,
                        current.Options.Revision, current.Options.CrossfadeOffsetTicks);
                    var expected = new TrackDetailsSaveAssertions.Owners(before.CatalogTags.CatalogRevision, 0,
                        before.Options.Revision + 1, TimeSpan.FromSeconds(1).Ticks);
                    TrackDetailsSaveAssertions.Verify(pausedPlayer, await ObserveTrackDetailsPlayerAsync(direct, token), expected, observed);
                }

                async Task ClickAsync(string id)
                {
                    var node = await FindAsync(id);
                    var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
                    Assert.True(result.Succeeded, result.Message);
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
            return true;
        }, token);
    }

    /// <summary>Reads the mounted session handler and verifies its paused position against the underlying deck.</summary>
    /// <remarks>2026-12-29: Observe the actual occurrence and transport calls for the mounted TEST-PLAYBACKPROFILE-001 criteria.</remarks>
    private static async Task<TrackDetailsSaveAssertions.Player> ObserveTrackDetailsPlayerAsync(AttachedCatalog owner, CancellationToken token)
    {
        var playerContext = owner.Context with { DirectCatalog = null };
        var player = Accepted(await owner.Routes.QueryAsync(new GetPlaybackState(owner.Session), playerContext, token));
        var track = Assert.IsType<Guid>(player.ActiveTrackId);
        var deck = Accepted(await owner.Player.ReadAsync(DeckId.A, track, token));
        Assert.Equal(track, deck.TrackId);
        Assert.Equal(player.Status, deck.Status);
        Assert.Equal(player.Position, deck.Position);
        return new(player.ActiveQueueEntryId, track, player.Status, player.Position, owner.Player.TransportCalls);
    }
}
