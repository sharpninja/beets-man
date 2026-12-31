using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using SoundFlow.Abstracts;
using SoundFlow.Backends.MiniAudio;
using SoundFlow.Codecs.FFMpeg;
using SoundFlow.Components;
using SoundFlow.Enums;
using SoundFlow.Interfaces;
using SoundFlow.Metadata;
using SoundFlow.Metadata.Models;
using SoundFlow.Structs;
using NativePlaybackState = SoundFlow.Enums.PlaybackState;

namespace BeetsMan.Desktop.Adapters.Playback;

/// <summary>Owns the two local SoundFlow players attached to the supplied audio mixer.</summary>
/// <remarks>2026-11-24: Bind FR-PLAYER-001#ac-transport and ac-mix to SoundFlow, MiniAudio, and FFmpeg under TR-PLAYER-ARCH-001.</remarks>
/// <remarks>2026-11-25: Apply independent deck gain, linear manual crossfade, and master EQ for FR-PLAYER-001#ac-mix.</remarks>
public sealed class SoundFlowDecks : IPlaybackSeekTarget, IPlaybackMixTarget, IPlaybackLevelingReadback, INativePlaybackLevelingTarget, IDisposable
{
    private readonly object gate = new();
    private readonly Dictionary<DeckId, LoadedDeck> decks = [];
    private readonly AudioEngine engine;
    private readonly Mixer mixer;
    private readonly AudioFormat format;
    private readonly Action abandonAutomaticFade;
    private readonly IPlaybackLoudnessAnalyzer? loudnessAnalysis;
    private PlaybackMixSettings mix = PlaybackMixSettings.Default;
    private SoundFlowMasterEqualizer? equalizer;
    private ImmutableArray<double> preparedBands = PlaybackMixSettings.Default.EqualizerBands;
    private bool preparedBypass;
    private AppliedPlaybackEqualizer? appliedEqualizer;
    private AppliedPlaybackLeveling? appliedLeveling;
    private NativePlaybackPolicy? liveLeveling;
    private bool disposed;

    /// <summary>Creates a mixer graph and applies optional controls before a deck starts.</summary>
    public SoundFlowDecks(AudioEngine engine, Mixer mixer, AudioFormat format, Action abandonAutomaticFade, PlaybackMixSettings? initialMix = null,
        IPlaybackLoudnessAnalyzer? loudnessAnalysis = null)
    {
        this.engine = engine;
        this.mixer = mixer;
        this.format = format;
        this.abandonAutomaticFade = abandonAutomaticFade;
        this.loudnessAnalysis = loudnessAnalysis;
        if (initialMix is not null)
        {
            if (!initialMix.IsValid())
                throw new ArgumentException("Invalid initial audio mix.", nameof(initialMix));
            ConfigureMix(initialMix);
        }
    }

    /// <summary>Creates the MiniAudio engine with the application's required FFmpeg codec extension.</summary>
    public static MiniAudioEngine CreateEngine()
    {
        var engine = new MiniAudioEngine();
        try
        {
            var ffmpeg = new FFmpegCodecFactory();
            engine.RegisterCodecFactory(ffmpeg);
            engine.SetCodecPriority(ffmpeg.FactoryId, -100);
            return engine;
        }
        catch
        {
            engine.Dispose();
            throw;
        }
    }

    /// <summary>Loads a resolved local file without changing the existing deck when preparation fails.</summary>
    public Task<Outcome<DeckState>> PrepareAsync(DeckId deck, Guid trackId, string localPath, CancellationToken token) =>
        PrepareAsync(deck, trackId, localPath, TimeSpan.Zero, TransportStatus.Stopped, token);

    /// <summary>Loads and positions a new deck before replacing the current player.</summary>
    /// <remarks>2026-11-24: Prepare an incoming track before touching the outgoing track for FR-PLAYER-001#ac-transport and ac-fade.</remarks>
    public Task<Outcome<DeckState>> PrepareAsync(DeckId deck, Guid trackId, string localPath, TimeSpan position,
        TransportStatus status, CancellationToken token) =>
        PrepareAsync(deck, trackId, localPath, position, status, ResolvedNativePlaybackPolicy.Default, token);

