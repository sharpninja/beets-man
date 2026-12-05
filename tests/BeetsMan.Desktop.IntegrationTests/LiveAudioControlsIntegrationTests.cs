using System.Diagnostics;
using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Adapters.Playback;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using BeetsMan.Host.Contracts.V1;
using SoundFlow.Components;
using SoundFlow.Structs;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Verifies that the actual player controls affect native audio as the values change.</summary>
/// <remarks>2026-11-27: Exercise STB04, SCR12, SCR15 and SCR18 for FR-PLAYER-001#ac-transport, ac-mix and ac-modes.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class LiveAudioControlsIntegrationTests
{
    /// <summary>Proves the output assertions reject ignored or deferred changes, a wrong band and a player handoff.</summary>
    /// <remarks>2026-11-27: Rehearse the output measurements independently for TEST-PLAYER-002.</remarks>
    [Theory]
    [InlineData(null)]
    [InlineData("silent")]
    [InlineData("ignored normal volume")]
    [InlineData("ignored full volume")]
    [InlineData("reset volume entering full")]
    [InlineData("reset volume exiting full")]
    [InlineData("wrong boost")]
    [InlineData("wrong cut")]
    [InlineData("no spectrum")]
    [InlineData("bypass ignored")]
    [InlineData("bypass changed band")]
    [InlineData("restarted track")]
    public void RecognizesLiveRenderedAudio(string? defect)
    {
        var observation = new AudioObservation(defect == "silent" ? 0 : 0.12,
            defect == "ignored normal volume" ? 1 : 0.25, defect == "ignored full volume" ? 0.25 : 0.70,
            defect == "reset volume entering full" ? 100 : 25, defect == "reset volume exiting full" ? 100 : 70,
            defect == "wrong boost" ? 1 : 1.94, defect == "wrong cut" ? 1 : 0.52, defect != "no spectrum",
            defect == "bypass ignored" ? 0.52 : 1, defect == "bypass changed band" ? 0 : -6, defect != "restarted track");
        if (defect is null)
            AssertLiveAudio(observation);
        else
            Assert.ThrowsAny<XunitException>(() => AssertLiveAudio(observation));
    }

    /// <summary>Checks the output of the same playback session before gesture release and after an EQ change.</summary>
    /// <remarks>2026-11-27: Compare the known tone's amplitudes and retained control values for FR-PLAYER-001#ac-transport and ac-mix.</remarks>
    private static void AssertLiveAudio(AudioObservation result)
    {
        Assert.True(result.BaselineAmplitude > 0.03, "The source tone must be audible before adjusting either control.");
        Assert.InRange(result.NormalGainRatio, 0.22, 0.28);
        Assert.InRange(result.FullGainRatio, 0.66, 0.74);
        Assert.Equal(25, result.FullInitialPercent, precision: 3);
        Assert.Equal(70, result.RestoredPercent, precision: 3);
        Assert.InRange(result.EqBoostRatio, 1.65, 2.24);
        Assert.InRange(result.EqCutRatio, 0.40, 0.68);
        Assert.True(result.LiveSpectrum);
        Assert.InRange(result.BypassRatio, 0.94, 1.06);
        Assert.Equal(-6, result.BypassedBand);
        Assert.True(result.SamePlayback, "Changing volume, presentation and EQ must preserve the active playback occurrence.");
    }

    /// <summary>Measures native output after changes to the actual volume, presentation and EQ controls.</summary>
    /// <remarks>2026-11-27: Bind the rehearsed signal expectations to the normal desktop and SoundFlow mixer for TEST-PLAYER-002.</remarks>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task NormalAndFullscreenControlsChangeNativeOutputWhileMoving()
    {
        var token = TestContext.Current.CancellationToken;
        var output = TestContext.Current.TestOutputHelper;
        Assert.NotNull(output);
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var folder = Directory.CreateTempSubdirectory("beets-live-audio-controls-");
            try { await ExercisePlayerAsync(folder, output.WriteLine, token); }
            finally { folder.Delete(recursive: true); }
            return true;
        }, token);
    }

    /// <summary>Opens a local tone, adjusts the live master volume from two presentations, and adjusts the master EQ.</summary>
    /// <remarks>2026-11-27: Verify actual UI-to-CQRS-to-audio delivery for FR-PLAYER-001#ac-transport, ac-mix and ac-modes.</remarks>
    /// <remarks>2026-11-27: Capture both fullscreen volume states and the returning bounded view for the STB04 volume flow.</remarks>
    private static async Task ExercisePlayerAsync(DirectoryInfo folder, Action<string> report, CancellationToken token)
    {
        const string mediaFile = "harbor.wav";
        var defaults = JsonBootstrapFile.ResolveDefaults(folder.FullName, folder.CreateSubdirectory("Music").FullName);
        var id = Guid.NewGuid();
        var library = Guid.NewGuid();
        var instance = Guid.NewGuid();
        await using (var configured = new DesktopStartup(defaults, [], library, instance, _ => new PluginWorkerIntegrationTests.TestPlaybackOutput()))
            Assert.IsType<Outcome<DesktopStartupState>.Success>(await configured.StartAsync(token));
        SoundFlowSeekIntegrationTests.WriteWave(Path.Combine(defaults.MusicRoot, mediaFile), frequency: 1000);
        var track = new ReplicaTrack("Harbor Lights", mediaFile, null, null, null, null, 1, null, null, null,
            TimeSpan.FromSeconds(2).Ticks, false, null, false, null);
        var feed = new CatalogFeedPage(library, instance, 0, 1, 1, [new(1, Guid.NewGuid(), Guid.NewGuid(),
            [new(CatalogEntityKind.Track, CatalogEntityOperation.Upsert, id, track)])]);
        using (var replica = LiteDbDesktopPlaylistStore.Open(defaults.DatabasePath, allowCreate: false))
            Assert.Equal(1, Assert.IsType<Outcome<ReplicationState>.Success>(await replica.ApplyCatalogPageAsync(feed, token)).Value.Cursor);

        using var engine = SoundFlowDecks.CreateEngine();
        var format = AudioFormat.Dvd;
        using var mixer = new Mixer(engine, format);
        using var decks = new SoundFlowDecks(engine, mixer, format, static () => { });
        var visualization = new SoundFlowVisualizationCapture(format);
        mixer.AddAnalyzer(visualization);
        await using var startup = new DesktopStartup(defaults, [], library, instance,
            catalog => new RenderedDesktopAudio(new(catalog, decks), visualization),
            presentationScheduler: new AvaloniaUiScheduler());
        var window = new DesktopWindow(startup, DesktopApp.CreateWorkspace) { Width = 1200, Height = 720 };
        await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (remote, headers, _) =>
        {
            await window.StartupReady.WaitAsync(token);
            var models = Assert.IsType<DesktopPresentation>(startup.ActiveWorkspace?.Presentation);
            await Click("Library.Tracks");
            await Assert.IsAssignableFrom<Task>(models.Library.NavigateLibraryTracksCommand.ExecutionTask).WaitAsync(token);
            var grid = Find<DataGrid>("Library.Details");
            grid.SelectedItem = Assert.Single(grid.ItemsSource!.Cast<LibraryView.LibraryDetail>());
            await Click("Library.PlaySelection");
            await Assert.IsAssignableFrom<Task>(models.Library.PlaySelectionCommand.ExecutionTask).WaitAsync(token);
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
            Assert.Equal(Workspace.NowPlaying, models.Shell.State?.Route.Workspace);
            Assert.Equal("Harbor Lights", Find<TextBlock>("Player.NowPlaying.Title").Text);
            var started = Assert.IsType<PlaybackState>(models.Player.State);
            Assert.True(started is { Status: TransportStatus.Playing, ActiveQueueEntryId: not null } && started.ActiveTrackId == id);

            var reference = RenderAmplitude(mixer, format);
            var normal = Find<PlaybackValueSlider>("Player.NowPlaying.Volume");
            var normalAmplitude = await SampleVolumeAsync(normal, 25);
            await Click("Player.Presentation.Open");
            await Assert.IsAssignableFrom<Task>(models.Shell.OpenPresentationChooserCommand.ExecutionTask).WaitAsync(token);
            await Click("Player.Presentation.Choose.BoundedVisualization");
            await Assert.IsAssignableFrom<Task>(models.Shell.ChangePresentationCommand.ExecutionTask).WaitAsync(token);
            Assert.Equal(PresentationMode.BoundedVisualization, models.Shell.State?.Mode);
            RemoteControlIntegrationTests.CaptureEvidence(window, "live-audio-bounded-entry.png");
            await Click("SCR17.C01");
            await Assert.IsAssignableFrom<Task>(models.Shell.ChangePresentationCommand.ExecutionTask).WaitAsync(token);
            Assert.Equal(WindowState.FullScreen, window.WindowState);
            var full = Find<PlaybackValueSlider>("Player.FullVisualization.Volume");
            var fullInitialPercent = full.Value;
            var surface = Find<VisualizationSurface>("Player.Visualization.Values");
            RenderAmplitude(mixer, format);
            var initialSpectrum = await ObserveSpectrumAsync(surface);
            RemoteControlIntegrationTests.CaptureEvidence(window, "live-audio-fullscreen-volume-inherited.png");
            var fullAmplitude = await SampleVolumeAsync(full, 70);
            var adjustedSpectrum = await ObserveSpectrumAsync(surface);
            var liveSpectrum = initialSpectrum && adjustedSpectrum;
            RemoteControlIntegrationTests.CaptureEvidence(window, "live-audio-fullscreen-volume.png");
            await Click("SCR18.C01");
            await Assert.IsAssignableFrom<Task>(models.Shell.ChangePresentationCommand.ExecutionTask).WaitAsync(token);
            Assert.NotEqual(WindowState.FullScreen, window.WindowState);
            Assert.Equal(PresentationMode.BoundedVisualization, models.Shell.State?.Mode);
            RemoteControlIntegrationTests.CaptureEvidence(window, "live-audio-bounded-restored.png");
            await Click("SCR17.C02");
            await Assert.IsAssignableFrom<Task>(models.Shell.ChangePresentationCommand.ExecutionTask).WaitAsync(token);
            Assert.True(normal.IsEffectivelyVisible);
            var restoredPercent = normal.Value;
            await Click("Player.NowPlaying.Equalizer");
            var band = Find<Slider>("Player.Equalizer.Band.5");
            Assert.Equal("1k Hz", AutomationProperties.GetName(band));
            var boostAmplitude = await SampleBandAsync(band, 6);
            var cutAmplitude = await SampleBandAsync(band, -6);
            await Click("Player.Equalizer.Bypass");
            await Assert.IsAssignableFrom<Task>(models.Player.SetEqBypassCommand.ExecutionTask).WaitAsync(token);
            var bypassAmplitude = RenderAmplitude(mixer, format);
            RemoteControlIntegrationTests.CaptureEvidence(window, "live-audio-equalizer-bypassed.png");

            var latest = Assert.IsType<PlaybackState>(models.Player.State);
            var clock = Assert.IsType<Outcome<DeckState>.Success>(await decks.ReadAsync(DeckId.A, id, token)).Value;
            var samePlayback = latest.SessionId == started.SessionId && latest.ActiveTrackId == started.ActiveTrackId &&
                latest.ActiveQueueEntryId == started.ActiveQueueEntryId && latest.Status == TransportStatus.Playing &&
                latest.Queue.Entries.SequenceEqual(started.Queue.Entries) && clock.Position > started.Position;
            var measured = new AudioObservation(reference, normalAmplitude / reference, fullAmplitude / reference, fullInitialPercent,
                restoredPercent, boostAmplitude / fullAmplitude, cutAmplitude / fullAmplitude, liveSpectrum, bypassAmplitude / fullAmplitude,
                band.Value, samePlayback);
            report(string.Create(CultureInfo.InvariantCulture,
                $"PCM RMS baseline={measured.BaselineAmplitude:F6}; volume ratios normal={measured.NormalGainRatio:F4}, fullscreen={measured.FullGainRatio:F4}; EQ ratios boost={measured.EqBoostRatio:F4}, cut={measured.EqCutRatio:F4}, bypass={measured.BypassRatio:F4}; live spectrum={measured.LiveSpectrum}; same occurrence={measured.SamePlayback}"));
            AssertLiveAudio(measured);

            T Find<T>(string name) where T : Control => Assert.Single(window.GetVisualDescendants().OfType<T>(),
                control => control.IsEffectivelyVisible && AutomationProperties.GetAutomationId(control) == name);

            async Task Click(string name)
            {
                window.UpdateLayout();
                var tree = await remote.GetSnapshotAsync(new GetSnapshotRequest(), headers, DateTime.UtcNow.AddSeconds(15), token);
                var node = Assert.Single(tree.Nodes, item => item.AutomationId == name && item.IsVisible && item.IsEnabled);
                var clicked = await remote.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, DateTime.UtcNow.AddSeconds(15), token);
                Assert.True(clicked.Succeeded, clicked.Message);
            }

            async Task<double> SampleVolumeAsync(PlaybackValueSlider slider, double percent)
            {
                Assert.True(slider.IsEffectivelyEnabled);
                slider.Begin();
                try
                {
                    slider.Value = percent;
                    await Assert.IsAssignableFrom<Task>(models.Player.SetVolumeCommand.ExecutionTask).WaitAsync(token);
                    return RenderAmplitude(mixer, format);
                }
                finally { await slider.EndAsync(); }
            }

            async Task<double> SampleBandAsync(Slider slider, double gain)
            {
                Assert.True(slider.IsEffectivelyEnabled);
                slider.Value = gain;
                await Assert.IsAssignableFrom<Task>(models.Player.ApplyEqualizerCommand.ExecutionTask).WaitAsync(token);
                return RenderAmplitude(mixer, format);
            }

            async Task<bool> ObserveSpectrumAsync(VisualizationSurface plot)
            {
                if (visualization.ReadLatest(0) is not { } rendered)
                    return false;
                var timer = Stopwatch.StartNew();
                while (timer.Elapsed < TimeSpan.FromMilliseconds(350))
                {
                    if (models.Extensions.Visualization?.Frame?.Sequence >= rendered.Sequence &&
                        plot.Levels.Length == PlaybackVisualizationFrame.SpectrumBands && plot.Levels.Any(static level => level > 0.01f))
                        return true;
                    await Task.Delay(15, token);
                }
                return false;
            }
        }, token);
    }

    /// <summary>Measures RMS after the beginning of the rendered block to let the filters settle.</summary>
    /// <remarks>2026-11-27: Measure the mixer's PCM output directly for FR-PLAYER-001#ac-mix.</remarks>
    private static double RenderAmplitude(Mixer mixer, AudioFormat format)
    {
        var buffer = new float[format.SampleRate * format.Channels / 10];
        mixer.Process(buffer, format.Channels);
        var steady = buffer.AsSpan(buffer.Length / 2);
        double energy = 0;
        foreach (var sample in steady)
            energy += (double)sample * sample;
        return Math.Sqrt(energy / steady.Length);
    }

    /// <summary>Adapts the production transport and mix target to the desktop's test-owned output graph.</summary>
    /// <remarks>2026-11-27: Use the actual decoder, deck clocks, master gain and equalizer without a system sound device for TEST-PLAYER-002.</remarks>
    /// <remarks>2026-11-27: Share this output fixture with TEST-LIBRARY-002 so an offline playback capture retains the normal player controls.</remarks>
    internal sealed class RenderedDesktopAudio(SoundFlowPlaybackTransport transport, SoundFlowVisualizationCapture visualization)
        : IDesktopPlaybackOutput, IPlaybackMixTarget, IPlaybackVisualizationSource
    {
        /// <inheritdoc />
        public Task<Outcome<DeckState>> ChangeAsync(DeckId deck, Guid trackId, TimeSpan? startPosition, TransportStatus status, CancellationToken token) =>
            transport.ChangeAsync(deck, trackId, startPosition, status, token);

        /// <inheritdoc />
        public Task<Outcome<DeckState>> SeekAsync(DeckId deck, Guid trackId, TimeSpan position, CancellationToken token) =>
            transport.SeekAsync(deck, trackId, position, token);

        /// <inheritdoc />
        public Task<Outcome<DeckState>> ReadAsync(DeckId deck, Guid trackId, CancellationToken token) =>
            transport.ReadAsync(deck, trackId, token);

        /// <inheritdoc />
        public Task<Outcome<bool>> ApplyMixAsync(PlaybackMixSettings mix, bool abandonAutomaticFade, CancellationToken token) =>
            transport.ApplyMixAsync(mix, abandonAutomaticFade, token);

        /// <inheritdoc />
        public PlaybackVisualizationFrame? ReadLatest(long afterSequence) => visualization.ReadLatest(afterSequence);

        /// <inheritdoc />
        public void Dispose() { }
    }

    /// <summary>Captures live tone measurements and the visible control state of the shared playback session.</summary>
    /// <remarks>2026-11-27: Use one observation shape for both controlled fixtures and native SoundFlow under TEST-PLAYER-002.</remarks>
    private sealed record AudioObservation(double BaselineAmplitude, double NormalGainRatio, double FullGainRatio, double FullInitialPercent,
        double RestoredPercent, double EqBoostRatio, double EqCutRatio, bool LiveSpectrum, double BypassRatio, double BypassedBand, bool SamePlayback);
}
