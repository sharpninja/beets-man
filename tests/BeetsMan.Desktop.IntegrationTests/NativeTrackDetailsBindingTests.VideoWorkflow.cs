using System.Collections.Concurrent;
using System.Collections.Immutable;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Adapters.Playback;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Extensions;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Tests;
using BeetsMan.Desktop.Views;
using LiteDB;
using SoundFlow.Components;
using SoundFlow.Structs;
using Xunit;
using SampleFormat = SoundFlow.Enums.SampleFormat;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeTrackDetailsBindingTests
{
    /// <summary>Uses the real chooser, worker IPC, preference repository and playback coordinator for both matches.</summary>
    /// <remarks>2026-12-29: Bind the save, reopen, chooser cancellation, preview cancellation, clear and natural-end cases for TEST-MUSICVIDEO-001#ac-mock-then-bind.</remarks>
    /// <remarks>2026-12-30: Bind repeated offline and no-match lookup through Done and reopen for TEST-MUSICVIDEO-001#ac-video-repeat-lookup-binding.</remarks>
    /// <remarks>2026-12-31: Verify the versioned active-exit diagnostic and keep its correlation through recovery for TEST-PLUGINS-002.</remarks>
    [Theory]
    [InlineData(0, true, "video-offline", "The video provider is offline.")]
    [InlineData(0, false, "video-no-matches", "No matching videos were found.")]
    [InlineData(1, true, "video-no-matches", "No matching videos were found.")]
    [InlineData(1, false, "video-offline", "The video provider is offline.")]
    public async Task YouTubeVisualizationUsesOneAudioSourceForBothSavedChoices(int choiceIndex, bool initiallyPlaying,
        string firstLookupMode, string firstLookupMessage)
    {
        var token = TestContext.Current.CancellationToken;
        using var workerFixture = new PluginWorkerIntegrationTests();
        var (factory, package) = await workerFixture.PrepareAsync(firstLookupMode);
        var controlledFactory = new ControlledVideoWorkerFactory(factory);
        var diagnostics = new ConcurrentQueue<(PluginPackage Package, PluginWorkerFailure Failure)>();
        await using var workers = new PluginWorkerSupervisor(controlledFactory,
            reportFailure: (failedPackage, failure) => diagnostics.Enqueue((failedPackage, failure)));
        var registry = new PluginRegistrySnapshot(1, [package]);
        await WaitForVideoWorker(workers, registry, token);

        var ui = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await ui.Dispatch(async () =>
        {
            var folder = Directory.CreateTempSubdirectory("beets-mounted-video-choice-");
            try
            {
                var fixture = await OpenAsync(folder, token, withAlternate: true);
                using var database = fixture.Database;
                using var model = fixture.Model;
                await model.OpenCommand.ExecuteAsync(fixture.Track);
                var snapshot = Assert.IsType<NativeTrackDetailsSnapshot>(model.Snapshot);
                var key = VideoChoiceView.RecordingOf(snapshot);
                var otherTrack = fixture.Alternate!.Value;
                var audioPath = Path.Combine(folder.FullName, "video-output.db");
                using (LiteDbDesktopPlaylistStore.Open(audioPath, true)) { }
                using (var seed = new LiteDatabase(audioPath))
                {
                    var catalog = seed.GetCollection<BsonDocument>("catalog_tracks");
                    foreach (var track in new[] { fixture.Track, otherTrack })
                    {
                        var file = $"{track:N}-test-tone.wav";
                        SoundFlowSeekIntegrationTests.WriteWave(Path.Combine(folder.FullName, file), frequency: 440, seconds: 35);
                        catalog.Insert(new BsonDocument
                        {
                            ["_id"] = track, ["LibraryId"] = key.LibraryId, ["RelativePath"] = file,
                            ["Title"] = track == fixture.Track ? "Night Drive" : "Grey Streets"
                        });
                    }
                }
                using var recordings = LiteDbDesktopPlaylistStore.Open(audioPath, false);
                using var engine = SoundFlowDecks.CreateEngine();
                var format = AudioFormat.Dvd with { Format = SampleFormat.F32 };
                using var mixer = new Mixer(engine, format);
                using var decks = new SoundFlowDecks(engine, mixer, format, static () => { });
                var owner = new LiteDbCatalogReader(recordings, key.LibraryId, folder.FullName, () => true);
                var audio = new MountedVideoAudio(new SoundFlowPlaybackTransport(owner, decks), mixer, format.Channels);
                var origin = Guid.NewGuid();
                var session = fixture.Playback.SessionId;
                var initial = new PlaybackState(session, 0, new(0, [], false), PlaybackCapabilities.Transport | PlaybackCapabilities.Seek,
                    TransportStatus.Stopped);
                var handlers = new PlaybackSessionHandlers(initial, DeckId.A, audio, database);
                var bus = handlers.Register(new RequestDispatcher.Builder()
                    .RegisterQuery<GetPluginState, PluginState>(new ObservedVideoRegistry(workers, registry))).Build();

                using var player = new PlaybackViewModel(new(bus, new AvaloniaUiScheduler()), fixture.Playback);
                _ = await Send(new EnqueueTracks(session, [fixture.Track, otherTrack], EnqueueMode.PlayNow));
                await WaitFor(audio.HasSignal, "The real SoundFlow mixer did not render the fixture tone.", token);
                var original = await Send(new Seek(session, fixture.Track, TimeSpan.FromSeconds(24)));
                if (!initiallyPlaying)
                    original = await Send(new Transport(session, TransportAction.Pause));
                await player.ReceiveAsync(original);

                var foreignKey = key with { RecordingId = otherTrack };
                var other = Read(await database.SaveVideoPreferenceAsync(foreignKey, "fixture_999", 0, token, "Other recording"));
                var attempts = new List<ObservedEmbed>();
                string? blockCode = null;
                var video = new VideoChoiceView(new(bus, origin, workers, database, handlers,
                    Path.Combine(folder.FullName, "browser")), player, (host, id, terminal) =>
                {
                    var attempt = new ObservedEmbed(host, id, terminal, blockCode, () =>
                    {
                        Assert.Equal(TransportStatus.Paused, audio.Status);
                        Assert.False(audio.HasSignal());
                    });
                    attempts.Add(attempt);
                    return attempt;
                });
                var details = new NativeTrackDetailsDialog(model, () => [], video.OpenFromDetailsAsync, video.ReadPreferenceAsync);
                video.PreferenceChanged += details.ShowVideoPreference;
                var transportBar = new PlaybackBar(player, _ => null);
                transportBar.ApplyPresentation(PresentationMode.FullNowPlaying);
                var workspace = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
                workspace.Children.Add(new Grid { Children = { details.Dialog, video.Dialog } });
                Grid.SetRow(transportBar, 1);
                workspace.Children.Add(transportBar);
                var window = new Window { Width = 1160, Height = 850, Content = workspace };
                var expected = new[] { "fixture_001", "fixture_002" };
                var titles = new[] { "First fixture", "Second fixture" };
                var chosen = expected[choiceIndex];
                var replacement = expected[1 - choiceIndex];
                var resumes = initiallyPlaying ? 1 : 0;
                await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, unusedDeadline) =>
                {
                    await details.OpenAsync(fixture.Track);
                    await VideoLookupRepeatsFailureThroughDoneAndReopenBeforeRecovery();
                    await Choose(choiceIndex);
                    await Click("Video.Preview");
                    await WaitFor(() => Text(video.Dialog, "Video.Status") == "Playing embedded video", "The selected preview did not start.", token);
                    Assert.Equal(chosen, Assert.Single(attempts).VideoId);
                    Assert.True(attempts[^1].Audible);
                    AssertAudio(TransportStatus.Paused);
                    await Click("Video.Preference.Save");
                    await WaitFor(() => Text(details.Dialog, "TrackDetails.Video.Preference") == $"Preferred video: {titles[choiceIndex]}",
                        "The selected preference did not project to Track Details.", token);
                    await AssertSaved(chosen);

                    var beforeEnd = LocalStarts();
                    var ended = attempts[^1];
                    ended.ReportEnd();
                    await WaitFor(() => Text(video.Dialog, "Video.Status") == "Video ended.", "The active embed did not finish.", token);
                    Assert.Equal(resumes, LocalStarts() - beforeEnd);
                    AssertAudio(original.Status);
                    ended.ReportEnd();
                    await CloseChooser();
                    Assert.Equal(resumes, LocalStarts() - beforeEnd);

                    var beforeCancel = audio.Events.ToArray();
                    await OpenChooser();
                    await Click("Video.Search");
                    await Choose(1 - choiceIndex);
                    await CloseChooser();
                    Assert.Equal(beforeCancel.AsEnumerable(), audio.Events.AsEnumerable());
                    await AssertSaved(chosen);
                    AssertAudio(original.Status);

                    await OpenChooser();
                    await Click("Video.Search");
                    await Choose(1 - choiceIndex);
                    await Click("Video.Preview");
                    await WaitFor(() => Text(video.Dialog, "Video.Status") == "Playing embedded video", "The alternate preview did not start.", token);
                    Assert.Equal(replacement, attempts[^1].VideoId);
                    var beforePreviewCancel = LocalStarts();
                    await CloseChooser();
                    Assert.Equal(resumes, LocalStarts() - beforePreviewCancel);
                    await AssertSaved(chosen);
                    AssertAudio(original.Status);

                    await OpenChooser();
                    Assert.False(Find<ComboBox>("Video.Candidates").IsEffectivelyVisible);
                    await Click("Video.Preferred.Open");
                    await WaitFor(() => Text(video.Dialog, "Video.Status") == "Playing embedded video", "The saved ID did not reopen.", token);
                    Assert.Equal(chosen, attempts[^1].VideoId);
                    await Click("Video.Preference.Clear");
                    await WaitFor(() => Text(details.Dialog, "TrackDetails.Video.Preference") == "Preferred video: None",
                        "The exact preference clear did not project to Track Details.", token);
                    await AssertSaved(null);
                    var beforeClearClose = LocalStarts();
                    await CloseChooser();
                    Assert.Equal(resumes, LocalStarts() - beforeClearClose);
                    AssertAudio(original.Status);
                    Assert.Equal(other, Read(await database.ReadVideoPreferenceAsync(foreignKey, token)));

                    await VerifyDeniedPreview("video-embed-blocked", "This video does not allow embedded playback.");
                    await VerifyDeniedPreview("video-autoplay-blocked", "The embedded player blocked automatic playback.");
                    await VerifyWorkerRetirement(disable: true);
                    var enabledAgain = registry with { Revision = 3 };
                    await WaitForVideoWorker(workers, enabledAgain, token);
                    await VerifyWorkerRetirement(disable: false);
                    var stoppedWorker = Assert.Single(workers.Observe(enabledAgain).Plugins);
                    var activeExit = Assert.Single(diagnostics,
                        item => string.Equals(item.Failure.Code, "plugin-worker-exited", StringComparison.Ordinal));
                    Assert.Equal(package.Package.PluginId, activeExit.Package.PluginId);
                    Assert.Equal(package.Package.Version, activeExit.Package.Version);
                    Assert.Equal(PluginWorkerStatus.Failed, stoppedWorker.Worker);
                    Assert.Equal(activeExit.Failure, stoppedWorker.LastFailure);
                    Assert.NotEqual(Guid.Empty, activeExit.Failure.CorrelationId);
                    var recoveredRegistry = registry with { Revision = 4 };
                    _ = Read(workers.Restart(recoveredRegistry, package.Package.PluginId, package.Package.Version));
                    await WaitForVideoWorker(workers, recoveredRegistry, token);
                    var recoveredWorker = Assert.Single(workers.Observe(recoveredRegistry).Plugins);
                    Assert.Equal(activeExit.Failure, recoveredWorker.LastFailure);
                    Assert.True(recoveredWorker.LastResponseAt >= activeExit.Failure.OccurredAt);
                    TestContext.Current.TestOutputHelper?.WriteLine(
                        $"Active embed worker recovery: initial={original.Status}, plugin={activeExit.Package.PluginId}, " +
                        $"version={activeExit.Package.Version}, failure={activeExit.Failure.Code}, " +
                        $"correlation={activeExit.Failure.CorrelationId}, recovered={recoveredWorker.Worker}");
                    await OpenChooser();
                    await CloseChooser();
                    if (initiallyPlaying)
                        await WaitFor(audio.HasSignal, "The retained recording did not return to the real mixer.", token);
                    else
                        Assert.False(audio.HasSignal());
                    await VerifyRapidNext();
                    Assert.All(attempts, attempt => Assert.False(attempt.Audible));

                    async Task VerifyWorkerRetirement(bool disable)
                    {
                        await OpenChooser();
                        await Choose(choiceIndex);
                        await Click("Video.Preview");
                        await WaitFor(() => Text(video.Dialog, "Video.Status") == "Playing embedded video", "The recovery preview did not start.", token);
                        var old = attempts[^1];
                        var beforeRelease = LocalStarts();
                        if (disable)
                        {
                            var disabled = workers.Observe(registry with { Revision = 2, Versions = [package with { Enabled = false }] });
                            Assert.False(Assert.Single(disabled.Plugins).Enabled);
                        }
                        else
                        {
                            var process = Assert.IsType<ControlledVideoWorker>(controlledFactory.Active);
                            process.Dispose();
                            Assert.True(process.HasExited);
                        }
                        await player.ReceiveAsync(await Send(new AdvancePlayback(session)));
                        Assert.False(old.Audible);
                        AssertAudio(original.Status);
                        Assert.Equal(resumes, LocalStarts() - beforeRelease);
                        old.ReportEnd();
                        await CloseChooser();
                        Assert.Equal(resumes, LocalStarts() - beforeRelease);
                    }

                    async Task VerifyRapidNext()
                    {
                        var process = Assert.IsType<ControlledVideoWorker>(controlledFactory.Active);
                        var held = process.HoldNextLookup();
                        try
                        {
                            var count = attempts.Count;
                            await Click("TrackDetails.Video");
                            await held.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
                            Assert.False(Find<ComboBox>("Video.Candidates").IsEffectivelyVisible);
                            var next = await Send(new Transport(session, TransportAction.Next));
                            Assert.Equal(otherTrack, next.ActiveTrackId);
                            Assert.NotEqual(original.ActiveQueueEntryId, next.ActiveQueueEntryId);
                            next = await Send(new Seek(session, otherTrack, TimeSpan.FromSeconds(13)));
                            await player.ReceiveAsync(next);
                            var eventsAfterNext = audio.Events.ToArray();
                            held.Release.TrySetResult();
                            await WaitFor(() => !video.Dialog.IsVisible, "The retired lookup held its obsolete chooser open.", token);
                            Assert.Equal(count, attempts.Count);
                            Assert.Equal(eventsAfterNext.AsEnumerable(), audio.Events.AsEnumerable());
                            var state = Assert.IsType<PlaybackState>(player.State);
                            Assert.Equal(next.ActiveTrackId, state.ActiveTrackId);
                            Assert.Equal(next.ActiveQueueEntryId, state.ActiveQueueEntryId);
                            Assert.Equal(next.Position, state.Position);
                            Assert.Equal(next.Status, state.Status);
                        }
                        finally
                        {
                            held.Release.TrySetResult();
                        }
                    }

                    async Task VerifyDeniedPreview(string code, string reason)
                    {
                        blockCode = code;
                        await OpenChooser();
                        await Choose(choiceIndex);
                        for (var retry = 0; retry < 2; retry++)
                        {
                            var attemptCount = attempts.Count;
                            await Click("Video.Preview");
                            await WaitFor(() => attempts.Count == attemptCount + 1 && Text(video.Dialog, "Video.Status") == reason,
                                "The denied attempt did not report its reason.", token);
                            Assert.Equal(chosen, attempts[^1].VideoId);
                            Assert.Equal(chosen, Assert.IsType<VideoCandidate>(Find<ComboBox>("Video.Candidates").SelectedItem).VideoId);
                            AssertAudio(original.Status);
                        }
                        Assert.Equal("Done", Find<Button>("Video.Close").Content);
                        var beforeDone = audio.Events.ToArray();
                        await CloseChooser();
                        Assert.Equal(beforeDone.AsEnumerable(), audio.Events.AsEnumerable());
                        await AssertSaved(null);
                        blockCode = null;
                    }

                    async Task VideoLookupRepeatsFailureThroughDoneAndReopenBeforeRecovery()
                    {
                        var worker = Assert.IsType<ControlledVideoWorker>(controlledFactory.Active);
                        var beforeLookup = audio.Events.ToArray();
                        for (var expectedCount = 1; expectedCount <= 2; expectedCount++)
                        {
                            await Click("TrackDetails.Video");
                            await WaitFor(() => Text(video.Dialog, "Video.Status") == firstLookupMessage,
                                "The newly opened chooser did not report the expected lookup failure.", token);
                            VerifyLookup(expectedCount, firstLookupMessage, candidatesVisible: false);
                            Assert.Equal("Done", Find<Button>("Video.Close").Content);
                            await CloseChooser();
                            Assert.Equal(beforeLookup.AsEnumerable(), audio.Events.AsEnumerable());
                            AssertAudio(original.Status);
                        }
                        await Click("TrackDetails.Video");
                        const string ready = "Choose a video to play.";
                        await WaitFor(() => Text(video.Dialog, "Video.Status") == ready,
                            "The new successful lookup did not open choices.", token);
                        VerifyLookup(3, ready, candidatesVisible: true);

                        void VerifyLookup(int expectedCount, string message, bool candidatesVisible)
                        {
                            var requests = worker.LookupSubjects.ToArray();
                            var lookup = requests[^1];
                            Assert.Equal(key, lookup.Recording);
                            Assert.Equal(original.ActiveQueueEntryId, lookup.EntryId);
                            var observed = Assert.IsType<PlaybackState>(player.State);
                            Task6RecoveryAssertions.VerifyLookup(new(requests.Length, Text(video.Dialog, "Video.Status"),
                                Find<ComboBox>("Video.Candidates").IsEffectivelyVisible, lookup.Recording.RecordingId,
                                observed.ActiveQueueEntryId, observed.Position, observed.Status, audio.Events.Count - beforeLookup.Length),
                                expectedCount, message, candidatesVisible, key.RecordingId, original.ActiveQueueEntryId,
                                original.Position, original.Status);
                            AssertAudio(original.Status);
                        }
                    }

                    async Task OpenChooser()
                    {
                        await Click("TrackDetails.Video");
                        for (var remainingFailures = 2; remainingFailures > 0; remainingFailures--)
                        {
                            await WaitFor(() => HasChoice() || Text(video.Dialog, "Video.Status") == firstLookupMessage,
                                "The chooser did not expose the fresh worker's lookup result.", token);
                            if (HasChoice())
                                return;
                            // A replacement test worker starts its independently scripted lookup sequence again.
                            await Click("Video.Search");
                        }
                        await WaitFor(HasChoice, "The chooser did not expose matches or the saved preference.", token);
                        bool HasChoice() => Text(video.Dialog, "Video.Status") is "Choose a video to play." ||
                            Text(video.Dialog, "Video.Status")?.StartsWith("Preferred video:", StringComparison.Ordinal) == true;
                    }

                    async Task Choose(int index)
                    {
                        var candidates = Find<ComboBox>("Video.Candidates");
                        await WaitFor(() => candidates.Items.Count == 2, "The worker did not return both candidates.", token);
                        Assert.Equal(expected, candidates.Items.OfType<VideoCandidate>().Select(candidate => candidate.VideoId));
                        candidates.SelectedIndex = index;
                    }

                    async Task CloseChooser()
                    {
                        await Click("Video.Close");
                        await WaitFor(() => !video.Dialog.IsVisible, "The chooser did not release its player.", token);
                    }

                    async Task Click(string id)
                    {
                        window.UpdateLayout();
                        // 2026-12-29: Give each chooser action its own request budget for TEST-MUSICVIDEO-001.
                        var deadline = DateTime.UtcNow.AddSeconds(15);
                        var nodes = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                        var node = Assert.Single(nodes.Nodes, item => item.AutomationId == id && item.IsVisible && item.IsEnabled);
                        var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
                        Assert.True(result.Succeeded, result.Message);
                    }

                    T Find<T>(string id) where T : Control => Assert.Single(video.Dialog.GetVisualDescendants().OfType<T>(),
                        item => AutomationProperties.GetAutomationId(item) == id);
                }, token, maxSnapshotBytes: 16 * 1024 * 1024);

                void AssertAudio(TransportStatus status)
                {
                    var state = Assert.IsType<PlaybackState>(player.State);
                    Assert.Equal(status, state.Status);
                    Assert.Equal(status, audio.Status);
                    Assert.Equal(original.ActiveQueueEntryId, state.ActiveQueueEntryId);
                    Assert.Equal(original.ActiveTrackId, state.ActiveTrackId);
                    Assert.Equal(original.Position, state.Position);
                    var playPause = Assert.Single(transportBar.GetVisualDescendants().OfType<Button>(),
                        control => AutomationProperties.GetAutomationId(control) == "Player.FullNowPlaying.PlayPause");
                    Assert.Equal(status == TransportStatus.Playing ? "Pause" : "Play", AutomationProperties.GetName(playPause));
                }

                int LocalStarts() => audio.Events.Count(item => item == TransportStatus.Playing);

                async Task AssertSaved(string? id)
                {
                    Assert.Equal(id, Read(await database.ReadVideoPreferenceAsync(key, token)).VideoId);
                }

                async Task<PlaybackState> Send(ICommand<PlaybackState> command) =>
                    Read(await bus.SendAsync(command, new(new(Guid.NewGuid(), origin), Guid.NewGuid()), token));
            }
            finally
            {
                folder.Delete(recursive: true);
            }
            return true;
        }, token);

        static T Read<T>(Outcome<T> result) => Assert.IsType<Outcome<T>.Success>(result).Value;
    }

    /// <summary>Observes real SoundFlow transport commands and renders the real local mixer at the browser boundary.</summary>
    /// <remarks>2026-12-29: Verify actual local audio silence and recovery inside TEST-MUSICVIDEO-001#ac-mock-then-bind.</remarks>
    private sealed class MountedVideoAudio(SoundFlowPlaybackTransport transport, Mixer mixer, int channels) : IPlaybackTransportTarget
    {
        internal List<TransportStatus> Events { get; } = [];
        internal TransportStatus Status => Events.Count > 0 ? Events[^1] : TransportStatus.Stopped;

        internal bool HasSignal()
        {
            var samples = new float[480 * channels];
            mixer.Process(samples, channels);
            return samples.Any(sample => Math.Abs(sample) > 0.01f);
        }

        /// <inheritdoc />
        public async Task<Outcome<DeckState>> ChangeAsync(DeckId deck, Guid trackId, TimeSpan? position, TransportStatus status,
            CancellationToken token)
        {
            var applied = await transport.ChangeAsync(deck, trackId, position, status, token).ConfigureAwait(false);
            if (applied is Outcome<DeckState>.Success result)
                Events.Add(result.Value.Status);
            return applied;
        }

        /// <inheritdoc />
        public Task<Outcome<DeckState>> ReadAsync(DeckId deck, Guid trackId, CancellationToken token) =>
            transport.ReadAsync(deck, trackId, token);

        /// <inheritdoc />
        public Task<Outcome<DeckState>> SeekAsync(DeckId deck, Guid trackId, TimeSpan position, CancellationToken token) =>
            transport.SeekAsync(deck, trackId, position, token);
    }

    /// <summary>Waits until the real process has negotiated its contribution or reports its specific startup failure.</summary>
    /// <remarks>2026-12-29: Capture the actual worker status for TEST-MUSICVIDEO-001#ac-mock-then-bind.</remarks>
    private static async Task WaitForVideoWorker(PluginWorkerSupervisor workers, PluginRegistrySnapshot registry, CancellationToken token)
    {
        var current = Assert.Single(workers.Observe(registry).Plugins);
        for (var attempt = 0; attempt < 250 && current.Worker == PluginWorkerStatus.Starting; attempt++)
        {
            await Task.Delay(20, token);
            current = Assert.Single(workers.Observe(registry).Plugins);
        }
        Assert.True(current.Worker == PluginWorkerStatus.Ready,
            $"Video worker {current.Worker}, enabled {current.Enabled}, trust {current.Trust}, compatible {current.Compatible}, failure {current.FailureCode}.");
    }

    /// <summary>Waits for an observed worker, preference or mounted control state.</summary>
    /// <remarks>2026-12-29: Synchronize the end-to-end observations for TEST-MUSICVIDEO-001#ac-mock-then-bind.</remarks>
    private static async Task WaitFor(Func<bool> observed, string failure, CancellationToken token)
    {
        for (var attempt = 0; attempt < 250 && !observed(); attempt++)
            await Task.Delay(20, token);
        Assert.True(observed(), failure);
    }

    /// <summary>Projects the real supervisor's state for the chooser's exact worker activation.</summary>
    /// <remarks>2026-12-29: Use the actual negotiated contribution for TEST-MUSICVIDEO-001#ac-mock-then-bind.</remarks>
    private sealed class ObservedVideoRegistry(PluginWorkerSupervisor workers, PluginRegistrySnapshot registry) : IQueryHandler<GetPluginState, PluginState>
    {
        /// <inheritdoc />
        public Task<Outcome<PluginState>> HandleAsync(GetPluginState query, RequestContext context, CancellationToken token) =>
            Task.FromResult<Outcome<PluginState>>(new Outcome<PluginState>.Success(workers.Observe(registry)));
    }

    /// <summary>Captures the exact worker process negotiated by the production supervisor.</summary>
    /// <remarks>2026-12-29: Trigger real fixture process retirement for TEST-MUSICVIDEO-001#ac-mock-then-bind.</remarks>
    private sealed class ControlledVideoWorkerFactory(IPluginWorkerFactory inner) : IPluginWorkerFactory
    {
        internal ControlledVideoWorker? Active { get; private set; }

        /// <inheritdoc />
        public async Task<Outcome<IPluginWorker>> StartAsync(InstalledPluginPackage package, CancellationToken token)
        {
            var started = await inner.StartAsync(package, token).ConfigureAwait(false);
            if (started is not Outcome<IPluginWorker>.Success success)
                return started;
            var worker = new ControlledVideoWorker(success.Value);
            Active = worker;
            return new Outcome<IPluginWorker>.Success(worker);
        }
    }

    /// <summary>Delays one completed IPC response between the live worker and the supervisor.</summary>
    /// <remarks>2026-12-29: Deliver a deterministically late result for FR-MUSICVIDEO-001#ac-video-choice without replacing worker protocol handling.</remarks>
    private sealed class ControlledVideoWorker(IPluginWorker actual) : IPluginWorker
    {
        private LookupGate? pending;
        /// <summary>Records actual lookup subjects forwarded to the worker for TEST-MUSICVIDEO-001#ac-video-repeat-lookup-binding.</summary>
        internal ConcurrentQueue<VideoLookupSubject> LookupSubjects { get; } = new();
        public ImmutableArray<PluginContribution> Contributions => actual.Contributions;
        public ImmutableArray<string> Visualizations => actual.Visualizations;
        public bool HasExited => actual.HasExited;
        public string? FailureCode => actual.FailureCode;
        public DateTimeOffset? LastResponseAt => actual.LastResponseAt;

        internal LookupGate HoldNextLookup()
        {
            var next = new LookupGate();
            Assert.Null(Interlocked.Exchange(ref pending, next));
            return next;
        }

        /// <inheritdoc />
        public async Task<Outcome<PluginVideoMatches>> LookupVideoAsync(VideoContributionReference source, VideoLookupSubject subject, CancellationToken token)
        {
            LookupSubjects.Enqueue(subject);
            var held = Interlocked.Exchange(ref pending, null);
            var result = await actual.LookupVideoAsync(source, subject, token).ConfigureAwait(false);
            if (held is not null)
            {
                held.Arrived.TrySetResult();
                await held.Release.Task.WaitAsync(token).ConfigureAwait(false);
            }
            return result;
        }

        /// <inheritdoc />
        public Task<Outcome<PluginWorkerActionResult>> InvokeActionAsync(Guid operationId, string contributionId,
            ImmutableDictionary<string, string> arguments, CancellationToken token) =>
            actual.InvokeActionAsync(operationId, contributionId, arguments, token);

        /// <inheritdoc />
        public Task<Outcome<ImmutableArray<float>?>> RenderVisualizationAsync(Guid sessionId, string contributionId,
            PlaybackVisualizationFrame frame, CancellationToken token) =>
            actual.RenderVisualizationAsync(sessionId, contributionId, frame, token);

        /// <inheritdoc />
        public void Dispose() => actual.Dispose();
    }

    /// <summary>Synchronizes delivery of a real but deliberately delayed worker response.</summary>
    /// <remarks>2026-12-29: Keep rapid Next deterministic for TEST-MUSICVIDEO-001#ac-mock-then-bind.</remarks>
    private sealed class LookupGate
    {
        internal TaskCompletionSource Arrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Records browser attachment and audio ownership without contacting a provider or loading music.</summary>
    /// <remarks>2026-12-29: Keep embed acknowledgements deterministic for FR-MUSICVIDEO-001#ac-single-source-fallback.</remarks>
    private sealed class ObservedEmbed(Border host, string id, Action<Guid, string> terminal, string? blockCode, Action assertLocalPaused) :
        ISuspendableEmbeddedVideoAudio
    {
        /// <inheritdoc />
        public Guid AttemptId { get; } = Guid.NewGuid();
        internal string VideoId => id;
        internal bool Audible { get; private set; }
        internal void ReportEnd() => terminal(AttemptId, "video-ended");

        /// <inheritdoc />
        public async Task<Outcome<bool>> StartAsync(CancellationToken token)
        {
            assertLocalPaused();
            if (blockCode is not null)
                return new Outcome<bool>.DependencyFailure(blockCode, true);
            await Dispatcher.UIThread.InvokeAsync(() => host.Child = new TextBlock { Text = id });
            Audible = true;
            return new Outcome<bool>.Success(true);
        }

        /// <inheritdoc />
        public async Task<Outcome<bool>> StopAsync(CancellationToken token)
        {
            assertLocalPaused();
            Audible = false;
            await Dispatcher.UIThread.InvokeAsync(() => host.Child = null);
            return new Outcome<bool>.Success(true);
        }

        /// <inheritdoc />
        public Task<Outcome<bool>> SuspendAsync(CancellationToken token)
        {
            Audible = false;
            return Task.FromResult<Outcome<bool>>(new Outcome<bool>.Success(true));
        }

        /// <inheritdoc />
        public Task<Outcome<bool>> ResumeAsync(CancellationToken token)
        {
            assertLocalPaused();
            Audible = true;
            return Task.FromResult<Outcome<bool>>(new Outcome<bool>.Success(true));
        }
    }
}