    /// <summary>Loads a track with a policy already resolved on the control path.</summary>
    /// <remarks>2026-12-27: Publish bounded native gain and one active EQ bank for TR-PLAYBACKPROFILE-ARCH-001#ac-contract and FR-PLAYBACKPROFILE-001#ac-loudness and ac-eq-profiles.</remarks>
    internal Task<Outcome<DeckState>> PrepareAsync(DeckId deck, Guid trackId, string localPath, TimeSpan position,
        TransportStatus status, ResolvedNativePlaybackPolicy policy, CancellationToken token) =>
        !Path.IsPathFullyQualified(localPath) ? Task.FromResult<Outcome<DeckState>>(new Outcome<DeckState>.Invalid([new("invalid-deck-source")])) :
        PrepareSourceAsync(deck, trackId, () => File.OpenRead(localPath), localPath, position, status, policy, token);

    /// <summary>Routes CD-DA PCM through the existing decoder, buffering, transport and output controls.</summary>
    /// <remarks>2026-12-29: Admit a native sector-backed stream for FR-PLAYQUEUE-001#ac-cd-album-mode.</remarks>
    internal Task<Outcome<DeckState>> PrepareOpticalAsync(DeckId deck, Guid trackId, Stream stream, TimeSpan position,
        TransportStatus status, CancellationToken token) =>
        PrepareSourceAsync(deck, trackId, () => stream, null, position, status, ResolvedNativePlaybackPolicy.Default, token);

    /// <summary>Installs the new player only after its source can be opened, buffered and positioned.</summary>
    /// <remarks>2026-12-29: Reuse the verified mixer path for FR-PLAYQUEUE-001#ac-cd-album-mode.</remarks>
    private async Task<Outcome<DeckState>> PrepareSourceAsync(DeckId deck, Guid trackId, Func<Stream> open, string? localPath,
        TimeSpan position, TransportStatus status, ResolvedNativePlaybackPolicy policy, CancellationToken token)
    {
        var result = await InvokeAsync<DeckState>(() =>
        {
            if (!Enum.IsDefined(deck) || !Enum.IsDefined(status) || trackId == Guid.Empty || position < TimeSpan.Zero)
                return new Outcome<DeckState>.Invalid([new("invalid-deck-source")]);
            var player = OpenPlayer(open());
            var installed = false;
            try
            {
                player.Volume = 0;
                if (position > TimeSpan.Zero)
                {
                    var resumePosition = player.Duration > 0 && position.TotalSeconds > player.Duration
                        ? TimeSpan.FromSeconds(player.Duration) : position;
                    if (!player.Seek(resumePosition))
                        return new Outcome<DeckState>.DependencyFailure("decoder-seek-failed", false);
                }
                token.ThrowIfCancellationRequested();
                if (status == TransportStatus.Paused)
                {
                    player.Play();
                    player.Pause();
                }
                else if (status == TransportStatus.Playing)
                    player.Play();
                mixer.AddComponent(player);
                installed = true;
            }
            finally
            {
                if (!installed)
                    player.Dispose();
            }
            if (decks.TryGetValue(deck, out var previous))
                ClosePlayer(previous.Player);
            var prepared = liveLeveling is { } accepted ? RetargetLeveling(policy, accepted) : policy;
            var loaded = new LoadedDeck(trackId, localPath, player, prepared);
            decks[deck] = loaded;
            ConfigureMix(mix);
            if (status == TransportStatus.Playing)
                abandonAutomaticFade();
            return new Outcome<DeckState>.Success(Snapshot(deck, loaded));
        }, token).ConfigureAwait(false);
        if (result is Outcome<DeckState>.Success && Volatile.Read(ref liveLeveling) is { } current)
            await MeasurePreparedLevelingAsync(current).ConfigureAwait(false);
        return result;
    }

    /// <summary>Applies an explicit transport state to an already prepared deck.</summary>
    public Task<Outcome<DeckState>> ChangeStatusAsync(DeckId deck, TransportStatus status, CancellationToken token) =>
        ChangeStatusAsync(deck, null, status, token);

