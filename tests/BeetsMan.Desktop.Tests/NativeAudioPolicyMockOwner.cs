using System.Collections.Immutable;
using static BeetsMan.Testing.NativeAudioPolicyScenario;

namespace BeetsMan.Testing;

internal enum NativeAudioDefect
{
    None, StaleTargetRevision, StaleStoredGain, TrackLosesToAlbum, DropsSavedTrackAssignment, ResolvesProfileInCallback,
    LimitsTrackProfileReuse, ClearsEveryMatchingTrackAssignment, OmitsEqSourceDigest, OmitsEqMediaDigests, RewritesMediaOnEqAssignment, ReturnsEqDigestPlaceholders,
    ReadsRepositoryInCallback, ReadsFileInCallback, LooksUpProviderInCallback, LogsInCallback, DispatchesInCallback, IgnoresHeadroom,
    LimitsSafeSignal, RendersRequestedGain, RewritesMedia, WrongPresetCenter, WrongPresetBand, StacksGenreProfiles, LosesGenreOrder,
    IgnoresGenreOff, FadeFromStart, FadesWithoutPlayableSuccessor, KeepsClearedFade, ClaimsUnverifiedBypass, AcceptsForeignBypass,
    GenreWinsOverTrack, GenreWinsOverAlbum, KeepsDuplicateGenrePriorities, DropsVerificationFailure, AcceptsFailedVerification,
    AcceptsForeignFailedVerification,
    AcceptsOtherBackendBypass, CarriesOldBackendVerification, RewritesNativeGenreTags, RewritesEmbeddedGenreTags,
    DisablesLevelingOnBypass, DropsGainDuringBypass, DisablesEqualizerOnStaleProof, DropsEqualizerDuringBypass,
    ChangesLevelingOnFailedProof, SharesAlbumFadeOffset, ClearsAllFadeOffsets, DropsPreparedFadeOffset,
    RejectsZeroFadeOffset, RejectsFullDurationFadeOffset, IgnoresAutoFadeOff, DefersForShorterSuccessor
}

/// <summary>Independent test-owned settings, playback-clock, renderer and endpoint owners for the Task 5 audio claims.</summary>
internal sealed class NativeAudioPolicyMockOwner : INativeAudioPolicyScenario
{
    private readonly NativeAudioDefect defect;
    private AudioPolicyStore store;
    private AudioEndpoint? confirmedEndpoint;
    private AudioEndpoint? failedEndpoint;
    private AudioCallbackObserver? observer;
    private int providerLookups;
    private int logEntries;
    private int dispatcherRequests;

    internal NativeAudioPolicyMockOwner(NativeAudioDefect defect = NativeAudioDefect.None) : this(defect, AudioPolicyStore.Seed(defect)) { }

    private NativeAudioPolicyMockOwner(NativeAudioDefect defect, AudioPolicyStore store)
    {
        this.defect = defect;
        this.store = store;
    }

    public Task<AudioGainPolicy> SaveGainPolicyAsync(bool enabled, double target)
    {
        var version = store.Policy.TargetRevision;
        if (defect != NativeAudioDefect.StaleTargetRevision && target != store.Policy.TargetLufs)
            version++;
        store = store with { Policy = new(enabled, target, version) };
        return Task.FromResult(store.Policy);
    }

    public Task<AudioGainPolicy> ReadGainPolicyAsync()
    {
        observer?.Record(AudioActivity.Repository);
        return Task.FromResult(store.Policy);
    }

    public Task MeasureAsync(AudioTrack track, double integratedLufs)
    {
        var gain = new AudioStoredGain(integratedLufs, store.Policy.TargetLufs - integratedLufs, store.Policy.TargetRevision);
        store = store with { Gains = store.Gains.SetItem(track, gain) };
        return Task.CompletedTask;
    }

    public Task<AudioGainReadback> ResolveGainAsync(AudioTrack track) => Task.FromResult(ResolveGain(track));

    public Task<INativeAudioPolicyScenario> ReopenAsync()
    {
        var retained = defect switch
        {
            NativeAudioDefect.DropsSavedTrackAssignment => store with { TrackAssignments = store.TrackAssignments.Clear() },
            NativeAudioDefect.LosesGenreOrder => store with { GenreOrder = [.. store.GenreOrder.Order(StringComparer.Ordinal)] },
            _ => store
        };
        return Task.FromResult<INativeAudioPolicyScenario>(new NativeAudioPolicyMockOwner(defect, retained));
    }

