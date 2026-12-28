using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Tests;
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
    /// <remarks>2026-12-28: Exercise compact and wide client sizes, with real draft and action readback, for TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    [Theory]
    [InlineData(700, 480, 1280, 800, false, false)]
    [InlineData(1280, 800, 700, 480, true, false)]
    [InlineData(1007, 680, 1008, 680, true, false)]
    [InlineData(1008, 680, 1007, 680, false, false)]
    [InlineData(700, 480, 1280, 800, true, true)]
    [InlineData(1280, 800, 700, 480, false, true)]
    [InlineData(1007, 680, 1008, 680, false, true)]
    [InlineData(1008, 680, 1007, 680, true, true)]
    public async Task PlaybackSettingsSaveLoudnessAndGenreThroughTheExistingPage(int width, int height,
        int destinationWidth, int destinationHeight, bool dark, bool connected)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var directory = Directory.CreateTempSubdirectory("beets-native-playback-settings-");
            var path = Path.Combine(directory.FullName, "app.db");
            var library = connected ? Guid.NewGuid() : Guid.Empty;
            var listener = Guid.NewGuid();
            var host = connected ? new PlaybackRestartIntegrationTests.PreferenceHost(library, listener) : null;
            try
            {
                using (var database = LiteDbDesktopPlaylistStore.Open(path, allowCreate: true))
                {
                    var preferences = new PlaybackPreferenceHandlers(library, database, host);
                    var backend = new PlaybackOutputProofContractTests.ProofBackend(new("native", "studio", Guid.NewGuid(), "Studio DAC", true));
                    var playback = new PlaybackSessionHandlers(new(Guid.NewGuid(), 0, new(0, [], false),
                        PlaybackCapabilities.Transport, TransportStatus.Stopped), DeckId.A, backend, outputProcessingPreference: preferences);
                    var routes = playback.Register(preferences.Register(new()));
                    var services = new PresentationServices(new NativePlaybackSettingsHandlers(database).Register(routes).Build(),
                        new AvaloniaUiScheduler());
                    using var model = new SettingsViewModel(services, Guid.NewGuid());
                    using var shell = new ShellViewModel(services, Guid.NewGuid());
                    var theme = dark ? ThemeVariant.Dark : ThemeVariant.Light;
                    var window = new Window { Width = width, Height = height, RequestedThemeVariant = theme, Content = new SettingsView(model, shell) };
                    await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
                    {
                        await ClickAsync("Settings.Playback");
                        await Assert.IsAssignableFrom<Task>(model.OpenCategoryCommand.ExecutionTask).WaitAsync(token);
                        await Assert.IsAssignableFrom<Task>(model.OpenNativePlaybackSettingsCommand.ExecutionTask).WaitAsync(token);
                        await VerifyClientAsync(width, height);
                        var original = Assert.IsType<NativePlaybackSettingsSnapshot>(model.NativePlaybackSettings).Policy;
                        await RevealAsync("Settings.Playback.OutputProcessing.Refresh");
                        var bypass = Assert.IsType<ToggleSwitch>(await RevealAsync("Settings.Playback.OutputProcessing.Bypass"));
                        Assert.True(bypass.Focus());
                        Assert.True(bypass.IsFocused);
                        await ClickAsync("Settings.Playback.OutputProcessing.Bypass");
                        await Assert.IsAssignableFrom<Task>(model.ApplyLocalDefaultsCommand.ExecutionTask).WaitAsync(token);
                        var pending = Assert.IsType<PlaybackOutputProcessingSnapshot>(model.OutputProcessing);
                        Assert.True(pending.Requested);
                        Assert.Equal(PlaybackOutputProcessingState.Requested, pending.State);
                        Assert.Equal("Bypass requested. Waiting for verification.", await StatusAsync());
                        await ClickAsync("Settings.Playback.LevelingEnabled");
                        await SetAsync("Settings.Playback.LoudnessTarget", "Text", "-18");
                        var target = Assert.IsType<TextBox>(await RevealAsync("Settings.Playback.LoudnessTarget"));
                        Assert.True(target.Focus());
                        Assert.True(target.IsFocused);
                        await ClickAsync("Settings.Playback.GenreEqEnabled");
                        await SetAsync("Settings.Playback.Genre", "Text", " rock ");
                        var profileIndex = Array.FindIndex(model.NativePlaybackSettings!.Profiles.ToArray(),
                            profile => string.Equals(profile.Name, "Rock", StringComparison.Ordinal));
                        Assert.True(profileIndex >= 0);
                        await SetAsync("Settings.Playback.GenreProfile", "SelectedIndex",
                            profileIndex.ToString(System.Globalization.CultureInfo.InvariantCulture));
                        await ClickAsync("Settings.Playback.AssignGenre");
                        window.Width = destinationWidth;
                        window.Height = destinationHeight;
                        await VerifyClientAsync(destinationWidth, destinationHeight);
                        backend.Proof = attempt => new(attempt, true);
                        await ClickAsync("Settings.Playback.OutputProcessing.Refresh");
                        await Assert.IsAssignableFrom<Task>(model.ReadOutputProcessingCommand.ExecutionTask).WaitAsync(token);
                        Assert.Equal("Bypass active for Beets Man on Studio DAC.", await StatusAsync());
                        backend.Endpoint = new("native", "usb", Guid.NewGuid(), "USB DAC", false);
                        await ClickAsync("Settings.Playback.OutputProcessing.Refresh");
                        await Assert.IsAssignableFrom<Task>(model.ReadOutputProcessingCommand.ExecutionTask).WaitAsync(token);
                        Assert.Equal("App-stream bypass unavailable on USB DAC.", await StatusAsync());
                        Assert.True(bypass.IsChecked);
                        Assert.Equal("-18", target.Text);
                        var draft = Assert.IsType<ListBox>(await RevealAsync("Settings.Playback.GenrePriorities"));
                        Assert.Contains("ROCK", Assert.IsType<string>(Assert.Single(draft.Items)).ToUpperInvariant(), StringComparison.Ordinal);
                        Assert.Equal(original, model.NativePlaybackSettings!.Policy);
                        var apply = await RevealAsync("Settings.Playback.ApplyPolicy");
                        Assert.True(apply.Focus());
                        Assert.True(apply.IsFocused);
                        await ClickAsync("Settings.Playback.ApplyPolicy");
                        await Assert.IsAssignableFrom<Task>(model.ApplyNativePlaybackSettingsCommand.ExecutionTask).WaitAsync(token);
                        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                        Verify(model.NativePlaybackSettings!.Policy);

                        await SetAsync("Settings.Playback.LoudnessTarget", "Text", "-20");
                        await ClickAsync("Settings.Playback.ReloadPolicy");
                        await Assert.IsAssignableFrom<Task>(model.OpenNativePlaybackSettingsCommand.ExecutionTask).WaitAsync(token);
                        Assert.Equal("-18", target.Text);
                        Verify(model.NativePlaybackSettings!.Policy);

                        await model.PreviewResetCommand.ExecuteAsync(PlaybackPreferences.Category);
                        Assert.NotNull(model.ResetPlan);
                        await model.ConfirmResetCommand.ExecuteAsync(null);
                        Assert.False(bypass.IsChecked);
                        var reset = Assert.IsType<Outcome<PlaybackOutputProcessingPreference>.Success>(
                            await preferences.ReadOutputProcessingPreferenceAsync(token)).Value;
                        Assert.False(reset.Enabled);
                        Verify(model.NativePlaybackSettings!.Policy);
                        Assert.Null(host?.LastChange);

                        async Task<string?> StatusAsync() =>
                            Assert.IsType<TextBlock>(await RevealAsync("Settings.Playback.OutputProcessing.Status")).Text;

                        async Task VerifyClientAsync(int expectedWidth, int expectedHeight)
                        {
                            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                            Assert.InRange(window.ClientSize.Width, expectedWidth - 0.5, expectedWidth + 0.5);
                            Assert.InRange(window.ClientSize.Height, expectedHeight - 0.5, expectedHeight + 0.5);
                            Assert.Equal(theme, window.ActualThemeVariant);
                            TestContext.Current.TestOutputHelper?.WriteLine($"Playback settings client {window.ClientSize}, theme {window.ActualThemeVariant}.");
                        }

                        async Task<Control> RevealAsync(string id)
                        {
                            var control = Assert.Single(window.GetVisualDescendants().OfType<Control>(), element =>
                                element.IsEffectivelyVisible && string.Equals(AutomationProperties.GetAutomationId(element), id, StringComparison.Ordinal));
                            control.BringIntoView();
                            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                            window.UpdateLayout();
                            var visible = FluentSettingsInteractionDriver.SizeInsideClips(control, window);
                            Assert.True(control.Bounds.Width > 0 && visible.Width >= control.Bounds.Width - 0.5, $"{id} clips horizontally.");
                            Assert.True(control.Bounds.Height > 0 && visible.Height >= control.Bounds.Height - 0.5, $"{id} clips vertically.");
                            return control;
                        }

                        async Task<TreeNode> FindAsync(string id)
                        {
                            _ = await RevealAsync(id);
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
                var reopenedOutput = Assert.IsType<Outcome<PlaybackOutputProcessingPreference>.Success>(
                    await new PlaybackPreferenceHandlers(library, reopened, host).ReadOutputProcessingPreferenceAsync(token));
                Assert.False(reopenedOutput.Value.Enabled);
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
