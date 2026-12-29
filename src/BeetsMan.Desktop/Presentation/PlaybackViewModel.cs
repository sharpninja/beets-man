using System.Collections.Immutable;
using System.ComponentModel;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using CommunityToolkit.Mvvm.Input;

namespace BeetsMan.Desktop.Presentation;

/// <summary>Identifies the original track and selected position at the end of a seek gesture.</summary>
public sealed record SeekGesture(Guid TrackId, TimeSpan Position, DeckId? DeckId = null);

/// <summary>Contains the track selected for an independent deck.</summary>
public sealed record DeckCue(DeckId DeckId, Guid TrackId);

/// <summary>Contains the requested gain for an individual deck.</summary>
public sealed record DeckGainInput(DeckId DeckId, double Gain);

/// <summary>Owns transport, seek, and mixer commands for a shared playback session.</summary>
/// <remarks>2026-11-24: Bind FR-PLAYER-001#ac-transport, ac-mix and ac-fade without changing the audio backend.</remarks>
/// <remarks>2026-11-26: Apply master gain and equalizer changes while the controls move for FR-PLAYER-001#ac-transport and ac-mix.</remarks>
public sealed partial class PlaybackViewModel : PresentationViewModel
{
    private readonly PlaybackPresentation playback;
    private readonly Dictionary<PlaybackCapabilities, ICommand<PlaybackState>> pendingAudioEdits = [];
    private TaskCompletionSource? audioEdits;

    /// <summary>Creates the transport ViewModel over a shared session.</summary>
    public PlaybackViewModel(PresentationServices services, PlaybackPresentation playback) : base(services, playback.SessionId)
    {
        this.playback = playback;
        playback.PropertyChanged += OnPlaybackChanged;
    }

    /// <summary>Gets the latest snapshot independent of window mode.</summary>
    public PlaybackState? State => playback.State;

    /// <summary>Gets whether a live slider is updating the current mix on the shared write lane.</summary>
    internal bool IsAdjustingAudio => audioEdits is not null;

    /// <summary>Starts the audio CD confirmed by the local picker.</summary>
    /// <remarks>2026-12-29: Use the current queue revision for FR-PLAYQUEUE-001#ac-cd-album-mode.</remarks>
    internal Task PlayAudioDiscAsync(string deviceId, string layoutDigest, CancellationToken token) =>
        State is { } state && CanTransport() ? Send(new PlayAudioDisc(playback.SessionId, state.Queue.QueueRevision, deviceId, layoutDigest), token) :
            Task.CompletedTask;

    [RelayCommand]
    private Task LoadAsync(CancellationToken token) =>
        ReadAsync(new GetPlaybackState(playback.SessionId), "playback", playback.Apply, token, playback.Accepts);

    [RelayCommand(CanExecute = nameof(CanTransport))]
    private Task PlayPauseAsync(CancellationToken token) => TransportAsync(
        State?.Status == TransportStatus.Playing ? TransportAction.Pause : TransportAction.Play, null, token);

    [RelayCommand(CanExecute = nameof(CanTransport))]
    private Task PauseAsync(CancellationToken token) => TransportAsync(TransportAction.Pause, null, token);

    [RelayCommand(CanExecute = nameof(CanTransport))]
    private Task NextAsync(CancellationToken token) => TransportAsync(TransportAction.Next, null, token);

    [RelayCommand(CanExecute = nameof(CanTransport))]
    private Task PreviousAsync(CancellationToken token) => TransportAsync(TransportAction.Previous, null, token);

    [RelayCommand(CanExecute = nameof(CanTransport))]
    private Task StopAsync(CancellationToken token) => TransportAsync(TransportAction.Stop, null, token);

    [RelayCommand(CanExecute = nameof(CanMix))]
    private Task PlayDeckAsync(DeckId deck, CancellationToken token) => TransportAsync(TransportAction.Play, deck, token);

    /// <summary>Lets the playback lane resolve play or pause for the named prepared deck.</summary>
    /// <remarks>2026-11-26: Bind the independent SCR14 transport for FR-PLAYER-001#ac-transport.</remarks>
    [RelayCommand(CanExecute = nameof(CanToggleDeck))]
    private Task ToggleDeckAsync(DeckId deck, CancellationToken token) => TransportAsync(TransportAction.TogglePlayPause, deck, token);