    /// <summary>Applies transport to the captured track occupying an already prepared deck.</summary>
    public Task<Outcome<DeckState>> ChangeStatusAsync(DeckId deck, Guid? expectedTrackId, TransportStatus status, CancellationToken token) =>
        InvokeAsync<DeckState>(() =>
        {
            if (!decks.TryGetValue(deck, out var loaded))
                return new Outcome<DeckState>.Invalid([new("deck-not-prepared")]);
            if (expectedTrackId is { } trackId && loaded.TrackId != trackId)
                return new Outcome<DeckState>.Conflict("transport-track-changed", null);
            switch (status)
            {
                case TransportStatus.Playing: loaded.Player.Play(); break;
                case TransportStatus.Paused: loaded.Player.Pause(); break;
                case TransportStatus.Stopped:
                    loaded.Player.Stop();
                    abandonAutomaticFade();
                    break;
                default: return new Outcome<DeckState>.Invalid([new("invalid-deck-status")]);
            }
            return new Outcome<DeckState>.Success(Snapshot(deck, loaded));
        }, token);

    /// <inheritdoc />
    public Task<Outcome<DeckState>> SeekAsync(DeckId deck, Guid trackId, TimeSpan position, CancellationToken cancellationToken) =>
        InvokeAsync<DeckState>(() =>
        {
            if (!decks.TryGetValue(deck, out var loaded) || loaded.TrackId != trackId)
                return new Outcome<DeckState>.Conflict("seek-track-changed", null);
            if (position < TimeSpan.Zero || loaded.Player.Duration > 0 && position.TotalSeconds > loaded.Player.Duration)
                return new Outcome<DeckState>.Invalid([new("seek-position-out-of-range")]);
            // 2026-12-27: Publish the replacement prepared frames before resuming the same deck.
            var player = loaded.Player;
            var resume = player.State == NativePlaybackState.Playing;
            if (resume)
                player.Pause();
            try
            {
                if (!player.Seek(position))
                    return new Outcome<DeckState>.DependencyFailure("decoder-seek-failed", false);
            }
            finally
            {
                if (resume)
                    player.Play();
            }
            abandonAutomaticFade();
            return new Outcome<DeckState>.Success(Snapshot(deck, loaded));
        }, cancellationToken);

    /// <summary>Reads the current native position while keeping the requested deck identity stable.</summary>
    /// <remarks>2026-11-24: Expose current native transport time for FR-PLAYER-001#ac-transport.</remarks>
    public Task<Outcome<DeckState>> ReadAsync(DeckId deck, Guid trackId, CancellationToken cancellationToken) =>
        InvokeAsync<DeckState>(() =>
        {
            if (!decks.TryGetValue(deck, out var loaded) || loaded.TrackId != trackId)
                return new Outcome<DeckState>.Conflict("transport-track-changed", null);
            var snapshot = Snapshot(deck, loaded);
            // 2026-12-27: A decoder failure cannot advance the queue as a natural end for TEST-PLAYBACKPROFILE-001#ac-callback-source-isolation.
            return snapshot.ErrorCode is { } error
                ? new Outcome<DeckState>.DependencyFailure(error, false)
                : new Outcome<DeckState>.Success(snapshot);
        }, cancellationToken);

    /// <inheritdoc />
    public Task<Outcome<bool>> ApplyMixAsync(PlaybackMixSettings settings, bool abandonFade, CancellationToken token) =>
        InvokeAsync<bool>(() =>
        {
            if (!settings.IsValid())
                return new Outcome<bool>.Invalid([new("invalid-audio-mix")]);
            if (abandonFade)
                abandonAutomaticFade();
            ConfigureMix(settings);
            return new Outcome<bool>.Success(true);
        }, token);