    public Task<ImmutableDictionary<string, string>> ReadMediaDigestsAsync()
    {
        var observed = ReadMediaDigests();
        return Task.FromResult(defect switch
        {
            NativeAudioDefect.OmitsEqSourceDigest => observed.Remove("Original.flac"),
            NativeAudioDefect.OmitsEqMediaDigests => observed.Clear(),
            NativeAudioDefect.ReturnsEqDigestPlaceholders => observed.ToImmutableDictionary(item => item.Key, _ => new string(' ', 64), StringComparer.Ordinal),
            _ => observed
        });
    }

    public Task SaveProfileAsync(AudioProfile profile)
    {
        store = store with { Profiles = store.Profiles.SetItem(profile.Key, profile) };
        return Task.CompletedTask;
    }

    /// <summary>Associates a named profile with one track or clears the track assignment.</summary>
    /// <remarks>2026-12-24: FR-PLAYBACKPROFILE-001#ac-eq-profiles and TEST-PLAYBACKPROFILE-001 exercise one-owner and shared-clear faults.</remarks>
    public Task AssignTrackAsync(AudioTrack track, string? profile)
    {
        var assignments = store.TrackAssignments;
        if (defect == NativeAudioDefect.LimitsTrackProfileReuse && profile is not null)
            assignments = RemoveProfileAssignments(assignments, profile);
        if (defect == NativeAudioDefect.ClearsEveryMatchingTrackAssignment && profile is null &&
            assignments.TryGetValue(track, out var previous))
            assignments = RemoveProfileAssignments(assignments, previous);
        store = store with { TrackAssignments = Assign(assignments, track, profile) };
        if (defect == NativeAudioDefect.RewritesMediaOnEqAssignment)
            store = store with { Media = store.Media.SetItem("Generated.flac", MediaDigest("incorrect replacement bytes")) };
        return Task.CompletedTask;
    }

    /// <summary>Simulates a fault affecting all track assignments that share the named profile.</summary>
    /// <remarks>2026-12-24: FR-PLAYBACKPROFILE-001#ac-eq-profiles and TEST-PLAYBACKPROFILE-001 discriminate shared-profile assignment failures.</remarks>
    private static ImmutableDictionary<AudioTrack, string> RemoveProfileAssignments(
        ImmutableDictionary<AudioTrack, string> assignments, string profile) =>
        assignments.RemoveRange(assignments.Where(entry => string.Equals(entry.Value, profile, StringComparison.Ordinal)).Select(entry => entry.Key));

    public Task AssignAlbumAsync(AudioTrack track, string? profile)
    {
        store = store with { AlbumAssignments = Assign(store.AlbumAssignments, (track.LibraryId, track.AlbumId), profile) };
        return Task.CompletedTask;
    }

    public Task<AudioProfile?> ReadProfileAsync(string profile) => Task.FromResult(store.Profiles.GetValueOrDefault(profile));
    public Task<AudioProfileReadback> ResolveProfileAsync(AudioTrack track, ImmutableArray<string> genres) => Task.FromResult(ResolveProfile(track, genres));

    public Task<AudioPresetReadback> ReadPresetsAsync() => Task.FromResult(store.Presets);

    public Task SetGenreMapAsync(string genre, string? profile)
    {
        store = store with { Genres = Assign(store.Genres, Normalize(genre), profile) };
        return Task.CompletedTask;
    }

