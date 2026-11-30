using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;
using LiteDB;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Connects the approved Settings switch to explicit playback from Now Playing.</summary>
/// <remarks>2026-11-27: Verify STB05-5 and STB05-6 through the displayed engine, retained queue, worker launch and native CLI response for FR-CLI-001#ac-switch and TEST-CLI-002.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class CliPlaybackHandoffScreenTests
{
    private const string EngineName = "Studio CLI";
    private const string SongTitle = "Harbor Lights";
    private const string ExitCode = "cli-process-exited";

    /// <summary>Proves that the handoff checks reject an early launch, incorrect song and incorrect engine status.</summary>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("early process", "defer the worker until explicit Play")]
    [InlineData("wrong song", "continue with the same song and queue")]
    [InlineData("wrong engine", "display the active CLI engine and Playing status")]
    [Trait("Category", "Integration")]
    public void HandoffEvidenceRejectsIncorrectObservations(string fixture, string? rejection)
    {
        var queue = new QueueEntry(Guid.NewGuid(), Guid.NewGuid());
        var previous = new QueueSnapshot(5, [queue], false);
        var stopped = new PlaybackState(Guid.NewGuid(), 1, previous, PlaybackCapabilities.Transport, TransportStatus.Stopped,
            queue.TrackId, ActiveQueueEntryId: queue.EntryId, StrategyId: PlaybackStrategyIds.Cli);
        var playing = stopped with { Status = TransportStatus.Playing };
        if (fixture == "wrong song")
            playing = playing with { ActiveTrackId = Guid.NewGuid() };

        void Verify()
        {
            CheckAwaitingPlay(stopped, fixture == "early process", previous, queue);
            CheckPlaying(playing, true, previous, queue, SongTitle, fixture == "wrong engine" ? "Deck A · Playing" : "Studio CLI · Playing", "Pause");
        }

        if (rejection is null)
            Verify();
        else
            Assert.Contains(rejection, Assert.ThrowsAny<XunitException>(Verify).Message, StringComparison.Ordinal);
    }

    /// <summary>Checks the evidence for a failed first Play and the availability of a second explicit Play.</summary>
    /// <remarks>2026-11-27: Prove the exit, queue retention and retry assertions for FR-CLI-001#ac-switch and TEST-CLI-002 before reading the real worker.</remarks>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("no launch", "actually launched")]
    [InlineData("wrong track", "retain the selected queue occurrence")]
    [InlineData("playing", "CLI and transport must stay stopped")]
    [InlineData("wrong error", "show the worker exit")]
    [InlineData("disabled play", "leave Play available")]
    [Trait("Category", "Integration")]
    public void WorkerExitEvidenceRejectsIncorrectObservations(string fixture, string? rejection)
    {
        var entry = new QueueEntry(Guid.NewGuid(), Guid.NewGuid());
        var queue = new QueueSnapshot(5, [entry], false);
        var state = new PlaybackState(Guid.NewGuid(), 1, queue, PlaybackCapabilities.Transport,
            fixture == "playing" ? TransportStatus.Playing : TransportStatus.Stopped,
            fixture == "wrong track" ? Guid.NewGuid() : entry.TrackId, StrategyId: PlaybackStrategyIds.Cli,
            ActiveQueueEntryId: entry.EntryId);

        void Verify() => CheckWorkerExit(state, queue, entry, fixture != "no launch", SongTitle, "Studio CLI · Stopped",
            fixture == "wrong error" ? "cli-process-timeout" : ExitCode, fixture != "disabled play", "Play");

        if (rejection is null)
            Verify();
        else
            Assert.Contains(rejection, Assert.ThrowsAny<XunitException>(Verify).Message, StringComparison.Ordinal);
    }

    /// <summary>Drives Settings and Now Playing in one desktop and observes an independent session worker.</summary>
    /// <remarks>2026-11-27: Bind the same handoff assertions to the normal workspace and CLI process for TEST-CLI-002.</remarks>
    [Fact]
    [Trait("Category", "Integration")]
    public Task ExplicitPlayStartsTheSelectedCliWorker() => RunDesktopAsync(exitOnFirstPlay: false);

    /// <summary>Verifies a real CLI exit appears in Now Playing and a second Play starts a new worker for the same entry.</summary>
    /// <remarks>2026-11-27: Exercise the existing Play failure and replay path for FR-CLI-001#ac-switch and TEST-CLI-002 with no switch-time worker launch.</remarks>
    [Fact]
    [Trait("Category", "Integration")]
    public Task ExplicitPlayShowsWorkerExitAndAllowsAnotherPlay() => RunDesktopAsync(exitOnFirstPlay: true);

    private static async Task RunDesktopAsync(bool exitOnFirstPlay)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch<bool>(async () =>
        {
            var directory = Directory.CreateTempSubdirectory("beets-cli-handoff-");
            try
            {
                await VerifyDesktopAsync(directory, exitOnFirstPlay, token);
            }
            finally { directory.Delete(recursive: true); }
            return true;
        }, token);
    }

    private static async Task VerifyDesktopAsync(DirectoryInfo directory, bool exitOnFirstPlay, CancellationToken token)
    {
        const string filename = "Harbor Lights.mp3";
        var music = directory.CreateSubdirectory("music");
        var media = Path.Combine(music.FullName, filename);
        await File.WriteAllBytesAsync(media, [1], token);
        var marker = Path.Combine(directory.FullName, "cli-worker");
        var settings = JsonBootstrapFile.ResolveDefaults(directory.FullName, music.FullName);
        var library = Guid.NewGuid();
        var origin = Guid.NewGuid();
        var track = Guid.NewGuid();
        await using var desktop = new DesktopStartup(settings, [], library, origin, presentationScheduler: new AvaloniaUiScheduler());
        var initialized = Success(await desktop.StartAsync(token));
        var playbackSession = Assert.IsType<Guid>(initialized.PlaybackSessionId);
        Success(await desktop.StopAsync(token));
        var entry = new QueueEntry(Guid.NewGuid(), track);
        using (var store = LiteDbDesktopPlaylistStore.Open(settings.DatabasePath, allowCreate: false))
            Success(await store.SaveCheckpointAsync(new(playbackSession, 1, 2, [entry], entry.EntryId, TimeSpan.Zero, false,
                RepeatMode.Off, null), 0, token));
        using (var fixture = new LiteDatabase(settings.DatabasePath))
            fixture.GetCollection<BsonDocument>("catalog_tracks").Insert(new BsonDocument
                { ["_id"] = track, ["LibraryId"] = library, ["RelativePath"] = filename, ["Revision"] = 1L, ["Title"] = SongTitle });

        var ready = Success(await desktop.StartAsync(token));
        var dispatcher = Assert.IsAssignableFrom<IRequestDispatcher>(ready.Workspace);
        var models = Assert.IsType<DesktopPresentation>(ready.Presentation);
        var request = new RequestContext(Guid.NewGuid(), origin);
        Task<Outcome<T>> Send<T>(ICommand<T> command) => dispatcher.SendAsync(command, new(request, Guid.NewGuid()), token);
        var profile = CliRuntimeIntegrationTests.FixtureProfile(CliInvocationMode.Session, media);
        profile = profile with
        {
            Revision = 0, DisplayName = EngineName, Capabilities = PlaybackCapabilities.Transport | PlaybackCapabilities.Seek,
            Arguments = profile.Arguments.Add("-StartupMarker").Add(marker)
        };
        if (exitOnFirstPlay)
            profile = profile with { Arguments = profile.Arguments.Add("-ExitOnFirstLaunchPlay") };
        Success(await Send(new SaveCliProfile(profile, 0)));
        var queued = Assert.IsType<PlaybackState>(models.Playback.State);
        Assert.Equal(entry, Assert.Single(queued.Queue.Entries));
        var root = DesktopApp.CreateWorkspace(models);
        var window = new Window { Content = root, Width = 1120, Height = 690 };
        await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
        {
            T Find<T>(string id) where T : Control => Assert.Single(root.GetVisualDescendants().OfType<T>(),
                control => control.IsEffectivelyVisible && AutomationProperties.GetAutomationId(control) == id);

            async Task Click(string id)
            {
                window.UpdateLayout();
                var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                var target = Assert.Single(snapshot.Nodes, node => node.AutomationId == id && node.IsVisible && node.IsEnabled);
                var reply = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = target.Id }, headers, deadline, token);
                Assert.True(reply.Succeeded, reply.Message);
            }

            Task Finish(Task? action) => Assert.IsAssignableFrom<Task>(action).WaitAsync(token);

            await Click("Workspace.Settings");
            await Finish(models.Shell.NavigateCommand.ExecutionTask);
            await Click("Settings.Playback");
            await Finish(models.Settings.OpenCategoryCommand.ExecutionTask);
            await Finish(models.CliPlayback.LoadProfilesCommand.ExecutionTask);
            Assert.Contains(EngineName, Find<ComboBox>("Cli.EngineChoice").SelectedItem!.ToString(), StringComparison.Ordinal);
            await Click("SCR19.C01");
            await Finish(models.CliPlayback.ChooseEngineCommand.ExecutionTask);
            await Click("SCR21.C01");
            await Finish(models.CliPlayback.SwitchCommand.ExecutionTask);
            var stopped = Assert.IsType<PlaybackState>(models.Playback.State);
            CheckAwaitingPlay(stopped, File.Exists(marker), queued.Queue, entry);
            Assert.Equal(profile.ProfileId, stopped.StrategyProfileId);
            Assert.Equal(EngineName, Find<TextBlock>("Cli.ActiveEngine").Text);
            if (!exitOnFirstPlay)
                RemoteControlIntegrationTests.CaptureEvidence(window, "stb05-05-cli-awaits-play.png");

            await Click("Settings.Back");
            await Finish(models.Shell.NavigateCommand.ExecutionTask);
            await Click("Workspace.NowPlaying");
            await Finish(models.Shell.NavigateCommand.ExecutionTask);
            Assert.False(File.Exists(marker));
            if (exitOnFirstPlay)
                RemoteControlIntegrationTests.CaptureEvidence(window, "stb15-cli-ready-for-play.png");
            await Click("SCR12.C01");
            await Finish(models.Player.PlayPauseCommand.ExecutionTask);
            if (exitOnFirstPlay)
            {
                var play = Find<Button>("SCR12.C01");
                var reenableDeadline = DateTimeOffset.UtcNow.AddSeconds(2);
                while (!play.IsEffectivelyEnabled && DateTimeOffset.UtcNow < reenableDeadline)
                    await Task.Delay(10, token);
                var visibleError = root.GetVisualDescendants().OfType<TextBlock>()
                    .FirstOrDefault(control => control.IsEffectivelyVisible && control.Text == ExitCode)?.Text;
                RemoteControlIntegrationTests.CaptureEvidence(window, "stb15-cli-worker-exited.png");
                CheckWorkerExit(Assert.IsType<PlaybackState>(models.Playback.State), queued.Queue, entry, File.Exists(marker),
                    Find<TextBlock>("Player.NowPlaying.Title").Text, Find<TextBlock>("Player.NowPlaying.Status").Text,
                    visibleError, play.IsEffectivelyEnabled, AutomationProperties.GetName(play));
                var failedWorker = await File.ReadAllTextAsync(marker, token);
                await Click("SCR12.C01");
                await Finish(models.Player.PlayPauseCommand.ExecutionTask);
                Assert.NotEqual(failedWorker, await File.ReadAllTextAsync(marker, token));
                Assert.DoesNotContain(root.GetVisualDescendants().OfType<TextBlock>(),
                    control => control.IsEffectivelyVisible && control.Text == ExitCode);
            }
            CheckPlaying(Assert.IsType<PlaybackState>(models.Playback.State), File.Exists(marker), queued.Queue, entry,
                Find<TextBlock>("Player.NowPlaying.Title").Text, Find<TextBlock>("Player.NowPlaying.Status").Text,
                AutomationProperties.GetName(Find<Button>("SCR12.C01")));
            RemoteControlIntegrationTests.CaptureEvidence(window,
                exitOnFirstPlay ? "stb15-cli-retry-playing.png" : "stb05-06-cli-playing.png");
        }, token);
    }

    private static void CheckAwaitingPlay(PlaybackState state, bool workerStarted, QueueSnapshot queue, QueueEntry entry)
    {
        Assert.Equal(PlaybackStrategyIds.Cli, state.StrategyId);
        Assert.Equal((queue, entry.EntryId), (state.Queue, state.ActiveQueueEntryId));
        Assert.True(state.Status == TransportStatus.Stopped && !workerStarted, "Switch must defer the worker until explicit Play.");
    }

    private static void CheckPlaying(PlaybackState state, bool workerStarted, QueueSnapshot queue, QueueEntry entry,
        string? title, string? status, string? action)
    {
        Assert.True(state.Queue == queue && state.ActiveQueueEntryId == entry.EntryId && state.ActiveTrackId == entry.TrackId && title == SongTitle,
            "Starting the CLI must continue with the same song and queue.");
        Assert.True(workerStarted && state.StrategyId == PlaybackStrategyIds.Cli && state.Status == TransportStatus.Playing);
        Assert.True(status == EngineName + " · Playing" && action == "Pause", "Now Playing must display the active CLI engine and Playing status.");
    }

    private static void CheckWorkerExit(PlaybackState state, QueueSnapshot queue, QueueEntry entry, bool workerStarted,
        string? title, string? status, string? error, bool playEnabled, string? playName)
    {
        Assert.True(workerStarted, "The fixture worker must have actually launched.");
        Assert.True(state.Queue == queue && state.ActiveQueueEntryId == entry.EntryId && state.ActiveTrackId == entry.TrackId && title == SongTitle,
            "A CLI error must retain the selected queue occurrence.");
        Assert.True(state is { StrategyId: PlaybackStrategyIds.Cli, Status: TransportStatus.Stopped } && status == EngineName + " · Stopped",
            "The selected CLI and transport must stay stopped.");
        Assert.True(error == ExitCode, "Now Playing must show the worker exit.");
        Assert.True(playEnabled && playName == "Play", "Now Playing must leave Play available for a fresh attempt.");
    }

    private static T Success<T>(Outcome<T> value) => Assert.IsType<Outcome<T>.Success>(value).Value;
}