    /// <inheritdoc />
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            foreach (var deck in decks.Values)
                ClosePlayer(deck.Player);
            decks.Clear();
            Volatile.Write(ref appliedEqualizer, null);
            Volatile.Write(ref appliedLeveling, null);
            if (equalizer is not null)
                mixer.RemoveModifier(equalizer);
            disposed = true;
        }
    }

    /// <summary>Reads the last published mixer EQ selection from the control thread.</summary>
    /// <remarks>2026-12-27: Keep EQ readback aligned with the actual filter bank for FR-PLAYBACKPROFILE-001#ac-eq-profiles.</remarks>
    internal AppliedPlaybackEqualizer? ReadAppliedEqualizer() => Volatile.Read(ref appliedEqualizer);

    /// <inheritdoc />
    /// <remarks>2026-12-27: Return exactly the gain computed alongside the prepared mixer controls for FR-PLAYBACKPROFILE-001#ac-loudness.</remarks>
    public AppliedPlaybackLeveling? ReadAppliedLeveling() => Volatile.Read(ref appliedLeveling);

    /// <inheritdoc />
    /// <remarks>2026-12-28: Update gain on the same prepared player outside the audio callback for FR-PLAYBACKPROFILE-001#ac-loudness.</remarks>
    public async Task ApplyLevelingAsync(NativePlaybackPolicy accepted)
    {
        lock (gate)
        {
            if (disposed)
                return;
            Volatile.Write(ref liveLeveling, accepted);
            foreach (var (id, loaded) in decks.ToArray())
                decks[id] = loaded with { Policy = RetargetLeveling(loaded.Policy, accepted) };
            ConfigureMix(mix);
        }
        await MeasurePreparedLevelingAsync(accepted).ConfigureAwait(false);
    }

    /// <summary>Measures a source first enabled after preparation and discards a result for a replaced player or policy.</summary>
    /// <remarks>2026-12-28: Keep analysis off the mixer lock and callback for FR-PLAYBACKPROFILE-001#ac-loudness.</remarks>
    private async Task MeasurePreparedLevelingAsync(NativePlaybackPolicy accepted)
    {
        if (!accepted.LoudnessEnabled || loudnessAnalysis is null)
            return;
        KeyValuePair<DeckId, LoadedDeck>[] pending;
        lock (gate)
        {
            if (disposed || !ReferenceEquals(liveLeveling, accepted))
                return;
            pending = decks.Where(item => item.Value.LocalPath is not null && NeedsLevelingMeasurement(item.Value.Policy)).ToArray();
        }
        foreach (var (id, captured) in pending)
        {
            if (captured.LocalPath is not { } path)
                continue;
            var measured = await loudnessAnalysis.MeasureAsync(path, CancellationToken.None).ConfigureAwait(false);
            if (measured is null)
                continue;
            lock (gate)
            {
                if (disposed || !ReferenceEquals(liveLeveling, accepted) || !decks.TryGetValue(id, out var current) ||
                    !ReferenceEquals(captured.Player, current.Player) || !NeedsLevelingMeasurement(current.Policy))
                    continue;
                var source = current.Policy with { LevelingSource = new(measured.IntegratedLufs), SourceTruePeakDb = measured.TruePeakDb };
                decks[id] = current with { Policy = RetargetLeveling(source, accepted) };
                ConfigureMix(mix);
            }
        }
    }

    /// <summary>Requires both integrated loudness and true peak before applying measured headroom.</summary>
    private static bool NeedsLevelingMeasurement(ResolvedNativePlaybackPolicy policy) =>
        policy.LevelingSource is { } source && (source.IntegratedLufs is null || policy.SourceTruePeakDb is null);

    /// <summary>Derives the current target gain while preserving the prepared track's EQ, crossfade and measured headroom.</summary>
    /// <remarks>2026-12-28: Reuse the exact native source for FR-PLAYBACKPROFILE-001#ac-loudness.</remarks>
    private static ResolvedNativePlaybackPolicy RetargetLeveling(ResolvedNativePlaybackPolicy prepared, NativePlaybackPolicy accepted)
    {
        if (prepared.LevelingSource is null)
            return prepared;
        return accepted.LoudnessEnabled && prepared.LevelingSource.IntegratedLufs is { } integrated
            ? prepared with { LoudnessTargetLufs = accepted.TargetLufs, RequestedGainDb = accepted.TargetLufs - integrated }
            : prepared with { LoudnessTargetLufs = null, RequestedGainDb = 0 };
    }

    /// <summary>Reads the prepared offset without consulting the catalog or changing the owning deck.</summary>
    /// <remarks>2026-12-27: Fence the outgoing track read for FR-PLAYBACKPROFILE-001#ac-crossfade-offset.</remarks>
    internal TimeSpan? ReadPreparedCrossfadeOffset(DeckId deck, Guid track)
    {
        lock (gate)
            return decks.TryGetValue(deck, out var loaded) && loaded.TrackId == track ? loaded.Policy.OutgoingCrossfadeOffset : null;
    }

    private async Task<Outcome<TResult>> InvokeAsync<TResult>(Func<Outcome<TResult>> operation, CancellationToken token)
    {
        try
        {
            return await Task.Run(() =>
            {
                lock (gate)
                {
                    token.ThrowIfCancellationRequested();
                    ObjectDisposedException.ThrowIf(disposed, this);
                    return operation();
                }
            }, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new Outcome<TResult>.Cancelled();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
        {
            return new Outcome<TResult>.DependencyFailure("audio-backend-error", false);
        }
    }

    /// <summary>Opens a floating-point decoder and aligns the resulting channels and sample clock with the mixer.</summary>
    /// <remarks>2026-11-26: Keep FFmpeg PCM, duration, seeking, and hardware gain correct for FR-PLAYER-001#ac-transport and ac-mix.</remarks>
    private SoundPlayer OpenPlayer(Stream stream)
    {
        ISoundDecoder? decoder = null;
        MixerAudioProvider? provider = null;
        try
        {
            var read = SoundMetadataReader.Read(stream, new ReadOptions
            {
                ReadTags = false, ReadAlbumArt = false, DurationAccuracy = DurationAccuracy.FastEstimate
            });
            var metadata = read.IsSuccess ? read.Value : null;
            stream.Position = 0;
            var floatFormat = format with { Format = SampleFormat.F32 };
            decoder = metadata is not null
                ? engine.CreateDecoder(stream, metadata.FormatIdentifier, floatFormat)
                : engine.CreateDecoder(stream, out _, floatFormat);
            provider = new MixerAudioProvider(decoder, stream, metadata, floatFormat);
            return new SoundPlayer(engine, floatFormat, provider);
        }
        catch
        {
            if (provider is not null)
                provider.Dispose();
            else
            {
                try { decoder?.Dispose(); }
                finally { stream.Dispose(); }
            }
            throw;
        }
    }

    private void ClosePlayer(SoundPlayer player)
    {
        mixer.RemoveComponent(player);
        player.Dispose();
    }

    /// <summary>Prepares the selected filter bank and publishes gain on the serialized control path.</summary>
    /// <remarks>2026-12-27: Keep repository and EQ selection outside the callback and carry blend headroom for FR-PLAYBACKPROFILE-001#ac-loudness and ac-eq-profiles.</remarks>
    private void ConfigureMix(PlaybackMixSettings settings)
    {
        var selectedDeck = settings.CrossfaderPosition < 0.5 ? DeckId.A : DeckId.B;
        if (!decks.TryGetValue(selectedDeck, out var selected))
        {
            selectedDeck = selectedDeck == DeckId.A ? DeckId.B : DeckId.A;
            decks.TryGetValue(selectedDeck, out selected);
        }
        var profile = selected?.Policy.Equalizer;
        var bands = profile is not null && !settings.EqualizerBypassed
            ? profile.Gains.Select(band => band.GainDb).ToImmutableArray() : settings.EqualizerBands;
        if (preparedBypass != settings.EqualizerBypassed || !preparedBands.SequenceEqual(bands))
        {
            if (equalizer is null)
            {
                equalizer = new(format);
                mixer.AddModifier(equalizer);
            }
            equalizer.Configure(bands, settings.EqualizerBypassed);
            preparedBands = bands;
            preparedBypass = settings.EqualizerBypassed;
        }

        var a = RequestedDeckGain(DeckId.A, settings);
        var b = RequestedDeckGain(DeckId.B, settings);
        var master = settings.MasterGain;
        var headroomReductionDb = 0d;
        var applyNativeHeadroom = profile is not null || decks.Values.Any(deck => deck.Policy.RequestedGainDb != 0);
        if (applyNativeHeadroom && master > 0)
        {
            var preamp = settings.EqualizerBypassed ? 0 : profile?.PreampDb ?? 0;
            var peakEqGain = settings.EqualizerBypassed ? 1 : ToAmplitude(bands.Sum(db => Math.Max(0, db)));
            var scale = ToAmplitude(preamp);
            var sourceA = decks.GetValueOrDefault(DeckId.A)?.Policy.SourceTruePeakDb;
            var sourceB = decks.GetValueOrDefault(DeckId.B)?.Policy.SourceTruePeakDb;
            var peak = (a * ToAmplitude(sourceA ?? 0) + b * ToAmplitude(sourceB ?? 0)) * scale * Math.Max(1, master * peakEqGain);
            if (peak > 1)
            {
                scale /= peak;
                headroomReductionDb = 20 * Math.Log10(peak);
            }
            a *= scale;
            b *= scale;
        }
        mixer.Volume = (float)master;
        if (decks.TryGetValue(DeckId.A, out var first))
            first.Player.Volume = (float)a;
        if (decks.TryGetValue(DeckId.B, out var second))
            second.Player.Volume = (float)b;
        mix = settings;
        Volatile.Write(ref appliedEqualizer, selected is null
            ? null
            : new(selectedDeck, profile?.ProfileId, profile?.Name, selected.Policy.EqualizerSource, settings.EqualizerBypassed));
        var audible = master > 0 && (selectedDeck == DeckId.A ? a : b) > 0;
        Volatile.Write(ref appliedLeveling, audible && selected is { Policy.LoudnessTargetLufs: { } target }
            ? new(selectedDeck, selected.TrackId, target, selected.Policy.RequestedGainDb, selected.Policy.RequestedGainDb - headroomReductionDb)
            : null);
    }

    /// <summary>Combines the existing manual gain and blend with an already resolved track gain.</summary>
    private double RequestedDeckGain(DeckId deck, PlaybackMixSettings settings)
    {
        if (!decks.TryGetValue(deck, out var loaded))
            return 0;
        var blend = deck == DeckId.A ? 1 - settings.CrossfaderPosition : settings.CrossfaderPosition;
        return settings.DeckGain(deck) * blend * ToAmplitude(loaded.Policy.RequestedGainDb);
    }

    /// <summary>Converts a finite control gain to bounded linear amplitude.</summary>
    private static double ToAmplitude(double db) => Math.Pow(10, Math.Clamp(db, -240, 240) / 20);

    /// <summary>Reports actual source progress and any source failure for the prepared deck.</summary>
    /// <remarks>2026-12-27: Ignore underrun silence in the playback clock for TEST-PLAYBACKPROFILE-001#ac-callback-source-isolation.</remarks>
    /// <remarks>2026-12-30: Report the logical duration on a stopped, drained source for FR-PLAYBACKPROFILE-001#ac-crossfade-offset.</remarks>
    private DeckState Snapshot(DeckId deck, LoadedDeck loaded)
    {
        var player = loaded.Player;
        var status = player.State switch
        {
            NativePlaybackState.Playing => TransportStatus.Playing,
            NativePlaybackState.Paused => TransportStatus.Paused,
            _ => TransportStatus.Stopped
        };
        var duration = float.IsFinite(player.Duration) && player.Duration > 0 ? TimeSpan.FromSeconds(player.Duration) : (TimeSpan?)null;
        var provider = player.DataProvider;
        var position = TimeSpan.FromSeconds((double)provider.Position / format.Channels / provider.SampleRate);
        if (duration is { } end && (position > end || status == TransportStatus.Stopped && provider is MixerAudioProvider { SourceDrained: true }))
            position = end;
        var error = provider is MixerAudioProvider { SourceFailed: true } ? "decoder-read-failed" : null;
        return new(deck, loaded.TrackId, position, duration, status, true, mix.DeckGain(deck), error);
    }

    /// <summary>Retains the exact prepared player and source for later control changes.</summary>
    /// <remarks>2026-12-28: Identify and fence live analysis for FR-PLAYBACKPROFILE-001#ac-loudness.</remarks>
    private sealed record LoadedDeck(Guid TrackId, string? LocalPath, SoundPlayer Player, ResolvedNativePlaybackPolicy Policy);
}