    public Task SetGenreOrderAsync(ImmutableArray<string> genres, bool automatic)
    {
        var priorities = genres.Select(Normalize);
        if (defect != NativeAudioDefect.KeepsDuplicateGenrePriorities)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            priorities = priorities.Where(seen.Add);
        }
        store = store with { GenreOrder = [.. priorities], GenreAutomatic = automatic || defect == NativeAudioDefect.IgnoresGenreOff };
        if (defect == NativeAudioDefect.RewritesNativeGenreTags)
            store = store with { NativeTags = store.NativeTags.SetItem(Quiet, store.GenreOrder) };
        if (defect == NativeAudioDefect.RewritesEmbeddedGenreTags)
            store = store with { EmbeddedTags = store.EmbeddedTags.SetItem(Quiet, store.GenreOrder) };
        return Task.CompletedTask;
    }

    public Task<ImmutableArray<string>> ReadGenreOrderAsync() => Task.FromResult(store.GenreOrder);

    public Task<AudioGenreTags> ReadStoredGenresAsync(AudioTrack track) =>
        Task.FromResult(new AudioGenreTags(store.NativeTags[track], store.EmbeddedTags[track]));

    public Task SetAppEqualizerAsync(bool enabled)
    {
        store = store with { AppEqualizerEnabled = enabled };
        return Task.CompletedTask;
    }

    public Task<bool> ReadAppEqualizerAsync() => Task.FromResult(store.AppEqualizerEnabled);

    public Task<AudioRenderPlan> ResolveRenderAsync(AudioTrack outgoing, AudioTrack incoming, AudioSignal signal, double fade, double ceiling,
        AudioCallbackObserver observe)
    {
        observer = observe;
        try
        {
            var inputGain = ResolveGain(outgoing).EffectiveDb;
            var successorGain = ResolveGain(incoming).EffectiveDb;
            var profile = store.Profiles[ResolveProfile(outgoing, []).Key];
            var eq = store.AppEqualizerEnabled ? Linear(profile.Bands[5] + profile.Preamp) : 1;
            if (confirmedEndpoint is not null && defect == NativeAudioDefect.DropsGainDuringBypass) inputGain = 0;
            if (confirmedEndpoint is not null && defect == NativeAudioDefect.DropsEqualizerDuringBypass) eq = 1;
            var peak = signal.Outgoing.Zip(signal.Incoming, (left, right) =>
                Math.Abs(Mix(left, right, inputGain, successorGain, eq, 1 - fade, fade))).Max();
            var limit = peak > ceiling && defect != NativeAudioDefect.IgnoresHeadroom;
            var correction = limit ? 20 * Math.Log10(ceiling / peak) : defect == NativeAudioDefect.LimitsSafeSignal ? -3 : 0;
            return Task.FromResult(new AudioRenderPlan(inputGain, successorGain, inputGain + correction, successorGain + correction,
                eq, 1 - fade, fade, ceiling, limit));
        }
        finally { observer = null; }
    }

    public ImmutableArray<double> Render(AudioRenderPlan plan, AudioSignal signal, AudioCallbackObserver observe)
    {
        observer = observe;
        try
        {
            ExerciseCallbackDefect();
            var misuse = defect == NativeAudioDefect.RendersRequestedGain;
            var gainA = misuse ? plan.RequestedOutgoingDb : plan.AppliedOutgoingDb;
            var gainB = misuse ? plan.RequestedIncomingDb : plan.AppliedIncomingDb;
            return [.. signal.Outgoing.Zip(signal.Incoming, (left, right) =>
                Mix(left, right, gainA, gainB, plan.EqAmplitude, plan.FadeOutgoing, plan.FadeIncoming))];
        }
        finally { observer = null; }
    }

    /// <summary>Saves or clears the outgoing track offset in the test-owned policy store.</summary>
    /// <remarks>2026-12-24: FR-PLAYBACKPROFILE-001#ac-crossfade-offset and TEST-PLAYBACKPROFILE-001 simulate album-wide settings and destructive clearing.</remarks>
    /// <remarks>2026-12-29: Add independent strict-bound faults for TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    public Task<bool> SaveFadeOffsetAsync(AudioTrack track, TimeSpan duration, TimeSpan? offset)
    {
        if (offset is { } selected && (selected < TimeSpan.Zero || selected > duration))
            return Task.FromResult(false);
        if (offset == TimeSpan.Zero && defect == NativeAudioDefect.RejectsZeroFadeOffset ||
            offset == duration && defect == NativeAudioDefect.RejectsFullDurationFadeOffset)
            return Task.FromResult(false);

        var key = FadeOffsetKey(track);
        if (offset is { } value)
            store = store with { FadeOffsets = store.FadeOffsets.SetItem(key, value) };
        else if (defect == NativeAudioDefect.ClearsAllFadeOffsets)
            store = store with { FadeOffsets = store.FadeOffsets.Clear() };
        else if (defect != NativeAudioDefect.KeepsClearedFade)
            store = store with { FadeOffsets = store.FadeOffsets.Remove(key) };
        return Task.FromResult(true);
    }

    /// <summary>Preserves the track identity unless the explicit album-sharing fault is enabled.</summary>
    /// <remarks>2026-12-24: FR-PLAYBACKPROFILE-001#ac-crossfade-offset and TEST-PLAYBACKPROFILE-001 exercise exact outgoing-track scope.</remarks>
    private AudioTrack FadeOffsetKey(AudioTrack track) =>
        defect == NativeAudioDefect.SharesAlbumFadeOffset ? track with { TrackId = Guid.Empty } : track;

    /// <summary>Observes the outgoing-track offset and successor at the test-owned timing boundary.</summary>
    /// <remarks>2026-12-29: Model lost prepared offsets and ignored Auto Fade disablement for TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    /// <remarks>2026-12-30: Model the rejected duration-based deferral even when a playable successor exists.</remarks>
    public Task<AudioFadeReadback> ReadFadeAsync(AudioTrack track, AudioFadeClock clock)
    {
        var defaultOffset = TimeSpan.FromSeconds(4);
        var secondsFromEnd = defect == NativeAudioDefect.DropsPreparedFadeOffset
            ? defaultOffset : store.FadeOffsets.GetValueOrDefault(FadeOffsetKey(track), defaultOffset);
        var start = defect == NativeAudioDefect.FadeFromStart ? secondsFromEnd : clock.Duration - secondsFromEnd;
        var automatic = clock.Automatic || defect == NativeAudioDefect.IgnoresAutoFadeOff;
        var defersForDuration = defect == NativeAudioDefect.DefersForShorterSuccessor &&
            clock.SuccessorDuration is { } length && length < clock.Duration - clock.Position;
        var play = automatic && clock.Playing && clock.Successor.HasValue && clock.Position >= start &&
            (clock.Playable || defect == NativeAudioDefect.FadesWithoutPlayableSuccessor) && !defersForDuration;
        return Task.FromResult(play ? new AudioFadeReadback(start, clock.Successor) : new AudioFadeReadback(null, null));
    }

    public Task SelectOutputAsync(AudioEndpoint endpoint, bool supportsBypass)
    {
        var incorrectlyCarried = defect == NativeAudioDefect.CarriesOldBackendVerification &&
            confirmedEndpoint is { } previous && MatchesDeviceStream(previous, endpoint);
        store = store with { Endpoint = endpoint, BypassSupported = supportsBypass };
        confirmedEndpoint = incorrectlyCarried ? endpoint : null;
        failedEndpoint = null;
        return Task.CompletedTask;
    }

    public Task RequestBypassAsync(bool enabled)
    {
        store = store with { BypassRequested = enabled };
        if (!enabled)
        {
            confirmedEndpoint = null;
            failedEndpoint = null;
        }
        return Task.CompletedTask;
    }

    /// <summary>Applies a verification result to the current playback output only.</summary>
    /// <remarks>2026-12-24: FR-PLAYBACKPROFILE-001#ac-system-processing and TEST-PLAYBACKPROFILE-001 isolate accepting a stale failure.</remarks>
    public Task ConfirmBypassAsync(AudioEndpoint endpoint, bool verified = true)
    {
        if (!store.BypassRequested || !store.BypassSupported || store.Endpoint is not { } active)
            return Task.CompletedTask;
        var ignoresBackend = defect == NativeAudioDefect.AcceptsOtherBackendBypass && MatchesDeviceStream(endpoint, active);
        var acceptsStaleFailure = !verified && defect == NativeAudioDefect.AcceptsForeignFailedVerification;
        if (endpoint != active && defect != NativeAudioDefect.AcceptsForeignBypass && !ignoresBackend && !acceptsStaleFailure)
        {
            if (defect == NativeAudioDefect.DisablesEqualizerOnStaleProof)
                store = store with { AppEqualizerEnabled = false };
            return Task.CompletedTask;
        }

        if (!verified && defect == NativeAudioDefect.DropsVerificationFailure)
            return Task.CompletedTask;
        var accepted = verified || defect == NativeAudioDefect.AcceptsFailedVerification;
        confirmedEndpoint = accepted ? active : null;
        failedEndpoint = accepted ? null : active;
        if (accepted && defect == NativeAudioDefect.DisablesLevelingOnBypass)
            store = store with { Policy = store.Policy with { Enabled = false } };
        if (!accepted && defect == NativeAudioDefect.ChangesLevelingOnFailedProof)
            store = store with { Policy = store.Policy with { TargetLufs = -22 } };
        return Task.CompletedTask;
    }

    public Task<AudioProcessingReadback> ReadProcessingAsync()
    {
        var endpoint = store.Endpoint ?? throw new InvalidOperationException("Select the test output first.");
        var state = (store.BypassSupported, store.BypassRequested) switch
        {
            (false, _) => OutputProcessingState.Unavailable,
            (_, false) => OutputProcessingState.Disabled,
            _ when confirmedEndpoint == endpoint || defect == NativeAudioDefect.ClaimsUnverifiedBypass => OutputProcessingState.Active,
            _ => OutputProcessingState.Requested
        };
        return Task.FromResult(new AudioProcessingReadback(endpoint, store.BypassRequested, state, store.AppEqualizerEnabled,
            VerificationFailed: failedEndpoint == endpoint, AppLevelingEnabled: store.Policy.Enabled));
    }

    private static bool MatchesDeviceStream(AudioEndpoint first, AudioEndpoint second) =>
        first.Stream == second.Stream && string.Equals(first.Device, second.Device, StringComparison.Ordinal);

    private AudioGainReadback ResolveGain(AudioTrack track)
    {
        observer?.Record(AudioActivity.Repository);
        if (!store.Gains.TryGetValue(track, out var gain))
            return new(0, null);
        if (gain.GainTargetRevision != store.Policy.TargetRevision && defect != NativeAudioDefect.StaleStoredGain)
        {
            gain = gain with { GainOffsetDb = store.Policy.TargetLufs - gain.IntegratedLufs, GainTargetRevision = store.Policy.TargetRevision };
            store = store with { Gains = store.Gains.SetItem(track, gain) };
        }
        return new(store.Policy.Enabled ? gain.GainOffsetDb : 0, gain);
    }

    private AudioProfileReadback ResolveProfile(AudioTrack track, ImmutableArray<string> genres)
    {
        observer?.Record(AudioActivity.Profile);
        if (defect == NativeAudioDefect.GenreWinsOverTrack && ResolveGenre(genres) is { } prematureGenre)
            return prematureGenre;
        if (defect != NativeAudioDefect.TrackLosesToAlbum && store.TrackAssignments.TryGetValue(track, out var assigned))
            return new(assigned, AudioProfileSource.Track);
        if (defect == NativeAudioDefect.GenreWinsOverAlbum && ResolveGenre(genres) is { } genreBeforeAlbum)
            return genreBeforeAlbum;
        if (store.AlbumAssignments.TryGetValue((track.LibraryId, track.AlbumId), out var album))
            return new(album, AudioProfileSource.Album);
        return ResolveGenre(genres) ?? new("Flat", AudioProfileSource.PlayerDefault);
    }

    private AudioProfileReadback? ResolveGenre(ImmutableArray<string> genres)
    {
        if (!store.GenreAutomatic)
            return null;
        var matched = genres.Select(Normalize).ToHashSet(StringComparer.Ordinal);
        var choices = store.GenreOrder.Where(genre => matched.Contains(genre) && store.Genres.ContainsKey(genre)).Select(genre => store.Genres[genre]).ToArray();
        return choices.Length == 0 ? null :
            new(defect == NativeAudioDefect.StacksGenreProfiles ? string.Join('+', choices) : choices[0], AudioProfileSource.Genre);
    }

    private void ExerciseCallbackDefect()
    {
        switch (defect)
        {
            case NativeAudioDefect.ResolvesProfileInCallback:
                _ = ResolveProfile(Quiet, []);
                break;
            case NativeAudioDefect.ReadsRepositoryInCallback:
                _ = ResolveGain(Quiet);
                break;
            case NativeAudioDefect.ReadsFileInCallback:
                _ = ReadMediaDigests();
                break;
            case NativeAudioDefect.LooksUpProviderInCallback:
                observer!.Record(AudioActivity.MetadataProvider);
                providerLookups++;
                break;
            case NativeAudioDefect.LogsInCallback:
                observer!.Record(AudioActivity.Logger);
                logEntries++;
                break;
            case NativeAudioDefect.DispatchesInCallback:
                observer!.Record(AudioActivity.Dispatcher);
                dispatcherRequests++;
                break;
            case NativeAudioDefect.RewritesMedia:
                store = store with { Media = store.Media.SetItem("Original.flac", MediaDigest("modified during playback")) };
                break;
        }
    }

    private ImmutableDictionary<string, string> ReadMediaDigests()
    {
        observer?.Record(AudioActivity.MediaFile);
        return store.Media;
    }

    private static double Linear(double db) => Math.Pow(10, db / 20);

    private static double Mix(double outgoing, double incoming, double gainA, double gainB, double eq, double fadeA, double fadeB) =>
        (outgoing * Linear(gainA) * fadeA + incoming * Linear(gainB) * fadeB) * eq;

    private static ImmutableDictionary<TKey, string> Assign<TKey>(ImmutableDictionary<TKey, string> items, TKey key, string? value) where TKey : notnull =>
        value is null ? items.Remove(key) : items.SetItem(key, value);

    private static string Normalize(string genre) => genre.Trim().ToUpperInvariant();

    private sealed record AudioPolicyStore(AudioGainPolicy Policy, ImmutableDictionary<AudioTrack, AudioStoredGain> Gains, AudioPresetReadback Presets,
        ImmutableDictionary<string, AudioProfile> Profiles, ImmutableDictionary<AudioTrack, string> TrackAssignments,
        ImmutableDictionary<(Guid Library, Guid Album), string> AlbumAssignments, ImmutableDictionary<string, string> Genres,
        ImmutableArray<string> GenreOrder, bool GenreAutomatic, ImmutableDictionary<AudioTrack, TimeSpan> FadeOffsets,
        AudioEndpoint? Endpoint, bool BypassSupported, bool BypassRequested, ImmutableDictionary<string, string> Media,
        ImmutableDictionary<AudioTrack, ImmutableArray<string>> NativeTags, ImmutableDictionary<AudioTrack, ImmutableArray<string>> EmbeddedTags,
        bool AppEqualizerEnabled)
    {
        /// <summary>Seeds the test owner with its own independently pinned production preset response.</summary>
        /// <remarks>2026-12-26: FR-PLAYBACKPROFILE-001#ac-eq-profiles and TEST-PLAYBACKPROFILE-001 keep the preset seed independent of the assertions.</remarks>
        internal static AudioPolicyStore Seed(NativeAudioDefect defect)
        {
            // Observation 12, pinned at 12b6a8c9bf030e364d28acd155b5b2f04453d705.
            var presets = new AudioPresetReadback([31.25, 62.5, 125, 250, 500, 1000, 2000, 4000, 8000, 16000],
            [
                new("Flat", [0, 0, 0, 0, 0, 0, 0, 0, 0, 0], 0),
                new("Classical", [0, 0, 0, 0, 0, 0, 0, -1.5, -3.5, -5], 0),
                new("Dance", [5, 5, 4, 2, 0.5, 0, -2, -3, -3.5, 0], 0),
                new("Pop", [-1, -0.5, 1.5, 3, 4, 3, 1, -0.5, -1, -1], 0),
                new("Reggae", [0, 0, 0, 0, -2, 0, 2, 3, 2, 0], 0),
                new("Rock", [4, 4, 3, -1, -3.5, -1.5, 0.5, 3, 5, 5.5], 0),
                new("Ska", [-1, -1, -2, -2, -0.5, 2, 2.5, 3.5, 4.5, 5], 0),
                new("Soft Rock", [2, 2, 2, 1.5, 0.5, -2, -2.5, -2.5, -1, 4.5], 0),
                new("Techno", [4, 4, 3, 1, -2, -2.5, -1, 1.5, 4.5, 4.5], 0)
            ]);
            if (defect == NativeAudioDefect.WrongPresetCenter)
                presets = presets with { Frequencies = presets.Frequencies.SetItem(0, 32) };
            if (defect == NativeAudioDefect.WrongPresetBand)
            {
                var rock = presets.Profiles[5];
                presets = presets with { Profiles = presets.Profiles.SetItem(5, rock with { Bands = rock.Bands.SetItem(9, 5) }) };
            }
            return new(new(false, -20, 40), ImmutableDictionary<AudioTrack, AudioStoredGain>.Empty, presets,
                presets.Profiles.ToImmutableDictionary(profile => profile.Key, StringComparer.Ordinal),
                ImmutableDictionary<AudioTrack, string>.Empty, ImmutableDictionary<(Guid, Guid), string>.Empty,
                ImmutableDictionary.Create<string, string>(StringComparer.Ordinal), [], true, ImmutableDictionary<AudioTrack, TimeSpan>.Empty,
                null, false, false, ImmutableDictionary.Create<string, string>(StringComparer.Ordinal)
                    .Add("Original.flac", MediaDigest("native source bytes")).Add("Generated.flac", MediaDigest("generated media bytes")),
                ImmutableDictionary<AudioTrack, ImmutableArray<string>>.Empty.Add(Quiet, [" Rock", "TeChNo "]),
                ImmutableDictionary<AudioTrack, ImmutableArray<string>>.Empty.Add(Quiet, ["TECHNO ; Rock", "Unchanged embedded"]),
                true);
        }
    }
}