    [RelayCommand(CanExecute = nameof(CanSeek))]
    private Task CommitSeekAsync(SeekGesture input, CancellationToken token) => CanSeek(input)
        ? Send(new Seek(playback.SessionId, input.TrackId, input.Position, input.DeckId), token) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanMix))]
    private Task CueDeckAsync(DeckCue input, CancellationToken token) =>
        Send(new CueDeck(playback.SessionId, input.DeckId, input.TrackId), token);

    [RelayCommand(CanExecute = nameof(CanVolume), AllowConcurrentExecutions = true)]
    private Task SetVolumeAsync(double gain) =>
        UpdateAudioAsync(PlaybackCapabilities.Volume, new SetMix(playback.SessionId, new MixEdit.MasterGain(gain)));

    [RelayCommand(CanExecute = nameof(CanMix))]
    private Task SetDeckGainAsync(DeckGainInput input, CancellationToken token) => MixAsync(new MixEdit.DeckGain(input.DeckId, input.Gain), token);

    [RelayCommand(CanExecute = nameof(CanMoveCrossfader), AllowConcurrentExecutions = true)]
    private Task MoveCrossfaderAsync(double position) =>
        UpdateAudioAsync(PlaybackCapabilities.Mixer, new SetMix(playback.SessionId, new MixEdit.CrossfaderPosition(position)));

    [RelayCommand(CanExecute = nameof(CanMix))]
    private Task ToggleAutoFadeAsync(bool enabled, CancellationToken token) => MixAsync(new MixEdit.AutoFadeEnabled(enabled), token);

    [RelayCommand(CanExecute = nameof(CanAdjustBands), AllowConcurrentExecutions = true)]
    private Task ApplyEqualizerAsync(ImmutableArray<double> bands) =>
        UpdateAudioAsync(PlaybackCapabilities.Equalizer, new SetEqualizer(playback.SessionId, new EqualizerEdit.ApplyBands(bands)));

    [RelayCommand(CanExecute = nameof(CanEqualize))]
    private Task ResetEqualizerAsync(CancellationToken token) => EqAsync(new EqualizerEdit.ResetBands(), token);

    [RelayCommand(CanExecute = nameof(CanEqualize))]
    private Task SetEqBypassAsync(bool enabled, CancellationToken token) => EqAsync(new EqualizerEdit.Bypass(enabled), token);

    [RelayCommand(CanExecute = nameof(CanTransport))]
    private Task SetShuffleAsync(bool enabled, CancellationToken token) =>
        Send(new SetQueuePlaybackOptions(playback.SessionId, new QueuePlaybackEdit.Shuffle(enabled)), token);

    [RelayCommand(CanExecute = nameof(CanTransport))]
    private Task SetRepeatAsync(RepeatMode mode, CancellationToken token) =>
        Send(new SetQueuePlaybackOptions(playback.SessionId, new QueuePlaybackEdit.Repeat(mode)), token);

    /// <summary>Projects a current application event through the UI scheduler.</summary>
    public Task ReceiveAsync(PlaybackState incoming) => PostAsync(Scope, () =>
    {
        if (playback.Accepts(incoming))
            playback.Apply(incoming);
    });

    /// <inheritdoc />
    /// <remarks>2026-11-27: Retire SCR12's waveform request with the playback owner for FR-PLUGINS-001#ac-visualize.</remarks>
    protected override void OnDisposed()
    {
        playback.PropertyChanged -= OnPlaybackChanged;
        SetNowPlayingWaveformVisible(false);
    }

    protected override void OnWriteAvailabilityChanged()
    {
        PlayPauseCommand.NotifyCanExecuteChanged(); PauseCommand.NotifyCanExecuteChanged();
        NextCommand.NotifyCanExecuteChanged(); PreviousCommand.NotifyCanExecuteChanged(); StopCommand.NotifyCanExecuteChanged();
        PlayDeckCommand.NotifyCanExecuteChanged(); ToggleDeckCommand.NotifyCanExecuteChanged(); CueDeckCommand.NotifyCanExecuteChanged(); CommitSeekCommand.NotifyCanExecuteChanged();
        SetVolumeCommand.NotifyCanExecuteChanged(); SetDeckGainCommand.NotifyCanExecuteChanged(); MoveCrossfaderCommand.NotifyCanExecuteChanged();
        ToggleAutoFadeCommand.NotifyCanExecuteChanged(); ApplyEqualizerCommand.NotifyCanExecuteChanged(); ResetEqualizerCommand.NotifyCanExecuteChanged();
        SetEqBypassCommand.NotifyCanExecuteChanged(); SetShuffleCommand.NotifyCanExecuteChanged(); SetRepeatCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Updates UI bindings for the acknowledged playback state.</summary>
    /// <remarks>2026-11-27: Clear stale SCR12 samples on an output transition for FR-PLUGINS-001#ac-visualize.</remarks>
    private void OnPlaybackChanged(object? sender, PropertyChangedEventArgs args)
    {
        RefreshWaveformContext();
        OnPropertyChanged(nameof(State));
        OnWriteAvailabilityChanged();
    }

    private bool CanTransport() => CanWrite && Supports(PlaybackCapabilities.Transport);
    private bool CanVolume() => CanAdjustAudio(PlaybackCapabilities.Volume);
    private bool CanMix() => CanWrite && Supports(PlaybackCapabilities.Mixer);
    private bool CanToggleDeck(DeckId deck) => CanMix() && CanTransport() && State is { Decks.IsDefaultOrEmpty: false } state &&
        state.Decks.Any(item => item.DeckId == deck && item is { Ready: true, TrackId: not null });
    private bool CanMoveCrossfader() => CanAdjustAudio(PlaybackCapabilities.Mixer);
    private bool CanAdjustBands() => CanAdjustAudio(PlaybackCapabilities.Equalizer);
    private bool CanAdjustAudio(PlaybackCapabilities capability) => IsActive && (CanWrite || IsAdjustingAudio) && Supports(capability);
    private bool CanEqualize() => CanWrite && Supports(PlaybackCapabilities.Equalizer);

    /// <summary>Dispatches the first edit immediately, retaining the latest pending value of each control during a write.</summary>
    private Task UpdateAudioAsync(PlaybackCapabilities capability, ICommand<PlaybackState> request)
    {
        if (!CanAdjustAudio(capability))
            return Task.CompletedTask;
        pendingAudioEdits[capability] = request;
        if (audioEdits is { } running)
            return running.Task;

        audioEdits = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return DrainAudioEditsAsync(audioEdits, Scope);
    }

    /// <summary>Serializes edits on the existing playback write lane while the owning scope is current.</summary>
    private async Task DrainAudioEditsAsync(TaskCompletionSource completion, PresentationScope scope)
    {
        try
        {
            while (IsActive && Scope == scope && pendingAudioEdits.Count > 0)
            {
                var (capability, request) = pendingAudioEdits.First();
                pendingAudioEdits.Remove(capability);
                if (Supports(capability))
                    await Send(request, CancellationToken.None);
            }
        }
        finally
        {
            pendingAudioEdits.Clear();
            audioEdits = null;
            OnWriteAvailabilityChanged();
            completion.TrySetResult();
        }
    }

    private bool CanSeek(SeekGesture? input) => CanWrite && Supports(PlaybackCapabilities.Seek) && input is not null &&
        input.Position >= TimeSpan.Zero && (input.DeckId is { } deck
            ? State is { Decks.IsDefaultOrEmpty: false } current && current.Decks.Any(item => item.DeckId == deck && item.TrackId == input.TrackId)
            : State?.ActiveTrackId == input.TrackId);

    private bool Supports(PlaybackCapabilities capability) => (State?.Capabilities & capability) == capability;

    private Task TransportAsync(TransportAction action, DeckId? deck, CancellationToken token) =>
        Send(new Transport(playback.SessionId, action, deck), token);
    private Task MixAsync(MixEdit edit, CancellationToken token) => Send(new SetMix(playback.SessionId, edit), token);
    private Task EqAsync(EqualizerEdit edit, CancellationToken token) => Send(new SetEqualizer(playback.SessionId, edit), token);
    /// <summary>Applies the chosen recording mode through the existing playback session.</summary>
    /// <remarks>2026-12-27: Expose verified options for FR-TRACKVERSION-001#ac-verified-modes.</remarks>
    [RelayCommand]
    private Task SetRecordingModeAsync(RecordingSelectionMode mode, CancellationToken token) =>
        Send(new SetRecordingMode(playback.SessionId, mode), token);

    /// <summary>Confirms or cancels the current exact recording fallback.</summary>
    /// <remarks>2026-12-27: Preserve the existing queue when dismissing a fallback for FR-TRACKVERSION-001#ac-album-precedence.</remarks>
    [RelayCommand]
    private Task DecideRecordingFallbackAsync(bool accept, CancellationToken token) => State?.Recording?.OfferId is { } offer
        ? Send(new DecideRecordingFallback(playback.SessionId, offer, accept), token) : Task.CompletedTask;

    /// <inheritdoc />
    /// <remarks>2026-12-27: Resolve recording mode and confirmation through the current Direct queue owner for FR-TRACKVERSION-001#ac-album-precedence.</remarks>
    protected override DirectPeerCatalogTarget? CatalogForRequest(object request) =>
        request is SetRecordingMode or DecideRecordingFallback ? State?.Queue.DirectCatalog : base.CatalogForRequest(request);

    private Task Send(ICommand<PlaybackState> request, CancellationToken token) =>
        WriteAsync(request, playback.Apply, token, playback.Accepts);
}
