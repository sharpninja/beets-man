using System.ComponentModel;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Adapters.Playback;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Tests;
using BeetsMan.Desktop.Views;
using BeetsMan.MediaSetup;
using Microsoft.Extensions.Logging.Abstractions;
using SoundFlow.Components;
using SoundFlow.Structs;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises the real Playback settings panel with remote-control actions and LiteDB readback.</summary>
/// <remarks>2026-12-27: Bind FR-PLAYBACKPROFILE-001#ac-loudness and ac-genre-eq to the normal Settings route.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
[Trait("Category", "Integration")]
public sealed class NativePlaybackSettingsScreenTests
{
    /// <summary>Applies live loudness and an ordered genre policy through the mounted adaptive Settings page.</summary>
    /// <remarks>2026-12-28: Exercise compact and wide client sizes, with real draft and action readback, for TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    /// <remarks>2026-12-28: Verify changed-card geometry, density, paused playback and reopened genre priority for TEST-SETTINGS-002#ac-ui-whitespace-desktop and ac-fluent-settings-desktop.</remarks>
    [Theory]
    [InlineData(700, 480, 1280, 800, false, false, AppearancePreferences.Minimal, 0.75)]
    [InlineData(1280, 800, 700, 480, true, false, AppearancePreferences.Spacious, 1.25)]
    [InlineData(1007, 680, 1008, 680, true, false, AppearancePreferences.Normal, 1.0)]
    [InlineData(1008, 680, 1007, 680, false, false, AppearancePreferences.Minimal, 0.75)]
    [InlineData(700, 480, 1280, 800, true, true, AppearancePreferences.Spacious, 1.25)]
    [InlineData(1280, 800, 700, 480, false, true, AppearancePreferences.Minimal, 0.75)]
    [InlineData(1007, 680, 1008, 680, false, true, AppearancePreferences.Normal, 1.0)]
    [InlineData(1008, 680, 1007, 680, true, true, AppearancePreferences.Spacious, 1.25)]
    public async Task PlaybackSettingsSaveLoudnessAndGenreThroughTheExistingPage(int width, int height,
        int destinationWidth, int destinationHeight, bool dark, bool connected, string density, double spacingFactor)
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
                DesktopSpacing.Apply(density);
                using (var database = LiteDbDesktopPlaylistStore.Open(path, allowCreate: true))
                {
                    var file = Path.Combine(directory.FullName, "leveling.wav");
                    SoundFlowSeekIntegrationTests.WriteWave(file, frequency: 1000, amplitude: 3000);
                    var entry = new QueueEntry(Guid.NewGuid(), Guid.NewGuid());
                    var owner = connected ? library : Guid.NewGuid();
                    INativePlaybackPolicyStore store = database;
                    var initial = Accepted(await store.ReadPolicyAsync(token));
                    _ = Accepted(await store.SavePolicyAsync(initial, initial with { LoudnessEnabled = true }, token));
                    var analyzer = new FfmpegPlaybackLoudnessAnalyzer(new(new FfmpegProcessProbe()),
                        DesktopStartup.EnumerateFfmpegCandidates().ToArray(), NullLogger.Instance);
                    var measuredLufs = Assert.IsType<PlaybackLoudnessMeasurement>(await analyzer.MeasureAsync(file, token)).IntegratedLufs;
                    var policy = Accepted(await new NativePlaybackPolicyResolver(store, analyzer)
                        .ResolveAsync(new(owner, entry.TrackId, null, []), token, file));
                    using var engine = SoundFlowDecks.CreateEngine();
                    var format = AudioFormat.Dvd;
                    using var mixer = new Mixer(engine, format);
                    using var decks = new SoundFlowDecks(engine, mixer, format, static () => { });
                    var prepared = Accepted(await decks.PrepareAsync(DeckId.A, entry.TrackId, file, TimeSpan.FromMilliseconds(80),
                        TransportStatus.Paused, policy, token));
                    var player = Assert.Single(mixer.Components.OfType<SoundPlayer>());
                    var preferences = new PlaybackPreferenceHandlers(library, database, host);
                    var backend = new PlaybackOutputProofContractTests.ProofBackend(new("native", "studio", Guid.NewGuid(), "Studio DAC", true), decks, decks.ReadAsync);
                    var playbackId = Guid.NewGuid();
                    var playback = new PlaybackSessionHandlers(new(playbackId, 0, new(0, [entry], false),
                        PlaybackCapabilities.Transport, TransportStatus.Paused, entry.TrackId, prepared.Position, prepared.Duration,
                        [prepared], ActiveQueueEntryId: entry.EntryId), DeckId.A, backend, outputProcessingPreference: preferences);
                    var routes = playback.Register(preferences.Register(new()));
                    var dispatcher = new NativePlaybackSettingsHandlers(database, decks).Register(routes).Build();
                    var appearanceRequest = new RequestContext(Guid.NewGuid(), null);
                    await SetAppearanceAsync(AppearancePreferences.Theme, dark ? "dark" : "system");
                    await SetAppearanceAsync(AppearancePreferences.Whitespace, density);
                    var services = new PresentationServices(dispatcher, new AvaloniaUiScheduler());
                    using var model = new SettingsViewModel(services, Guid.NewGuid());
                    using var shell = new ShellViewModel(services, Guid.NewGuid());
                    var theme = dark ? ThemeVariant.Dark : ThemeVariant.Light;
                    var window = new Window { Width = width, Height = height, RequestedThemeVariant = theme,
                        Content = new SettingsView(model, shell, hasHost: connected) };
                    await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, _deadline) =>
                    {
                        await ClickAsync("Settings.Playback");
                        await Assert.IsAssignableFrom<Task>(model.OpenCategoryCommand.ExecutionTask).WaitAsync(token);
                        await Assert.IsAssignableFrom<Task>(model.OpenNativePlaybackSettingsCommand.ExecutionTask).WaitAsync(token);
                        await VerifyClientAsync(width, height);
                        var original = Assert.IsType<NativePlaybackSettingsSnapshot>(model.NativePlaybackSettings).Policy;
                        await VerifyPlaybackAsync(-20);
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
                        await SetAsync("Settings.Playback.LoudnessTarget", "Text", "-18");
                        var target = Assert.IsType<TextBox>(await RevealAsync("Settings.Playback.LoudnessTarget"));
                        Assert.True(target.Focus());
                        Assert.True(target.IsFocused);
                        await ClickAsync("Settings.Playback.GenreEqEnabled");
                        await AssignGenreAsync(" rock ", "Rock");
                        await AssignGenreAsync(" dance ", "Dance");
                        await VerifyPlaybackAsync(-20);
                        await CaptureAsync("draft", width, height);
                        _ = await RevealAsync("Settings.Playback.LoudnessTarget");
                        Assert.True(target.Focus());
                        window.Width = destinationWidth;
                        window.Height = destinationHeight;
                        await VerifyClientAsync(destinationWidth, destinationHeight);
                        Assert.True(target.IsFocused);
                        await CaptureAsync("draft", destinationWidth, destinationHeight);
                        backend.Proof = attempt => new(attempt, true);
                        await ClickAsync("Settings.Playback.OutputProcessing.Refresh");
                        await Assert.IsAssignableFrom<Task>(model.ReadOutputProcessingCommand.ExecutionTask).WaitAsync(token);
                        Assert.Equal("Bypass active for Beets Man on Studio DAC.", await StatusAsync());
                        if (width == 700 && !dark && !connected)
                            await VerifyLiveProofPublicationAsync(model, backend, dispatcher, playbackId, StatusAsync, ReadProofOwnerAsync, token);
                        backend.Endpoint = new("native", "usb", Guid.NewGuid(), "USB DAC", false);
                        await ClickAsync("Settings.Playback.OutputProcessing.Refresh");
                        await Assert.IsAssignableFrom<Task>(model.ReadOutputProcessingCommand.ExecutionTask).WaitAsync(token);
                        Assert.Equal("App-stream bypass unavailable on USB DAC.", await StatusAsync());
                        Assert.True(bypass.IsChecked);
                        Assert.Equal("-18", target.Text);
                        var draft = Assert.IsType<ListBox>(await RevealAsync("Settings.Playback.GenrePriorities"));
                        Assert.Equal(["ROCK · Rock", "DANCE · Dance"], draft.Items.Cast<string>());
                        Assert.Equal(original, model.NativePlaybackSettings!.Policy);
                        await ClickAsync("Settings.Playback.CancelPolicy");
                        Assert.Equal("-20", target.Text);
                        Assert.Empty(draft.Items);
                        Assert.False(Assert.IsType<ToggleSwitch>(await RevealAsync("Settings.Playback.GenreEqEnabled")).IsChecked);
                        Assert.Equal(original, model.NativePlaybackSettings!.Policy);
                        var persisted = Accepted(await store.ReadPolicyAsync(token));
                        Assert.Equal((original.LoudnessEnabled, original.TargetLufs, original.TargetRevision, original.GenreEqEnabled, original.GenreRevision),
                            (persisted.LoudnessEnabled, persisted.TargetLufs, persisted.TargetRevision, persisted.GenreEqEnabled, persisted.GenreRevision));
                        Assert.True(original.OrderedGenreMappings.SequenceEqual(persisted.OrderedGenreMappings));
                        await VerifyPlaybackAsync(-20);

                        window.Width = width;
                        window.Height = height;
                        await VerifyClientAsync(width, height);
                        await VerifyPlaybackAsync(-20);
                        await SetAsync("Settings.Playback.LoudnessTarget", "Text", "-18");
                        await ClickAsync("Settings.Playback.GenreEqEnabled");
                        await AssignGenreAsync(" rock ", "Rock");
                        await AssignGenreAsync(" dance ", "Dance");
                        window.Width = destinationWidth;
                        window.Height = destinationHeight;
                        await VerifyClientAsync(destinationWidth, destinationHeight);
                        await VerifyPlaybackAsync(-20);
                        var apply = await RevealAsync("Settings.Playback.ApplyPolicy");
                        Assert.True(apply.Focus());
                        Assert.True(apply.IsFocused);
                        await ApplyAsync();
                        Verify(model.NativePlaybackSettings!.Policy, true, true, "ROCK", "DANCE");
                        await VerifyPlaybackAsync(-18);
                        await SetAsync("Settings.Playback.GenrePriorities", "SelectedIndex", "1");
                        await ClickAsync("Settings.Playback.GenreUp");
                        await ApplyAsync();
                        Verify(model.NativePlaybackSettings!.Policy, true, true, "DANCE", "ROCK");
                        await CapturePairAsync("applied");

                        await SetAsync("Settings.Playback.LoudnessTarget", "Text", "-20");
                        await ClickAsync("Settings.Playback.ReloadPolicy");
                        await Assert.IsAssignableFrom<Task>(model.OpenNativePlaybackSettingsCommand.ExecutionTask).WaitAsync(token);
                        Assert.Equal("-18", target.Text);
                        Verify(model.NativePlaybackSettings!.Policy, true, true, "DANCE", "ROCK");
                        await VerifyPlaybackAsync(-18);

                        await ClickAsync("Settings.Playback.LevelingEnabled");
                        await ClickAsync("Settings.Playback.GenreEqEnabled");
                        await ApplyAsync();
                        Verify(model.NativePlaybackSettings!.Policy, false, false, "DANCE", "ROCK");
                        await VerifyPlaybackAsync(null);
                        await ClickAsync("Settings.Appearance");
                        await Assert.IsAssignableFrom<Task>(model.OpenCategoryCommand.ExecutionTask).WaitAsync(token);
                        Assert.Equal(new PreferenceValue.Text(density), model.EffectiveWhitespace?.Value);
                        await ClickAsync("Settings.Playback");
                        await Assert.IsAssignableFrom<Task>(model.OpenCategoryCommand.ExecutionTask).WaitAsync(token);
                        await ClickAsync("Settings.Playback.ReloadPolicy");
                        await Assert.IsAssignableFrom<Task>(model.OpenNativePlaybackSettingsCommand.ExecutionTask).WaitAsync(token);
                        Assert.False(Assert.IsType<ToggleSwitch>(await RevealAsync("Settings.Playback.LevelingEnabled")).IsChecked);
                        Assert.False(Assert.IsType<ToggleSwitch>(await RevealAsync("Settings.Playback.GenreEqEnabled")).IsChecked);
                        Assert.Equal(["DANCE · Dance", "ROCK · Rock"], draft.Items.Cast<string>());
                        await CapturePairAsync("disabled-reopened");

                        await ClickAsync("Settings.Playback.GenreEqEnabled");
                        await SetAsync("Settings.Playback.GenrePriorities", "SelectedIndex", "0");
                        await ClickAsync("Settings.Playback.ClearGenre");
                        await ApplyAsync();
                        Verify(model.NativePlaybackSettings!.Policy, false, true, "ROCK");
                        await VerifyPlaybackAsync(null);
                        await CapturePairAsync("cleared");

                        await model.PreviewResetCommand.ExecuteAsync(PlaybackPreferences.Category);
                        Assert.NotNull(model.ResetPlan);
                        await model.ConfirmResetCommand.ExecuteAsync(null);
                        Assert.False(bypass.IsChecked);
                        var reset = Assert.IsType<Outcome<PlaybackOutputProcessingPreference>.Success>(
                            await preferences.ReadOutputProcessingPreferenceAsync(token)).Value;
                        Assert.False(reset.Enabled);
                        Verify(model.NativePlaybackSettings!.Policy, false, true, "ROCK");
                        Assert.Null(host?.LastChange);
                        Assert.Empty(backend.TransportCalls);

                        async Task<PlaybackOutputProofContractTests.SettingsProofOwner> ReadProofOwnerAsync()
                        {
                            var intent = Accepted(await preferences.ReadOutputProcessingPreferenceAsync(token));
                            var persisted = Accepted(await store.ReadPolicyAsync(token));
                            var live = Accepted(await dispatcher.QueryAsync(new GetPlaybackState(playbackId), new(Guid.NewGuid(), null), token));
                            return new(intent.Enabled, persisted.LoudnessEnabled, player.Volume,
                                Assert.IsType<AppliedPlaybackEqualizer>(decks.ReadAppliedEqualizer()),
                                Assert.IsType<Guid>(live.ActiveQueueEntryId));
                        }

                        async Task ApplyAsync()
                        {
                            await ClickAsync("Settings.Playback.ApplyPolicy");
                            await Assert.IsAssignableFrom<Task>(model.ApplyNativePlaybackSettingsCommand.ExecutionTask).WaitAsync(token);
                            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                        }

                        async Task AssignGenreAsync(string tag, string profileName)
                        {
                            await SetAsync("Settings.Playback.Genre", "Text", tag);
                            var index = Array.FindIndex(model.NativePlaybackSettings!.Profiles.ToArray(),
                                profile => string.Equals(profile.Name, profileName, StringComparison.Ordinal));
                            Assert.True(index >= 0);
                            await SetAsync("Settings.Playback.GenreProfile", "SelectedIndex",
                                index.ToString(System.Globalization.CultureInfo.InvariantCulture));
                            await ClickAsync("Settings.Playback.AssignGenre");
                        }

                        async Task VerifyPlaybackAsync(double? targetLufs)
                        {
                            Assert.Empty(backend.TransportCalls);
                            var current = Accepted(await dispatcher.QueryAsync(new GetPlaybackState(playbackId), new(Guid.NewGuid(), null), token));
                            Assert.Equal(entry.EntryId, current.ActiveQueueEntryId);
                            Assert.Equal(entry.TrackId, current.ActiveTrackId);
                            Assert.Equal(TransportStatus.Paused, current.Status);
                            Assert.Equal(prepared.Position, current.Position);
                            var live = Accepted(await decks.ReadAsync(DeckId.A, entry.TrackId, token));
                            Assert.Equal(prepared.Position, live.Position);
                            Assert.Equal(TransportStatus.Paused, live.Status);
                            Assert.Same(player, Assert.Single(mixer.Components.OfType<SoundPlayer>()));
                            if (targetLufs is { } expected)
                            {
                                var gain = Assert.IsType<AppliedPlaybackLeveling>(current.AppliedLeveling);
                                Assert.Equal((entry.TrackId, expected, expected - measuredLufs),
                                    (gain.TrackId, gain.TargetLufs, gain.AppliedGainDb));
                                Assert.InRange(player.Volume, Math.Pow(10, gain.AppliedGainDb / 20) - 0.00001,
                                    Math.Pow(10, gain.AppliedGainDb / 20) + 0.00001);
                            }
                            else
                            {
                                Assert.Null(current.AppliedLeveling);
                                Assert.Equal(1f, player.Volume);
                            }
                        }

                        async Task CapturePairAsync(string state)
                        {
                            await CaptureAsync(state, destinationWidth, destinationHeight);
                            window.Width = width;
                            window.Height = height;
                            await VerifyClientAsync(width, height);
                            await CaptureAsync(state, width, height);
                            window.Width = destinationWidth;
                            window.Height = destinationHeight;
                            await VerifyClientAsync(destinationWidth, destinationHeight);
                        }

                        async Task CaptureAsync(string state, int frameWidth, int frameHeight)
                        {
                            var context = connected ? "connected" : "standalone";
                            var colors = dark ? "dark" : "light";
                            var name = $"playback-settings-{context}-{colors}-{density}-{width}x{height}-{frameWidth}x{frameHeight}-{state}";
                            await VerifyCardAsync("Settings.Playback.LevelingCard", "Settings.Playback.LevelingEnabled");
                            await VerifyCardAsync("Settings.Playback.TargetCard", "Settings.Playback.LoudnessTarget");
                            RemoteControlIntegrationTests.CaptureEvidence(window, name + "-leveling.png");
                            await VerifyCardAsync("Settings.Playback.GenreEqCard", "Settings.Playback.GenreEqEnabled");
                            _ = await RevealAsync("Settings.Playback.GenrePriorities");
                            RemoteControlIntegrationTests.CaptureEvidence(window, name + "-genre.png");
                        }

                        async Task VerifyCardAsync(string cardId, string actionId)
                        {
                            var action = await RevealAsync(actionId);
                            var card = Assert.Single(action.GetVisualAncestors().OfType<Border>(), element =>
                                string.Equals(AutomationProperties.GetAutomationId(element), cardId, StringComparison.Ordinal));
                            Assert.Equal(new Thickness(16 * spacingFactor, 12 * spacingFactor), card.Padding);
                            Assert.Equal(8 * spacingFactor, Assert.IsType<StackPanel>(card.Parent).Spacing);
                            var row = Assert.IsType<Grid>(card.Child);
                            Assert.Equal(12 * spacingFactor, row.ColumnSpacing);
                            Assert.Equal(row.Bounds.Width < 490 ? 1 : 0, Grid.GetRow(action));
                            Assert.True(action.IsEnabled && action.Bounds.Width >= 32 && action.Bounds.Height >= 24,
                                $"{actionId} did not retain its accessible action size.");
                            Assert.True(action.Focus());
                            Assert.True(action.IsFocused);
                            TestContext.Current.TestOutputHelper?.WriteLine(
                                $"{cardId}: {card.Bounds.Size}; density {density}; pad {card.Padding}; gap {((StackPanel)card.Parent).Spacing}; action {action.Bounds.Size}.");
                        }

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
                            var action = control is Button or ToggleSwitch or TextBox or ComboBox;
                            Assert.True(control.Bounds.Width >= (action ? 32 : 1) && visible.Width >= control.Bounds.Width - 0.5,
                                $"{id} clips horizontally or is too narrow.");
                            Assert.True(control.Bounds.Height >= (action ? 24 : 1) && visible.Height >= control.Bounds.Height - 0.5,
                                $"{id} clips vertically or is too short.");
                            return control;
                        }

