using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Threading;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises the real Playback settings panel with remote-control actions and LiteDB readback.</summary>
/// <remarks>2026-12-27: Bind FR-PLAYBACKPROFILE-001#ac-loudness and ac-genre-eq to the normal Settings route.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
[Trait("Category", "Integration")]
public sealed class NativePlaybackSettingsScreenTests
{
    /// <summary>Applies a loudness target and a built-in genre mapping, then reopens the saved desktop policy.</summary>
    [Fact]
    public async Task PlaybackSettingsSaveLoudnessAndGenreThroughTheExistingPage()
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var directory = Directory.CreateTempSubdirectory("beets-native-playback-settings-");
            var path = Path.Combine(directory.FullName, "app.db");
            try
            {
                using (var database = LiteDbDesktopPlaylistStore.Open(path, allowCreate: true))
                {
                    var dispatcher = new PlaybackPreferenceHandlers(Guid.Empty, database).Register(new());
                    var services = new PresentationServices(new NativePlaybackSettingsHandlers(database).Register(dispatcher).Build(),
                        new AvaloniaUiScheduler());
                    using var model = new SettingsViewModel(services, Guid.NewGuid());
                    using var shell = new ShellViewModel(services, Guid.NewGuid());
                    var window = new Window { Width = 1000, Height = 850, Content = new SettingsView(model, shell) };
                    await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
                    {
                        await ClickAsync("Settings.Playback");
                        await Assert.IsAssignableFrom<Task>(model.OpenCategoryCommand.ExecutionTask).WaitAsync(token);
                        await Assert.IsAssignableFrom<Task>(model.OpenNativePlaybackSettingsCommand.ExecutionTask).WaitAsync(token);
                        await ClickAsync("Settings.Playback.LevelingEnabled");
                        await SetAsync("Settings.Playback.LoudnessTarget", "Text", "-18");
                        await ClickAsync("Settings.Playback.GenreEqEnabled");
                        await SetAsync("Settings.Playback.Genre", "Text", " rock ");
                        var profileIndex = Array.FindIndex(model.NativePlaybackSettings!.Profiles.ToArray(),
                            profile => string.Equals(profile.Name, "Rock", StringComparison.Ordinal));
                        Assert.True(profileIndex >= 0);
                        await SetAsync("Settings.Playback.GenreProfile", "SelectedIndex",
                            profileIndex.ToString(System.Globalization.CultureInfo.InvariantCulture));
                        await ClickAsync("Settings.Playback.AssignGenre");
                        await ClickAsync("Settings.Playback.ApplyPolicy");
                        await Assert.IsAssignableFrom<Task>(model.ApplyNativePlaybackSettingsCommand.ExecutionTask).WaitAsync(token);
                        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                        Verify(model.NativePlaybackSettings!.Policy);

                        async Task<TreeNode> FindAsync(string id)
                        {
                            var state = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                            return Assert.Single(state.Nodes, node => node.AutomationId == id && node.IsVisible && node.IsEnabled);
                        }

                        async Task ClickAsync(string id)
                        {
                            var node = await FindAsync(id);
                            var click = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
                            Assert.True(click.Succeeded, click.Message);
                        }

                        async Task SetAsync(string id, string member, string value)
                        {
                            var node = await FindAsync(id);
                            var edit = await client.SetPropertyAsync(new SetPropertyRequest { NodeId = node.Id, PropertyName = member, Value = value },
                                headers, deadline, token);
                            Assert.True(edit.Succeeded, edit.Message);
                        }
                    }, token, ["Text", "SelectedIndex"]);
                }
                using var reopened = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false);
                var readback = Assert.IsType<Outcome<NativePlaybackPolicy>.Success>(
                    await ((INativePlaybackPolicyStore)reopened).ReadPolicyAsync(token));
                Verify(readback.Value);
            }
            finally
            {
                directory.Delete(recursive: true);
            }
            return true;
        }, token);
    }

    /// <summary>Verifies actual accepted settings and the exact reusable built-in profile.</summary>
    private static void Verify(NativePlaybackPolicy policy)
    {
        Assert.True(policy.LoudnessEnabled);
        Assert.Equal(-18, policy.TargetLufs);
        Assert.True(policy.GenreEqEnabled);
        var mapping = Assert.Single(policy.OrderedGenreMappings);
        Assert.Equal("ROCK", mapping.Genre);
        Assert.Equal(BuiltInPlaybackProfiles.All.Single(profile => string.Equals(profile.Name, "Rock", StringComparison.Ordinal)).ProfileId, mapping.ProfileId);
    }
}
