using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;

namespace BeetsMan.Desktop.Application.Extensions;

/// <summary>Identifies a built-in visualization or a contribution by its exact installed version.</summary>
/// <remarks>2026-11-25: Bind the STB16 selection to FR-PLUGINS-001#ac-visualize.</remarks>
public sealed record VisualizationChoice(string ContributionId, string? PluginId = null, string? Version = null)
{
    public static readonly VisualizationChoice Spectrum = new("spectrum");
    public static readonly VisualizationChoice Waveform = new("waveform");
}

/// <summary>Contains normalized values for a host-owned visualization and its source sequence.</summary>
public sealed record VisualizationValues(long Sequence, ImmutableArray<float> Values);

/// <summary>Projects the selected visualization independently of transport and shell mode.</summary>
public sealed record VisualizationState(Guid SessionId, long Revision, VisualizationChoice Choice, bool Supported,
    VisualizationValues? Frame = null, string? DetachedReason = null);

/// <summary>Reads the currently selected visualization and available frame.</summary>
public sealed record GetVisualization(Guid SessionId) : IQuery<VisualizationState>;

/// <summary>Reads a fresh preview of a candidate without applying it to the player.</summary>
/// <remarks>2026-11-26: Separate the SCR25 preview from applying a selection for FR-PLUGINS-001#ac-visualize.</remarks>
public sealed record GetVisualizationPreview(Guid SessionId, VisualizationChoice Choice) : IQuery<VisualizationState>;

/// <summary>Selects a built-in visualization or an exact ready worker contribution for the active session.</summary>
public sealed record SelectVisualization(Guid SessionId, VisualizationChoice Choice) : ICommand<VisualizationState>;

