using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Adapters.Processes;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Extensions;
using BeetsMan.Desktop.Presentation;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Bootstrap;

/// <summary>Runs plugin health reconciliation for the active desktop without depending on a screen.</summary>
/// <remarks>2026-11-25: Start and stop worker supervision with the workspace for FR-PLUGINS-001#ac-recovery.</remarks>
internal sealed class DesktopPluginMonitor : IAsyncDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly ILogger logger;
    private Task? running;

    /// <summary>Logs each monitored worker failure with the correlation exposed in its runtime snapshot.</summary>
    /// <remarks>2026-11-26: Allow SCR24 to identify the matching ILogger record for FR-PLUGINS-001#ac-recovery.</remarks>
    internal DesktopPluginMonitor(LocalPluginPackages packages, bool recoveryMode, ILogger logger)
    {
        this.logger = logger;
        Supervisor = new(new PluginWorkerFactory(packages), recoveryMode, (package, failure) =>
        {
            using var scope = logger.BeginScope(new DiagnosticScope(failure.CorrelationId, package.PluginId, package.Version));
            var eventId = failure.Code switch
            {
                "plugin-worker-exited" => 5401,
                "plugin-worker-timeout" => 5402,
                "plugin-worker-protocol-invalid" => 5403,
                _ => 5404
            };
            logger.LogWarning(new EventId(eventId, failure.Code), "Plugin worker failed");
        });
    }

    internal PluginWorkerSupervisor Supervisor { get; }

    /// <summary>Starts supervision and the bounded audio telemetry loop for the active desktop.</summary>
    /// <remarks>2026-11-27: Reuse the monitor for the normal SCR12 waveform under FR-PLUGINS-001#ac-visualize.</remarks>
    internal void Start(IRequestDispatcher dispatcher, Guid origin, Guid session, VisualizationSession visualization, ExtensionsViewModel? projection,
        PlaybackViewModel? player) =>
        running = Task.WhenAll(DesktopFaults.ObserveBackgroundAsync(() => RunAsync(dispatcher, origin, projection, lifetime.Token), logger, lifetime.Token),
            DesktopFaults.ObserveBackgroundAsync(() => RunVisualizationAsync(dispatcher, origin, session, visualization, projection, player, lifetime.Token), logger, lifetime.Token));

    public async ValueTask DisposeAsync()
    {
        try
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            if (running is not null)
                await running.ConfigureAwait(false);
        }
        finally
        {
            lifetime.Dispose();
            await Supervisor.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task RunAsync(IRequestDispatcher dispatcher, Guid origin, ExtensionsViewModel? projection, CancellationToken token)
    {
        using var interval = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        var lastRevision = -1L;
        var loaded = false;
        try
        {
            do
            {
                PluginState? state;
                if (loaded)
                    state = Supervisor.Poll(lastRevision);
                else
                {
                    var result = await dispatcher.QueryAsync(new GetPluginState(), new(Guid.NewGuid(), origin), token).ConfigureAwait(false);
                    state = (result as Outcome<PluginState>.Success)?.Value;
                    loaded = state is not null;
                }
                if (state is null)
                    continue;
                if (projection is not null)
                    await projection.ReceiveAsync(state).ConfigureAwait(false);
                lastRevision = state.Revision;
            } while (await interval.WaitForNextTickAsync(token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    /// <summary>Coalesces latest telemetry and publishes only new projection revisions.</summary>
    /// <remarks>2026-11-25: Keep worker rendering independent of playback and health polling for FR-PLUGINS-001#ac-visualize.</remarks>
    /// <remarks>2026-11-27: Sample SCR12 only when requested, without altering the active visualization under FR-PLUGINS-001#ac-visualize.</remarks>
    private static async Task RunVisualizationAsync(IRequestDispatcher dispatcher, Guid origin, Guid session,
        VisualizationSession visualization, ExtensionsViewModel? projection, PlaybackViewModel? player, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(80));
        var lastRevision = -1L;
        Task rendering = Task.CompletedTask;
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                if (rendering.IsCompleted)
                {
                    await rendering.ConfigureAwait(false);
                    rendering = visualization.ObserveAsync(token);
                }
                await ObserveNowPlayingWaveformAsync(dispatcher, origin, player, token).ConfigureAwait(false);
                if (projection is null)
                    continue;
                var result = await dispatcher.QueryAsync(new GetVisualization(session), new(Guid.NewGuid(), origin), token).ConfigureAwait(false);
                if (result is Outcome<VisualizationState>.Success { Value: var next } && next.Revision != lastRevision)
                {
                    await projection.ReceiveAsync(next).ConfigureAwait(false);
                    lastRevision = next.Revision;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { await rendering.ConfigureAwait(false); }
    }

    /// <summary>Reads the built-in waveform for the exact visible playback context.</summary>
    /// <remarks>2026-11-27: Use the validated preview query independently of the current plugin or spectrum choice for FR-PLUGINS-001#ac-visualize.</remarks>
    internal static async Task ObserveNowPlayingWaveformAsync(IRequestDispatcher dispatcher, Guid origin,
        PlaybackViewModel? player, CancellationToken token)
    {
        if (player?.WaveformContext is not { } requested)
            return;
        var result = await dispatcher.QueryAsync(new GetVisualizationPreview(requested.SessionId, VisualizationChoice.Waveform),
            new(Guid.NewGuid(), origin), token).ConfigureAwait(false);
        await player.ReceiveNowPlayingWaveformAsync(requested, (result as Outcome<VisualizationState>.Success)?.Value).ConfigureAwait(false);
    }
}
