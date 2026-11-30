using BeetsMan.Desktop.Application.Extensions;
using BeetsMan.Desktop.Application.Playback;

namespace BeetsMan.Desktop.Presentation;

public sealed partial class PlaybackViewModel
{
    private bool nowPlayingWaveformVisible;
    private NowPlayingWaveformContext? waveformContext;
    private VisualizationState? nowPlayingWaveform;

    /// <summary>Identifies the playback occurrence and engine for a visible waveform request.</summary>
    /// <remarks>2026-11-27: Invalidate SCR12 samples when the active output changes for FR-PLUGINS-001#ac-visualize.</remarks>
    internal sealed record NowPlayingWaveformContext(Guid SessionId, Guid TrackId, Guid? EntryId, string StrategyId, Guid? StrategyProfileId);

    /// <summary>Gets the current visible waveform request context for the background monitor.</summary>
    internal NowPlayingWaveformContext? WaveformContext => Volatile.Read(ref waveformContext);

    /// <summary>Gets the most recent accepted waveform without changing the active visualization choice.</summary>
    internal VisualizationState? NowPlayingWaveform => nowPlayingWaveform;

    /// <summary>Requests telemetry while the normal waveform surface is visible.</summary>
    /// <remarks>2026-11-27: Lifetimes follow SCR12 and the active track for FR-PLAYER-001#ac-transport.</remarks>
    internal void SetNowPlayingWaveformVisible(bool visible)
    {
        if (nowPlayingWaveformVisible == visible)
            return;
        nowPlayingWaveformVisible = visible;
        RefreshWaveformContext();
    }

    /// <summary>Projects samples only onto the surface that requested them, through the UI scheduler.</summary>
    /// <remarks>2026-11-27: Reject a late packet across a track or view change for FR-DISPATCH-001#ac-update.</remarks>
    internal Task ReceiveNowPlayingWaveformAsync(NowPlayingWaveformContext requested, VisualizationState? incoming) => PostAsync(Scope, () =>
    {
        if (!ReferenceEquals(requested, waveformContext))
            return;
        var frame = incoming is { Supported: true, DetachedReason: null, Frame: not null } &&
            incoming.SessionId == requested.SessionId && incoming.Choice == VisualizationChoice.Waveform ? incoming : null;
        if (frame?.Frame?.Sequence != nowPlayingWaveform?.Frame?.Sequence)
            SetProperty(ref nowPlayingWaveform, frame, nameof(NowPlayingWaveform));
    });

    private void RefreshWaveformContext()
    {
        var next = nowPlayingWaveformVisible && Supports(PlaybackCapabilities.Visualization) &&
            State is { Status: TransportStatus.Playing, ActiveTrackId: { } track } state
            ? new NowPlayingWaveformContext(state.SessionId, track, state.ActiveQueueEntryId, state.StrategyId, state.StrategyProfileId)
            : null;
        if (next == waveformContext)
            return;
        Volatile.Write(ref waveformContext, next);
        SetProperty(ref nowPlayingWaveform, null, nameof(NowPlayingWaveform));
    }
}