/// <summary>Owns a desktop session's visualization and drops replies from old audio or worker activations.</summary>
/// <remarks>2026-11-25: Dispatch FR-PLUGINS-001#ac-visualize and ac-recovery without holding the playback lane.</remarks>
public sealed class VisualizationSession(Guid sessionId, IPlaybackVisualizationSource? source,
    Func<VisualizationPlaybackContext> readPlayback, PluginWorkerSupervisor supervisor, TimeProvider? clock = null)
    : IQueryHandler<GetVisualization, VisualizationState>, IQueryHandler<GetVisualizationPreview, VisualizationState>,
        ICommandHandler<SelectVisualization, VisualizationState>
{
    private readonly object gate = new();
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private VisualizationState state = new(sessionId, 0, VisualizationChoice.Spectrum, false);
    private VisualizationPlaybackContext? context;
    private Guid? activation;
    private Guid? restartLineage;
    private long windowBegan;
    private long lastSequence;
    private long displayedAt;
    private long selectionRevision;

    /// <summary>Registers the typed selection and observation routes.</summary>
    /// <remarks>2026-11-26: Register the draft-only SCR25 read for FR-PLUGINS-001#ac-visualize.</remarks>
    public void Register(RequestDispatcher.Builder routes) =>
        routes.RegisterQuery<GetVisualization, VisualizationState>(this).RegisterQuery<GetVisualizationPreview, VisualizationState>(this)
            .RegisterCommand<SelectVisualization, VisualizationState>(this);

    /// <inheritdoc />
    public Task<Outcome<VisualizationState>> HandleAsync(GetVisualization request, RequestContext context, CancellationToken token)
    {
        lock (gate)
        {
            if (token.IsCancellationRequested)
                return Task.FromResult<Outcome<VisualizationState>>(new Outcome<VisualizationState>.Cancelled());
            if (request.SessionId != sessionId)
                return Task.FromResult(Invalid("playback-session-not-found"));
            Refresh();
            return Task.FromResult(Success());
        }
    }

    /// <summary>Samples the same validated playback source for a picker candidate and leaves active output independent.</summary>
    /// <remarks>2026-11-26: Reject stale output or a different activation for SCR25 and FR-PLUGINS-001#ac-visualize.</remarks>
    public async Task<Outcome<VisualizationState>> HandleAsync(GetVisualizationPreview request, RequestContext context, CancellationToken token)
    {
        if (token.IsCancellationRequested)
            return new Outcome<VisualizationState>.Cancelled();
        if (request.SessionId != sessionId)
            return Invalid("playback-session-not-found");

        VisualizationPlaybackContext? playback;
        long window;
        Guid? selectedActivation;
        IPluginWorker? worker;
        lock (gate)
        {
            Refresh();
            if (!state.Supported)
                return Invalid("visualization-unavailable");
            var candidate = ResolveChoice(request.Choice);
            if (candidate.Error is { } error)
                return Invalid(error);
            if (state.Choice == request.Choice && state.DetachedReason is null)
                return Success();
            playback = this.context;
            window = windowBegan;
            selectedActivation = candidate.Activation;
            worker = candidate.Worker;
        }
        var frame = playback?.Playing == true ? source!.ReadLatest(0) : null;
        lock (gate)
        {
            Refresh();
            if (frame is null || !Valid(frame) || !IsFresh(playback, window, frame))
                return Preview(request.Choice);
        }

        ImmutableArray<float>? values = request.Choice == VisualizationChoice.Waveform ? frame.Waveform : frame.Spectrum;
        if (worker is not null)
        {
            // Dismissing the picker must never interrupt a shared worker exchange.
            var reply = await worker.RenderVisualizationAsync(sessionId, request.Choice.ContributionId, frame,
                CancellationToken.None).ConfigureAwait(false);
            values = (reply as Outcome<ImmutableArray<float>?>.Success)?.Value;
        }
        lock (gate)
        {
            if (token.IsCancellationRequested)
                return new Outcome<VisualizationState>.Cancelled();
            Refresh();
            var current = ResolveChoice(request.Choice);
            if (current.Error is not null || current.Activation != selectedActivation || !IsFresh(playback, window, frame))
                return Preview(request.Choice);
            return Preview(request.Choice, values is { } rendered ? new(frame.Sequence, rendered) : null);
        }
    }

    /// <inheritdoc />
    /// <remarks>2026-11-26: Pin the selected archive's explicit restart lineage for FR-PLUGINS-001#ac-recovery.</remarks>
    public Task<Outcome<VisualizationState>> HandleAsync(SelectVisualization request, CommandContext context, CancellationToken token)
    {
        lock (gate)
        {
            if (token.IsCancellationRequested)
                return Task.FromResult<Outcome<VisualizationState>>(new Outcome<VisualizationState>.Cancelled());
            if (request.SessionId != sessionId)
                return Task.FromResult(Invalid("playback-session-not-found"));
            Refresh();
            if (!state.Supported)
                return Task.FromResult(Invalid("visualization-unavailable"));
            var candidate = ResolveChoice(request.Choice);
            if (candidate.Error is { } error)
                return Task.FromResult(Invalid(error));
            if (request.Choice != state.Choice || candidate.Activation != activation)
            {
                activation = candidate.Activation;
                restartLineage = candidate.Lineage;
                selectionRevision++;
                windowBegan = time.GetTimestamp();
                Set(state with { Choice = request.Choice, Frame = null, DetachedReason = null });
            }
            return Task.FromResult(Success());
        }
    }

    /// <summary>Resolves the same built-in or exactly negotiated destination for both preview and apply.</summary>
    /// <remarks>2026-11-26: Share validation for SCR25 and FR-PLUGINS-001#ac-visualize.</remarks>
    private (string? Error, Guid? Activation, IPluginWorker? Worker, Guid? Lineage) ResolveChoice(VisualizationChoice? choice)
    {
        if (choice == VisualizationChoice.Waveform || choice == VisualizationChoice.Spectrum)
            return default;
        if (choice is not { } target || !PluginRegistryHandlers.IsIdentifier(target.ContributionId) ||
            !PluginRegistryHandlers.IsIdentifier(target.PluginId) || !PluginRegistryHandlers.IsVersion(target.Version))
            return ("invalid-visualization-choice", null, null, null);
        var live = supervisor.FindVisualization(target.PluginId!, target.Version!, target.ContributionId);
        return live.Activation is null ? ("plugin-visualization-unavailable", null, null, null)
            : (null, live.Activation, live.Worker, live.RestartLineage);
    }

    /// <summary>Samples a fresh window and optionally renders it through the negotiated worker outside the state lock.</summary>
    public async Task ObserveAsync(CancellationToken token)
    {
        long selected;
        long afterSequence;
        IPluginWorker? worker;
        VisualizationPlaybackContext playback;
        VisualizationChoice choice;
        lock (gate)
        {
            worker = Refresh();
            if (!state.Supported || context?.Playing != true || state.DetachedReason is not null)
                return;
            playback = context;
            selected = selectionRevision;
            afterSequence = lastSequence;
            choice = state.Choice;
        }
        if (source!.ReadLatest(afterSequence) is not { } frame || !Valid(frame))
            return;
        lock (gate)
        {
            if (Refresh() != worker || !IsCurrent(selected, playback, frame) || frame.Sequence <= lastSequence)
                return;
            lastSequence = frame.Sequence;
        }

        ImmutableArray<float>? rendered = choice == VisualizationChoice.Waveform ? frame.Waveform : frame.Spectrum;
        if (worker is not null)
        {
            var reply = await worker.RenderVisualizationAsync(sessionId, choice.ContributionId, frame, token).ConfigureAwait(false);
            rendered = (reply as Outcome<ImmutableArray<float>?>.Success)?.Value;
        }
        lock (gate)
        {
            var current = Refresh();
            if (!token.IsCancellationRequested && rendered is { } levels && current == worker &&
                frame.Sequence == lastSequence && IsCurrent(selected, playback, frame))
            {
                displayedAt = frame.CapturedAt;
                Set(state with { Frame = new(frame.Sequence, levels) });
            }
        }
    }

    /// <summary>Rebinds the same selection to a verified explicit restart and discards frames from the prior activation.</summary>
    /// <remarks>2026-11-26: Restore SCR24's selected contribution without changing playback for FR-PLUGINS-001#ac-recovery.</remarks>
    private IPluginWorker? Refresh()
    {
        var next = readPlayback();
        var supported = source is not null && next.Supported;
        if (next != context)
        {
            context = next;
            windowBegan = time.GetTimestamp();
            Set(state with { Supported = supported, Frame = null });
        }
        else if (state.Frame is not null && time.GetElapsedTime(displayedAt) >= PlaybackVisualizationFrame.MaximumAge)
            Set(state with { Frame = null });
        if (state.Choice is not { PluginId: { } id, Version: { } version } choice || activation is null)
            return null;
        var live = supervisor.FindVisualization(id, version, choice.ContributionId);
        if (live.Activation == activation)
            return live.Worker;
        if (live.Activation is { } restarted && restartLineage is { } lineage && live.RestartLineage == lineage)
        {
            activation = restarted;
            selectionRevision++;
            windowBegan = time.GetTimestamp();
            Set(state with { Frame = null, DetachedReason = null });
            return live.Worker;
        }
        Set(state with { Frame = null, DetachedReason = state.DetachedReason ?? live.Failure ?? "plugin-visualization-detached" });
        return null;
    }

    private bool IsCurrent(long selected, VisualizationPlaybackContext playback, PlaybackVisualizationFrame frame) =>
        selectionRevision == selected && state.DetachedReason is null && IsFresh(playback, windowBegan, frame);

    /// <summary>Requires frames from the same live playback window and within the bounded age.</summary>
    /// <remarks>2026-11-26: Use the same audio window validation in SCR25 for FR-PLUGINS-001#ac-visualize.</remarks>
    private bool IsFresh(VisualizationPlaybackContext? playback, long window, PlaybackVisualizationFrame frame) =>
        context == playback && windowBegan == window && state.Supported &&
        time.GetElapsedTime(frame.CapturedAt) is var age && age >= TimeSpan.Zero && age < PlaybackVisualizationFrame.MaximumAge &&
        time.GetElapsedTime(window, frame.CapturedAt).TotalSeconds >= (double)PlaybackVisualizationFrame.WindowSamples / frame.SampleRate;

    private static bool Valid(PlaybackVisualizationFrame frame) => frame.SampleRate is >= 8000 and <= 384000 &&
        !frame.Waveform.IsDefault && frame.Waveform.Length == PlaybackVisualizationFrame.WaveformPoints &&
        !frame.Spectrum.IsDefault && frame.Spectrum.Length == PlaybackVisualizationFrame.SpectrumBands &&
        frame.Waveform.All(value => value is >= -1 and <= 1) && frame.Spectrum.All(value => value is >= 0 and <= 1);

    private void Set(VisualizationState next)
    {
        if (next != state)
            state = next with { Revision = state.Revision + 1 };
    }

    private Outcome<VisualizationState> Success() => new Outcome<VisualizationState>.Success(state);
    private Outcome<VisualizationState> Preview(VisualizationChoice choice, VisualizationValues? frame = null) =>
        new Outcome<VisualizationState>.Success(new(sessionId, state.Revision, choice, state.Supported, frame));
    private static Outcome<VisualizationState> Invalid(string code) => new Outcome<VisualizationState>.Invalid([new(code)]);
}
