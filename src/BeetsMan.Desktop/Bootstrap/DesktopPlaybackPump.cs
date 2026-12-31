using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Presentation;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Bootstrap;

/// <summary>Advances playback while the validated desktop workspace owns the audio device.</summary>
/// <remarks>2026-11-25: Poll outside the audio callback and stop before the final checkpoint for FR-PLAYER-001#ac-fade.</remarks>
/// <remarks>2026-12-30: Publish native output observations on the existing desktop control loop for TEST-PLAYBACKPROFILE-001#ac-live-output-proof-publication.</remarks>
internal sealed class DesktopPlaybackPump(IRequestDispatcher dispatcher, Guid session, Guid origin, PlaybackViewModel? player,
    ILogger logger, SettingsViewModel? settings = null, IPlaybackOutputChangeSource? outputChanges = null)
{
    private CancellationTokenSource? lifetime;
    private Task? polling;
    private int outputPending;

    /// <summary>Starts or resumes the single non-overlapping playback loop.</summary>
    internal void Start()
    {
        if (lifetime is not null)
            return;
        lifetime = new CancellationTokenSource();
        if (settings is not null && outputChanges is not null)
            outputChanges.OutputProcessingChanged += MarkOutputChange;
        var token = lifetime.Token;
        polling = DesktopFaults.ObserveBackgroundAsync(() => PollAsync(token), logger, token);
    }

    /// <summary>Joins the loop so no transitions race a final playback checkpoint.</summary>
    internal async Task StopAsync()
    {
        if (lifetime is not { } run)
            return;
        try
        {
            if (settings is not null && outputChanges is not null)
                outputChanges.OutputProcessingChanged -= MarkOutputChange;
            await run.CancelAsync().ConfigureAwait(false);
            await polling!.ConfigureAwait(false);
        }
        finally
        {
            run.Dispose();
            lifetime = null;
            polling = null;
        }
    }

    /// <summary>Coalesces native output changes until the existing non-overlapping poll can read them.</summary>
    /// <remarks>2026-12-30: Keep Settings I/O off the native callback for TEST-PLAYBACKPROFILE-001#ac-live-output-proof-publication.</remarks>
    private void MarkOutputChange() => Interlocked.Exchange(ref outputPending, 1);

    private async Task PollAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
        var published = -1L;
        string? strategy = null;
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                var attempt = new CommandContext(new(Guid.NewGuid(), origin), Guid.NewGuid());
                var advanced = await dispatcher.SendAsync(new AdvancePlayback(session), attempt, token).ConfigureAwait(false);
                var outputChanged = Interlocked.Exchange(ref outputPending, 0) != 0;
                if (advanced is Outcome<PlaybackState>.Success { Value: var next })
                {
                    outputChanged |= !string.Equals(strategy, next.StrategyId, StringComparison.Ordinal);
                    strategy = next.StrategyId;
                    if (player is not null && next.Revision != published)
                    {
                        await player.ReceiveAsync(next).ConfigureAwait(false);
                        published = next.Revision;
                    }
                }
                if (settings is not null && outputChanged)
                    await settings.ReceiveOutputProcessingChangeAsync(token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
}
