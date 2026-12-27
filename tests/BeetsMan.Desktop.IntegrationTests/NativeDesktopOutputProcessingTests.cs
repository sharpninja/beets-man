using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Adapters.Playback;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Host.Contracts.V1;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises live system output through the normal desktop startup and settings commands.</summary>
/// <remarks>2026-12-27: Verify proof for the actual Beets Man stream and continue using app EQ under FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
[Trait("Category", "NativeDesktop")]
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class NativeDesktopOutputProcessingTests
{
    /// <summary>Changes the saved bypass request during playback and while paused without replacing the mixer or queue.</summary>
    /// <remarks>2026-12-27: Use a local synthetic tone and require live rendered samples under TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    [Fact]
    public async Task SavedBypassAppliesToTheRenderingApplicationStream()
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("beets-render-processing-");
        try
        {
            var defaults = JsonBootstrapFile.ResolveDefaults(folder.FullName, folder.CreateSubdirectory("Music").FullName);
            var library = Guid.NewGuid();
            var instance = Guid.NewGuid();
            var track = Guid.NewGuid();
            await SeedAsync(defaults, library, instance, track, token);

            SoundFlowPlaybackOutput? native = null;
            PlaybackOutputProcessingSnapshot beforeRestart;
            await using (var startup = new DesktopStartup(defaults, [], library, instance, reader => native = new SoundFlowPlaybackOutput(reader)))
            {
                var ready = Success(await startup.StartAsync(token));
                var app = Assert.IsType<SoundFlowPlaybackOutput>(native);
                beforeRestart = await ExerciseAsync(ready, app, track, token);
            }
            await using var reopened = new DesktopStartup(defaults, [], library, instance, reader => native = new SoundFlowPlaybackOutput(reader));
            var restarted = Success(await reopened.StartAsync(token));
            await VerifyRestartedOutputAsync(restarted, Assert.IsType<SoundFlowPlaybackOutput>(native), track, beforeRestart, token);
        }
        finally { folder.Delete(recursive: true); }
    }

    /// <summary>Creates an isolated desktop profile and a catalog entry for a deterministic render test.</summary>
    /// <remarks>2026-12-27: Keep native evidence independent of personal media under TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    private static async Task SeedAsync(BootstrapSettings defaults, Guid library, Guid instance, Guid track, CancellationToken token)
    {
        const string tone = "source.wav";
        await using (var setup = new DesktopStartup(defaults, [], library, instance, _ => new PluginWorkerIntegrationTests.TestPlaybackOutput()))
            Assert.IsType<Outcome<DesktopStartupState>.Success>(await setup.StartAsync(token).ConfigureAwait(false));
        SoundFlowSeekIntegrationTests.WriteWave(Path.Combine(defaults.MusicRoot, tone), frequency: 1000, amplitude: 1800);
        var record = new ReplicaTrack("Output processing tone", tone, null, null, null, null, 1, null, null, null,
            TimeSpan.FromSeconds(2).Ticks, false, null, false, null);
        var feed = new CatalogFeedPage(library, instance, 0, 1, 1, [new(1, Guid.NewGuid(), Guid.NewGuid(),
            [new(CatalogEntityKind.Track, CatalogEntityOperation.Upsert, track, record)])]);
        using var catalog = LiteDbDesktopPlaylistStore.Open(defaults.DatabasePath, allowCreate: false);
        Assert.IsType<Outcome<ReplicationState>.Success>(await catalog.ApplyCatalogPageAsync(feed, token).ConfigureAwait(false));
    }

    /// <summary>Exercises the saved switch around a live tone and verifies continuity during paused handoffs.</summary>
    /// <remarks>2026-12-27: Correlate app-stream proof with the same playback occurrence for FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
    private static async Task<PlaybackOutputProcessingSnapshot> ExerciseAsync(DesktopStartupState ready,
        SoundFlowPlaybackOutput app, Guid track, CancellationToken token)
    {
        var dispatcher = Assert.IsAssignableFrom<IRequestDispatcher>(ready.Workspace);
        var session = Assert.IsType<Guid>(ready.PlaybackSessionId);
        var request = new RequestContext(Guid.NewGuid(), null);
        var saved = Success(await dispatcher.QueryAsync(new GetPreference(PlaybackPreferences.SystemProcessingBypass), request, token)
            .ConfigureAwait(false));
        var idle = await ReadAsync().ConfigureAwait(false);
        Assert.False(idle.Requested);
        Assert.Null(idle.Endpoint);
        var started = await SendAsync(new EnqueueTracks(session, [track, track], EnqueueMode.PlayNow)).ConfigureAwait(false);
        Assert.Equal(TransportStatus.Playing, started.Status);
        var normal = await ReadAsync().ConfigureAwait(false);
        Assert.NotEqual(PlaybackOutputProcessingState.Active, normal.State);
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(PlaybackOutputProcessingState.Disabled, normal.State);
            Assert.True(normal.Endpoint?.SupportsBypass);
        }
        var reference = await LoudFrameAsync(app, 0, 0.012, token).ConfigureAwait(false);

        var revision = await SetAsync(true, saved.Revision).ConfigureAwait(false);
        var enabled = await ReadAsync().ConfigureAwait(false);
        VerifyEnabledRoute(normal, enabled);
        var bands = PlaybackMixSettings.Default.EqualizerBands.SetItem(5, 9);
        var equalized = await SendAsync(new SetEqualizer(session, new EqualizerEdit.ApplyBands(bands))).ConfigureAwait(false);
        Assert.Equal(bands, equalized.Output?.EqualizerBands);
        var changed = await LoudFrameAsync(app, reference.Sequence + 2, reference.Spectrum.Max() * 1.4, token).ConfigureAwait(false);

        var paused = await SendAsync(new Transport(session, TransportAction.Pause)).ConfigureAwait(false);
        revision = await SetAsync(false, revision).ConfigureAwait(false);
        var off = await ReadAsync().ConfigureAwait(false);
        Assert.False(off.Requested);
        Assert.NotEqual(PlaybackOutputProcessingState.Active, off.State);
        if (OperatingSystem.IsWindows())
            Assert.NotEqual(enabled.Endpoint?.StreamId, off.Endpoint?.StreamId);
        _ = await SetAsync(true, revision).ConfigureAwait(false);
        var restored = await ReadAsync().ConfigureAwait(false);
        VerifyEnabledRoute(off, restored);
        var retained = Success(await dispatcher.QueryAsync(new GetPlaybackState(session), request, token).ConfigureAwait(false));
        Assert.Equal(TransportStatus.Paused, retained.Status);
        Assert.Equal(paused.Position, retained.Position);
        Assert.Equal(started.ActiveQueueEntryId, retained.ActiveQueueEntryId);
        Assert.Equal(started.Queue.Entries.Select(entry => entry.EntryId), retained.Queue.Entries.Select(entry => entry.EntryId));
        Assert.Equal(bands, retained.Output?.EqualizerBands);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Rendered app stream {enabled.Endpoint?.StreamId}, backend {enabled.Endpoint?.BackendId}, endpoint {enabled.Endpoint?.EndpointId}, " +
            $"request {enabled.Requested}, state {enabled.State}, EQ amplitude {reference.Spectrum.Max():F4} to {changed.Spectrum.Max():F4}, " +
            $"paused occurrence {retained.ActiveQueueEntryId} at {retained.Position}.");
        return restored;

        async Task<PlaybackState> SendAsync(ICommand<PlaybackState> command) =>
            Success(await dispatcher.SendAsync(command, new(request, Guid.NewGuid()), token).ConfigureAwait(false));
        async Task<PlaybackOutputProcessingSnapshot> ReadAsync() =>
            Success(await dispatcher.QueryAsync(new GetPlaybackOutputProcessing(), request, token).ConfigureAwait(false));
        async Task<long> SetAsync(bool value, long expected) =>
            Success(await dispatcher.SendAsync(new SetLocalOverride(PlaybackPreferences.SystemProcessingBypass,
                new PreferenceValue.Flag(value), expected), new(request, Guid.NewGuid()), token).ConfigureAwait(false)).Revision;
    }

    /// <summary>Reopens the same desktop profile and requires fresh proof when the new app stream starts.</summary>
    /// <remarks>2026-12-27: Bind the retained output preference and new stream identity for FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
    private static async Task VerifyRestartedOutputAsync(DesktopStartupState ready, SoundFlowPlaybackOutput app, Guid track,
        PlaybackOutputProcessingSnapshot beforeRestart, CancellationToken token)
    {
        var dispatcher = Assert.IsAssignableFrom<IRequestDispatcher>(ready.Workspace);
        var session = Assert.IsType<Guid>(ready.PlaybackSessionId);
        var request = new RequestContext(Guid.NewGuid(), null);
        var noStream = Success(await dispatcher.QueryAsync(new GetPlaybackOutputProcessing(), request, token).ConfigureAwait(false));
        Assert.True(noStream.Requested);
        Assert.Null(noStream.Endpoint);
        var playing = Success(await dispatcher.SendAsync(new EnqueueTracks(session, [track], EnqueueMode.PlayNow),
            new(request, Guid.NewGuid()), token).ConfigureAwait(false));
        Assert.Equal(TransportStatus.Playing, playing.Status);
        var current = Success(await dispatcher.QueryAsync(new GetPlaybackOutputProcessing(), request, token).ConfigureAwait(false));
        if (OperatingSystem.IsWindows())
            VerifyEnabledRoute(beforeRestart, current);
        else
        {
            Assert.True(current.Requested);
            Assert.Equal(PlaybackOutputProcessingState.Unavailable, current.State);
            if (beforeRestart.Endpoint is { } previous && current.Endpoint is { } active)
                Assert.NotEqual(previous.StreamId, active.StreamId);
        }
        Assert.Equal(beforeRestart.Endpoint?.EndpointId, current.Endpoint?.EndpointId);
        var frame = await LoudFrameAsync(app, 0, 0.012, token).ConfigureAwait(false);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Reopened saved request {current.Requested}, state {current.State}, stream {current.Endpoint?.StreamId}, " +
            $"endpoint {current.Endpoint?.EndpointId}, amplitude {frame.Spectrum.Max():F4}.");
    }

    /// <summary>Compares the selected platform's actual app-stream proof and endpoint to the prior observation.</summary>
    /// <remarks>2026-12-27: Bind Windows RAW to the native endpoint and keep other backends honest under FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
    private static void VerifyEnabledRoute(PlaybackOutputProcessingSnapshot previous, PlaybackOutputProcessingSnapshot enabled)
    {
        Assert.True(enabled.Requested);
        if (OperatingSystem.IsWindows())
        {
            var endpoint = Assert.IsType<PlaybackOutputEndpoint>(enabled.Endpoint);
            Assert.Equal(PlaybackOutputProcessingState.Active, enabled.State);
            Assert.Equal("WASAPI", endpoint.BackendId);
            Assert.NotEqual(previous.Endpoint?.StreamId, endpoint.StreamId);
            Assert.Equal(WasapiPlaybackRenderStream.DefaultEndpoint(), endpoint.EndpointId);
        }
        else
        {
            Assert.Equal(PlaybackOutputProcessingState.Unavailable, enabled.State);
            Assert.Equal(previous.Endpoint, enabled.Endpoint);
        }
    }

    /// <summary>Reads a post-mix frame that reaches the expected lower bound for the test tone.</summary>
    /// <remarks>2026-12-27: Ignore the mixer transition window before checking audio under TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    private static async Task<PlaybackVisualizationFrame> LoudFrameAsync(SoundFlowPlaybackOutput app, long after, double threshold,
        CancellationToken token)
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            if (app.ReadLatest(after) is { } frame && frame.Spectrum.Max() > threshold)
                return frame;
            await Task.Delay(10, token).ConfigureAwait(false);
        }
        throw new InvalidOperationException($"The rendered test tone did not cross amplitude {threshold:F4}.");
    }

    /// <summary>Extracts the typed receipt from a successful workspace request.</summary>
    private static T Success<T>(Outcome<T> outcome) => Assert.IsType<Outcome<T>.Success>(outcome).Value;
}
