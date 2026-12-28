using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Application.Playback;

/// <summary>Identifies an exact native track, its explicit album context, and its catalog genre tags.</summary>
/// <remarks>2026-12-27: Preserve native identity and the caller's album context for FR-PLAYBACKPROFILE-001#ac-eq-profiles and FR-TRACKVERSION-001#ac-album-precedence.</remarks>
public sealed record NativePlaybackPolicyInput(Guid LibraryId, Guid StableTrackId, Guid? StableAlbumId, ImmutableArray<string> Genres);

/// <summary>Identifies a loaded native recording eligible for leveling and carries its measurement when known.</summary>
/// <remarks>2026-12-28: Let the prepared mixer update in place for FR-PLAYBACKPROFILE-001#ac-loudness.</remarks>
public sealed record NativePlaybackLevelingSource(double? IntegratedLufs);

/// <summary>Contains only immutable data for the backend to prepare before rendering.</summary>
/// <remarks>2026-12-27: Keep policy selection and database reads off the callback for TR-PLAYBACKPROFILE-ARCH-001#ac-contract.</remarks>
public sealed record ResolvedNativePlaybackPolicy(double RequestedGainDb, TimeSpan? OutgoingCrossfadeOffset,
    NativePlaybackProfile? Equalizer, PlaybackProfileSource EqualizerSource, double? SourceTruePeakDb = null)
{
    /// <summary>Gets the target when leveling has a measured or retained input for this recording.</summary>
    /// <remarks>2026-12-27: Disclose an evaluated target under FR-PLAYBACKPROFILE-001#ac-loudness.</remarks>
    public double? LoudnessTargetLufs { get; init; }

    /// <summary>Gets the native recording measurement input, even when leveling was disabled at preparation.</summary>
    /// <remarks>2026-12-28: Preserve the exact prepared recording for live changes under FR-PLAYBACKPROFILE-001#ac-loudness.</remarks>
    public NativePlaybackLevelingSource? LevelingSource { get; init; }

    /// <summary>Leaves the existing playback mixer controls effective.</summary>
    public static ResolvedNativePlaybackPolicy Default { get; } = new(0, null, null, PlaybackProfileSource.PlayerDefault);
}

/// <summary>Resolves track playback settings on the control path, before preparing a deck.</summary>
/// <remarks>2026-12-27: Select one profile and the current target revision for FR-PLAYBACKPROFILE-001#ac-eq-profiles, ac-genre-eq and ac-loudness.</remarks>
public sealed class NativePlaybackPolicyResolver(INativePlaybackPolicyStore store, IPlaybackLoudnessAnalyzer? analysis = null)
{
    /// <summary>Computes bounded inputs for an exact native track or returns the repository failure to the control path.</summary>
    public async Task<Outcome<ResolvedNativePlaybackPolicy>> ResolveAsync(NativePlaybackPolicyInput track, CancellationToken token, string? mediaPath = null)
    {
        var policy = await store.ReadPolicyAsync(token).ConfigureAwait(false);
        if (policy is not Outcome<NativePlaybackPolicy>.Success { Value: var settings })
            return ForwardFailure(policy);

        var trackRead = await store.ReadTrackAsync(track.LibraryId, track.StableTrackId, token).ConfigureAwait(false);
        if (trackRead is not Outcome<NativeTrackPlaybackOptions>.Success { Value: var options })
            return ForwardFailure(trackRead);

        var measured = settings.LoudnessEnabled && analysis is not null && mediaPath is not null
            ? await analysis.MeasureAsync(mediaPath, token).ConfigureAwait(false) : null;
        var gain = 0d;
        double? targetLufs = null;
        // 2026-12-27: Resolve a stale target on the control path for FR-PLAYBACKPROFILE-001#ac-loudness.
        if (settings.LoudnessEnabled && (measured?.IntegratedLufs ?? options.IntegratedLufs) is { } integrated)
        {
            targetLufs = settings.TargetLufs;
            gain = options.IntegratedLufs == integrated && options.GainTargetRevision == settings.TargetRevision && options.GainOffsetDb is { } stored
                ? stored : settings.TargetLufs - integrated;
            if (!double.IsFinite(gain))
                return new Outcome<ResolvedNativePlaybackPolicy>.DependencyFailure("playback-gain-invalid", false);

            if (options.IntegratedLufs != integrated || options.GainTargetRevision != settings.TargetRevision || options.GainOffsetDb is null)
            {
                var refreshed = await store.SaveTrackAsync(options with { IntegratedLufs = integrated, GainOffsetDb = gain, GainTargetRevision = settings.TargetRevision }, token)
                    .ConfigureAwait(false);
                if (refreshed is not Outcome<NativeTrackPlaybackOptions>.Success)
                    return ForwardFailure(refreshed);
            }
        }

        var offset = options.CrossfadeOffsetTicks is { } ticks ? TimeSpan.FromTicks(ticks) : (TimeSpan?)null;
        Guid? albumProfile = null;
        if (options.EqProfileId is null && track.StableAlbumId is { } album)
        {
            var albumRead = await store.ReadAlbumAsync(track.LibraryId, album, token).ConfigureAwait(false);
            if (albumRead is not Outcome<NativeAlbumPlaybackOptions>.Success { Value: var albumOptions })
                return ForwardFailure(albumRead);
            albumProfile = albumOptions.EqProfileId;
        }
        var (assigned, source) = options.EqProfileId is { } explicitProfile
            ? ((Guid?)explicitProfile, PlaybackProfileSource.Track) : settings.SelectInheritedEqualizer(albumProfile, track.Genres);

        var resolved = new ResolvedNativePlaybackPolicy(gain, offset, null, PlaybackProfileSource.PlayerDefault, measured?.TruePeakDb)
        {
            LoudnessTargetLufs = targetLufs,
            LevelingSource = new(measured?.IntegratedLufs ?? options.IntegratedLufs)
        };
        if (assigned is null)
            return new Outcome<ResolvedNativePlaybackPolicy>.Success(resolved);

        var profile = await store.ReadProfileAsync(assigned.Value, token).ConfigureAwait(false);
        return profile switch
        {
            Outcome<NativePlaybackProfile?>.Success { Value: { } equalizer } =>
                new Outcome<ResolvedNativePlaybackPolicy>.Success(resolved with { Equalizer = equalizer, EqualizerSource = source }),
            Outcome<NativePlaybackProfile?>.Success => new Outcome<ResolvedNativePlaybackPolicy>.DependencyFailure("playback-profile-not-found", false),
            _ => ForwardFailure(profile)
        };
    }

    /// <summary>Preserves the original dependency, cancellation, or conflict result at the playback boundary.</summary>
    private static Outcome<ResolvedNativePlaybackPolicy> ForwardFailure<T>(Outcome<T> result) => result switch
    {
        Outcome<T>.Cancelled => new Outcome<ResolvedNativePlaybackPolicy>.Cancelled(),
        Outcome<T>.Conflict conflict => new Outcome<ResolvedNativePlaybackPolicy>.Conflict(conflict.Code, conflict.ActualRevision),
        Outcome<T>.Invalid invalid => new Outcome<ResolvedNativePlaybackPolicy>.Invalid(invalid.Issues),
        Outcome<T>.DependencyFailure failure => new Outcome<ResolvedNativePlaybackPolicy>.DependencyFailure(failure.Code, failure.Retryable),
        _ => throw new InvalidOperationException("Unexpected playback policy result.")
    };
}
