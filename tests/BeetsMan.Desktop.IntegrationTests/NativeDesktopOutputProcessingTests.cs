using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Adapters.Playback;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Host.Contracts.V1;
using SoundFlow.Abstracts.Devices;
using SoundFlow.Backends.MiniAudio;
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
    /// <remarks>2027-01-01: Replay saved On on the affected default and prove RAW on a separately selected eligible endpoint for TEST-PLAYBACKPROFILE-001#ac-raw-endpoint-crash-isolation.</remarks>
    /// <remarks>2027-01-01: Prove playback is independent of the MiniAudio default device for TEST-PLAYBACKPROFILE-001#ac-windows-selected-renderer-startup.</remarks>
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
            var defaultEndpoint = OperatingSystem.IsWindows() ? WasapiPlaybackRenderStream.DefaultEndpoint() : null;
            var guardedEndpoint = Environment.GetEnvironmentVariable("BEETSMAN_TEST_WINDOWS_UNSAFE_RAW_ENDPOINT");
            string? selectedEndpoint = Environment.GetEnvironmentVariable("BEETSMAN_TEST_WINDOWS_RAW_ENDPOINT");
            var expectedRawEndpoint = selectedEndpoint;
            var defaultDeviceOpens = 0;
            Func<MiniAudioEngine, AudioPlaybackDevice>? initializeDevice = OperatingSystem.IsWindows() ? _ =>
            {
                Interlocked.Increment(ref defaultDeviceOpens);
                throw new InvalidOperationException("The default MiniAudio device is unavailable in this test.");
            } : null;
            if (guardedEndpoint is not null)
            {
                Assert.Equal(guardedEndpoint, defaultEndpoint);
                Assert.NotNull(expectedRawEndpoint);
                Assert.NotEqual(guardedEndpoint, expectedRawEndpoint);
            }
            (PlaybackOutputProcessingSnapshot Snapshot, long AcceptedRevision) beforeRestart;
            await using (var startup = new DesktopStartup(defaults, [], library, instance, reader => native =
                new SoundFlowPlaybackOutput(reader, readWindowsEndpoint: () => Volatile.Read(ref selectedEndpoint),
                    initializeDevice: initializeDevice)))
            {
                var ready = Success(await startup.StartAsync(token));
                var app = Assert.IsType<SoundFlowPlaybackOutput>(native);
                beforeRestart = await ExerciseAsync(ready, app, track, expectedRawEndpoint ?? defaultEndpoint, token);
            }
            if (guardedEndpoint is not null)
                Volatile.Write(ref selectedEndpoint, null);
            await using var reopened = new DesktopStartup(defaults, [], library, instance, reader => native =
                new SoundFlowPlaybackOutput(reader, readWindowsEndpoint: () => Volatile.Read(ref selectedEndpoint),
                    initializeDevice: initializeDevice));
            var restarted = Success(await reopened.StartAsync(token));
            await VerifyRestartedOutputAsync(restarted, Assert.IsType<SoundFlowPlaybackOutput>(native), track, beforeRestart,
                guardedEndpoint, expectedRawEndpoint, endpoint => Volatile.Write(ref selectedEndpoint, endpoint), token);
            if (OperatingSystem.IsWindows())
                Assert.Equal(defaultEndpoint, WasapiPlaybackRenderStream.DefaultEndpoint());
            Assert.Equal(0, Volatile.Read(ref defaultDeviceOpens));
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
    private static async Task<(PlaybackOutputProcessingSnapshot Snapshot, long AcceptedRevision)> ExerciseAsync(DesktopStartupState ready,
        SoundFlowPlaybackOutput app, Guid track, string? expectedEndpoint, CancellationToken token)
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
            Assert.Equal(expectedEndpoint, normal.Endpoint?.EndpointId);
        }
        var reference = await LoudFrameAsync(app, 0, 0.012, token).ConfigureAwait(false);

        var revision = await SetAsync(true, saved.Revision).ConfigureAwait(false);
        var enabled = await ReadAsync().ConfigureAwait(false);
        VerifyEnabledRoute(normal, enabled, expectedEndpoint);
        VerifyStreamRevision(app, enabled, revision);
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
        var acceptedRevision = await SetAsync(true, revision).ConfigureAwait(false);
        var restored = await ReadAsync().ConfigureAwait(false);
        VerifyEnabledRoute(off, restored, expectedEndpoint);
        VerifyStreamRevision(app, restored, acceptedRevision);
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
        return (restored, acceptedRevision);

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
    /// <remarks>2027-01-01: Require ordinary app audio and Unavailable proof on the specifically configured affected default.</remarks>
    private static async Task VerifyRestartedOutputAsync(DesktopStartupState ready, SoundFlowPlaybackOutput app, Guid track,
        (PlaybackOutputProcessingSnapshot Snapshot, long AcceptedRevision) beforeRestart,
        string? guardedEndpoint, string? expectedRawEndpoint, Action<string> selectEndpoint, CancellationToken token)
    {
        var dispatcher = Assert.IsAssignableFrom<IRequestDispatcher>(ready.Workspace);
        var session = Assert.IsType<Guid>(ready.PlaybackSessionId);
        var request = new RequestContext(Guid.NewGuid(), null);
        var persisted = Success(await dispatcher.QueryAsync(new GetPreference(PlaybackPreferences.SystemProcessingBypass),
            request, token).ConfigureAwait(false));
        Assert.Equal(beforeRestart.AcceptedRevision, persisted.Revision);
        Assert.True(Assert.IsType<PreferenceValue.Flag>(persisted.Value).Value);
        var noStream = Success(await dispatcher.QueryAsync(new GetPlaybackOutputProcessing(), request, token).ConfigureAwait(false));
        Assert.True(noStream.Requested);
        Assert.Null(noStream.Endpoint);
        var playing = Success(await dispatcher.SendAsync(new EnqueueTracks(session, [track], EnqueueMode.PlayNow),
            new(request, Guid.NewGuid()), token).ConfigureAwait(false));
        Assert.Equal(TransportStatus.Playing, playing.Status);
        var current = Success(await dispatcher.QueryAsync(new GetPlaybackOutputProcessing(), request, token).ConfigureAwait(false));
        if (guardedEndpoint is not null)
        {
            Assert.True(current.Requested);
            Assert.Equal(PlaybackOutputProcessingState.Unavailable, current.State);
            var endpoint = Assert.IsType<PlaybackOutputEndpoint>(current.Endpoint);
            Assert.Equal("WASAPI", endpoint.BackendId);
            Assert.Equal(guardedEndpoint, endpoint.EndpointId);
            Assert.False(endpoint.SupportsBypass);
            Assert.NotEqual(beforeRestart.Snapshot.Endpoint?.StreamId, endpoint.StreamId);
            Assert.Null(app.ReadOutputProcessingProof(new(endpoint, Generation: 1, persisted.Revision)));
        }
        else if (OperatingSystem.IsWindows())
        {
            VerifyEnabledRoute(beforeRestart.Snapshot, current, expectedRawEndpoint ?? WasapiPlaybackRenderStream.DefaultEndpoint());
            VerifyStreamRevision(app, current, persisted.Revision);
        }
        else
        {
            Assert.True(current.Requested);
            Assert.Equal(PlaybackOutputProcessingState.Unavailable, current.State);
            if (beforeRestart.Snapshot.Endpoint is { } previous && current.Endpoint is { } active)
                Assert.NotEqual(previous.StreamId, active.StreamId);
        }
        Assert.Equal(guardedEndpoint ?? beforeRestart.Snapshot.Endpoint?.EndpointId, current.Endpoint?.EndpointId);
        var frame = await LoudFrameAsync(app, 0, 0.012, token).ConfigureAwait(false);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Reopened saved request {current.Requested}, revision {persisted.Revision}, state {current.State}, stream {current.Endpoint?.StreamId}, " +
            $"endpoint {current.Endpoint?.EndpointId}, amplitude {frame.Spectrum.Max():F4}.");
        if (OperatingSystem.IsWindows())
        {
            var oldEndpoint = Assert.IsType<PlaybackOutputEndpoint>(current.Endpoint);
            var alternatives = WindowsCoreAudio.ReadActiveRenderEndpoints()
                .Where(endpoint => !string.Equals(endpoint, oldEndpoint.EndpointId, StringComparison.Ordinal) &&
                    (guardedEndpoint is null || string.Equals(endpoint, expectedRawEndpoint, StringComparison.Ordinal))).ToArray();
            if (guardedEndpoint is not null)
                Assert.Single(alternatives);
            if (alternatives.Length > 0)
            {
                var paused = Success(await dispatcher.SendAsync(new Transport(session, TransportAction.Pause),
                    new(request, Guid.NewGuid()), token).ConfigureAwait(false));
                await VerifyChangedEndpointAsync(dispatcher, app, alternatives, oldEndpoint, persisted.Revision, paused, selectEndpoint,
                    request, token).ConfigureAwait(false);
            }
            else
                TestContext.Current.TestOutputHelper?.WriteLine("The native endpoint change requires another active render endpoint.");
        }
    }

    /// <summary>Observes a fresh app stream and excludes any proof from the retired hardware endpoint.</summary>
    /// <remarks>2026-12-28: Verify native route change, fresh saved-revision evidence and paused continuity for FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
    private static async Task VerifyChangedEndpointAsync(IRequestDispatcher dispatcher, SoundFlowPlaybackOutput app, string[] alternatives,
        PlaybackOutputEndpoint previous, long revision, PlaybackState paused, Action<string> select, RequestContext request, CancellationToken token)
    {
        var stale = new PlaybackOutputVerification(previous, Generation: 1, PreferenceRevision: revision);
        if (previous.SupportsBypass)
            Assert.True(app.ReadOutputProcessingProof(stale)?.Verified);
        else
            Assert.Null(app.ReadOutputProcessingProof(stale));
        foreach (var alternative in alternatives)
        {
            select(alternative);
            for (var pass = 0; pass < 30; pass++)
            {
                var result = Success(await dispatcher.QueryAsync(new GetPlaybackOutputProcessing(), request, token).ConfigureAwait(false));
                if (result.Endpoint is { BackendId: "WASAPI" } endpoint &&
                    string.Equals(alternative, endpoint.EndpointId, StringComparison.Ordinal))
                {
                    Assert.NotEqual(previous.StreamId, endpoint.StreamId);
                    Assert.Null(app.ReadOutputProcessingProof(stale));
                    if (result.State != PlaybackOutputProcessingState.Active)
                        break;
                    VerifyStreamRevision(app, result, revision);
                    var saved = Success(await dispatcher.QueryAsync(new GetPreference(PlaybackPreferences.SystemProcessingBypass),
                        request, token).ConfigureAwait(false));
                    Assert.Equal(revision, saved.Revision);
                    Assert.True(Assert.IsType<PreferenceValue.Flag>(saved.Value).Value);
                    var stillPaused = Success(await dispatcher.QueryAsync(new GetPlaybackState(paused.SessionId), request, token).ConfigureAwait(false));
                    Assert.Equal(TransportStatus.Paused, stillPaused.Status);
                    Assert.Equal(paused.Position, stillPaused.Position);
                    Assert.Equal(paused.ActiveQueueEntryId, stillPaused.ActiveQueueEntryId);
                    TestContext.Current.TestOutputHelper?.WriteLine(
                        $"Changed native endpoint from {previous.EndpointId} to {endpoint.EndpointId}, " +
                        $"retired stream {previous.StreamId}, verified stream {endpoint.StreamId}, saved revision {revision}.");
                    return;
                }
                await Task.Delay(100, token).ConfigureAwait(false);
            }
        }
        Assert.Fail("No alternate active Windows render endpoint returned a fresh verified RAW stream.");
    }

    /// <summary>Compares the live stream's accepted RAW proof with the exact durable preference revision.</summary>
    /// <remarks>2026-12-28: Reject a version or endpoint borrowed from another stream for FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
    private static void VerifyStreamRevision(SoundFlowPlaybackOutput app, PlaybackOutputProcessingSnapshot snapshot, long revision)
    {
        if (!OperatingSystem.IsWindows())
            return;
        var endpoint = Assert.IsType<PlaybackOutputEndpoint>(snapshot.Endpoint);
        var attempt = new PlaybackOutputVerification(endpoint, Generation: 1, PreferenceRevision: revision);
        var proof = Assert.IsType<PlaybackOutputProcessingProof>(app.ReadOutputProcessingProof(attempt));
        Assert.True(proof.Verified);
        Assert.Equal(attempt, proof.Attempt);
        Assert.Null(app.ReadOutputProcessingProof(attempt with { PreferenceRevision = revision - 1 }));
        Assert.Null(app.ReadOutputProcessingProof(attempt with { Endpoint = endpoint with { EndpointId = "retired-test-endpoint" } }));
    }

    /// <summary>Compares the selected platform's actual app-stream proof and endpoint to the prior observation.</summary>
    /// <remarks>2026-12-27: Bind Windows RAW to the native endpoint and keep other backends honest under FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
    private static void VerifyEnabledRoute(PlaybackOutputProcessingSnapshot previous, PlaybackOutputProcessingSnapshot enabled,
        string? expectedEndpoint)
    {
        Assert.True(enabled.Requested);
        if (OperatingSystem.IsWindows())
        {
            var endpoint = Assert.IsType<PlaybackOutputEndpoint>(enabled.Endpoint);
            Assert.Equal(PlaybackOutputProcessingState.Active, enabled.State);
            Assert.Equal("WASAPI", endpoint.BackendId);
            Assert.NotEqual(previous.Endpoint?.StreamId, endpoint.StreamId);
            Assert.Equal(expectedEndpoint, endpoint.EndpointId);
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
