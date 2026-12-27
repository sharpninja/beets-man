using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Views;
using BeetsMan.Testing;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeTrackDetailsBindingTests
{
    /// <summary>Shows the saved EQ fallback in the real dialog without writing an override or changing transport.</summary>
    /// <remarks>2026-12-27: Bind FR-PLAYBACKPROFILE-001#ac-track-details and ac-eq-profiles to the mounted UI and owning repository.</remarks>
    [Theory]
    [InlineData(true, true, "Inherited in Open Water · Album warm")]
    [InlineData(false, true, "Inherited from genre · Rock")]
    [InlineData(false, false, "Inherited from player defaults")]
    public async Task TrackDetailsShowsSavedEqualizerInheritance(bool album, bool genre, string label)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var folder = Directory.CreateTempSubdirectory("beets-track-details-inheritance-");
            try
            {
                var fixture = await OpenAsync(folder, token);
                using var database = fixture.Database;
                using var model = fixture.Model;
                INativePlaybackPolicyStore store = database;
                await model.OpenCommand.ExecuteAsync(fixture.Track);
                var original = Assert.IsType<NativeTrackDetailsSnapshot>(model.Snapshot);
                var paused = fixture.Playback.State;
                var rock = Assert.Single(original.Profiles, profile => profile.Name == "Rock");
                if (genre)
                {
                    var policy = Accepted(await store.ReadPolicyAsync(token));
                    _ = Accepted(await store.SavePolicyAsync(policy, policy with
                    {
                        GenreEqEnabled = true,
                        OrderedGenreMappings = [new("rock", rock.ProfileId)]
                    }, token));
                }
                if (album)
                {
                    var custom = Accepted(await store.SaveProfileAsync(rock with
                    {
                        ProfileId = Guid.NewGuid(), Revision = 0, Name = "Album warm", Kind = PlaybackProfileKind.Custom
                    }, token));
                    var inherited = Assert.IsType<NativeAlbumPlaybackOptions>(original.AlbumOptions);
                    _ = Accepted(await store.SaveAlbumAsync(inherited with { EqProfileId = custom.ProfileId }, token));
                }
                model.CloseCommand.Execute(null);
                var modal = new NativeTrackDetailsDialog(model, () => []);
                var window = new Window { Width = 1120, Height = 700, Content = modal.Dialog };
                await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (_, _, _) =>
                {
                    await model.OpenCommand.ExecuteAsync(fixture.Track);
                    Assert.NotNull(model.Snapshot);
                    window.UpdateLayout();
                    var tabs = Assert.Single(window.GetVisualDescendants().OfType<TabControl>());
                    tabs.SelectedIndex = 1;
                    window.UpdateLayout();
                    var combo = Assert.Single(window.GetVisualDescendants().OfType<ComboBox>(), control =>
                        AutomationProperties.GetAutomationId(control) == "TrackDetails.Playback.Equalizer");
                    TrackDetailsInheritanceAssertions.Verify(combo.SelectedItem?.ToString() ?? "", label, fixture.Native.Requests.Count);
                    Assert.Equal(original.Options, Accepted(await store.ReadTrackAsync(original.File.Identity.LibraryId, fixture.Track, token)));
                    Assert.Equal(paused, fixture.Playback.State);
                }, token);
            }
            finally
            {
                folder.Delete(recursive: true);
            }
            return true;
        }, token);

        static T Accepted<T>(Outcome<T> result) => Assert.IsType<Outcome<T>.Success>(result).Value;
    }
}