                        async Task<TreeNode> FindAsync(string id)
                        {
                            _ = await RevealAsync(id);
                            var state = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, DateTime.UtcNow.AddSeconds(15), token);
                            return Assert.Single(state.Nodes, node => node.AutomationId == id && node.IsVisible && node.IsEnabled);
                        }

                        async Task ClickAsync(string id)
                        {
                            var node = await FindAsync(id);
                            var click = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, DateTime.UtcNow.AddSeconds(15), token);
                            Assert.True(click.Succeeded, click.Message);
                        }

                        async Task SetAsync(string id, string member, string value)
                        {
                            var node = await FindAsync(id);
                            var edit = await client.SetPropertyAsync(new SetPropertyRequest { NodeId = node.Id, PropertyName = member, Value = value },
                                headers, DateTime.UtcNow.AddSeconds(15), token);
                            Assert.True(edit.Succeeded, edit.Message);
                        }
                    }, token, ["Text", "SelectedIndex"]);

                    async Task SetAppearanceAsync(string key, string value)
                    {
                        var original = Accepted(await dispatcher.QueryAsync(new GetPreference(key), appearanceRequest, token));
                        _ = Accepted(await dispatcher.SendAsync(new SetLocalOverride(key, new PreferenceValue.Text(value), original.Revision),
                            new(appearanceRequest, Guid.NewGuid()), token));
                    }
                }
                using var reopened = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false);
                var readback = Assert.IsType<Outcome<NativePlaybackPolicy>.Success>(
                    await ((INativePlaybackPolicyStore)reopened).ReadPolicyAsync(token));
                Verify(readback.Value, false, true, "ROCK");
                var reopenedOutput = Assert.IsType<Outcome<PlaybackOutputProcessingPreference>.Success>(
                    await new PlaybackPreferenceHandlers(library, reopened, host).ReadOutputProcessingPreferenceAsync(token));
                Assert.False(reopenedOutput.Value.Enabled);
            }
            finally
            {
                DesktopSpacing.Apply(AppearancePreferences.Normal);
                directory.Delete(recursive: true);
            }
            return true;
        }, token);
    }

    /// <summary>Verifies actual accepted settings and the exact reusable built-in profile.</summary>
    /// <summary>Shows proof changes through the normal desktop loop while the real Settings card stays open.</summary>
    /// <remarks>2026-12-30: Bind the previously proven oracle for TEST-PLAYBACKPROFILE-001#ac-live-output-proof-publication.</remarks>
    private static async Task VerifyLiveProofPublicationAsync(SettingsViewModel model,
        PlaybackOutputProofContractTests.ProofBackend backend, IRequestDispatcher dispatcher, Guid session,
        Func<Task<string?>> status, Func<Task<PlaybackOutputProofContractTests.SettingsProofOwner>> readOwner,
        CancellationToken token)
    {
        var notifications = new List<PlaybackOutputProcessingSnapshot>();
        var updates = Channel.CreateUnbounded<PlaybackOutputProcessingSnapshot>();
        void Observe(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(SettingsViewModel.OutputProcessing) && model.OutputProcessing is { } snapshot)
            {
                notifications.Add(snapshot);
                Assert.True(updates.Writer.TryWrite(snapshot));
            }
        }

        var endpoint = backend.Endpoint with { StreamId = Guid.NewGuid() };
        var pump = new DesktopPlaybackPump(dispatcher, session, Guid.NewGuid(), null, NullLogger.Instance, model, backend);
        model.PropertyChanged += Observe;
        try
        {
            backend.Endpoint = endpoint;
            backend.Proof = attempt => new(attempt, true);
            pump.Start();
            backend.NotifyOutputChange();
            var active = await NextPublicationAsync();
            Assert.Equal(endpoint, active.Endpoint);
            Assert.Equal(PlaybackOutputProcessingState.Active, active.State);
            var current = Assert.IsType<PlaybackOutputVerification>(backend.LastAttempt);
            var owner = await readOwner();
            notifications.Clear();

            foreach (var retired in new[]
                     {
                         endpoint with { BackendId = "retired-backend" },
                         endpoint with { EndpointId = "retired-endpoint" },
                         endpoint with { StreamId = Guid.NewGuid() }
                     })
            {
                var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                backend.Proof = _ =>
                {
                    observed.TrySetResult();
                    return new(current with { Endpoint = retired }, false);
                };
                backend.NotifyOutputChange();
                await observed.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                Assert.Equal(active, model.OutputProcessing);
                Assert.Equal(owner, await readOwner());
            }

            var staleCard = Assert.IsType<PlaybackOutputProcessingSnapshot>(model.OutputProcessing);
            var staleStatus = Assert.IsType<string>(await status());
            var staleOwner = await readOwner();
            var stalePublications = notifications.ToArray();
            notifications.Clear();
            backend.Proof = attempt => new(attempt, false);
            backend.NotifyOutputChange();
            var failed = await NextPublicationAsync();
            PlaybackOutputProofContractTests.VerifyProofPublication(endpoint, owner, new(
                staleCard, staleStatus, staleOwner, stalePublications, failed, Assert.IsType<string>(await status()), await readOwner(),
                notifications.ToArray()));
        }
        finally
        {
            model.PropertyChanged -= Observe;
            await pump.StopAsync();
        }

        async Task<PlaybackOutputProcessingSnapshot> NextPublicationAsync() =>
            await updates.Reader.ReadAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(15), token);
    }

    private static void Verify(NativePlaybackPolicy policy, bool levelingEnabled, bool genreEnabled, params string[] genres)
    {
        Assert.Equal(levelingEnabled, policy.LoudnessEnabled);
        Assert.Equal(-18, policy.TargetLufs);
        Assert.Equal(genreEnabled, policy.GenreEqEnabled);
        Assert.Equal(genres, policy.OrderedGenreMappings.Select(mapping => mapping.Genre));
        foreach (var mapping in policy.OrderedGenreMappings)
            Assert.Equal(BuiltInPlaybackProfiles.All.Single(profile => string.Equals(profile.Name, mapping.Genre,
                StringComparison.OrdinalIgnoreCase)).ProfileId, mapping.ProfileId);
    }

    /// <summary>Requires fixture and playback routes to return an accepted result.</summary>
    private static T Accepted<T>(Outcome<T> outcome) => Assert.IsType<Outcome<T>.Success>(outcome).Value;
}
