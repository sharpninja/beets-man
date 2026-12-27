using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Application.Playback;

/// <summary>Stores the ordered mapping of one normalized native genre to a saved playback profile.</summary>
/// <remarks>2026-12-27: Preserve listener priority for FR-PLAYBACKPROFILE-001#ac-genre-eq.</remarks>
public sealed record PlaybackGenreMapping(string Genre, Guid ProfileId);

/// <summary>Contains the desktop-local settings and separate target and genre revisions.</summary>
/// <remarks>2026-12-27: Keep leveling and genre enablement separate from retained settings for FR-PLAYBACKPROFILE-001#ac-loudness and ac-genre-eq.</remarks>
public sealed record NativePlaybackPolicy(bool LoudnessEnabled, double TargetLufs, long TargetRevision,
    bool GenreEqEnabled, long GenreRevision, ImmutableArray<PlaybackGenreMapping> OrderedGenreMappings)
{
    /// <summary>Retains neutral playback on catalogs that have no playback-policy document.</summary>
    public static NativePlaybackPolicy Default { get; } = new(false, -20, 0, false, 0, []);

    /// <summary>Uses the same key for matching stored tags and user selections.</summary>
    public static string NormalizeGenre(string value) => value.Trim().ToUpperInvariant();

    /// <summary>Returns the saved EQ fallback for the caller's album context and track genres.</summary>
    /// <remarks>2026-12-27: Share playback and Track Details inheritance for FR-PLAYBACKPROFILE-001#ac-eq-profiles and ac-genre-eq.</remarks>
    public (Guid? ProfileId, PlaybackProfileSource Source) SelectInheritedEqualizer(Guid? albumProfile, ImmutableArray<string> genres)
    {
        if (albumProfile is { } album)
            return (album, PlaybackProfileSource.Album);
        if (GenreEqEnabled && !genres.IsDefaultOrEmpty)
        {
            var tags = genres.Select(NormalizeGenre).ToHashSet(StringComparer.Ordinal);
            if (OrderedGenreMappings.FirstOrDefault(mapping => tags.Contains(mapping.Genre)) is { } match)
                return (match.ProfileId, PlaybackProfileSource.Genre);
        }
        return (null, PlaybackProfileSource.PlayerDefault);
    }
}

/// <summary>Names the origin of the single effective EQ curve used for playback.</summary>
/// <remarks>2026-12-27: Explain assignment precedence for FR-PLAYBACKPROFILE-001#ac-eq-profiles and ac-genre-eq.</remarks>
public enum PlaybackProfileSource { PlayerDefault, Genre, Album, Track }

/// <summary>Stores each ordered EQ band with the frequency the native mixer expects.</summary>
/// <remarks>2026-12-27: Preserve the ten-band curve and its identity for FR-PLAYBACKPROFILE-001#ac-eq-profiles.</remarks>
public sealed record PlaybackProfileBand(double Frequency, double GainDb);

/// <summary>Distinguishes the pinned built-in presets from listener-created curves.</summary>
/// <remarks>2026-12-27: Keep built-ins identifiable for FR-PLAYBACKPROFILE-001#ac-eq-profiles and ac-genre-eq.</remarks>
public enum PlaybackProfileKind { BuiltIn, Custom }

/// <summary>A reusable, versioned local EQ profile.</summary>
/// <remarks>2026-12-27: Store exact band order and one preamp value for FR-PLAYBACKPROFILE-001#ac-eq-profiles.</remarks>
public sealed record NativePlaybackProfile(Guid ProfileId, long Revision, string Name, ImmutableArray<PlaybackProfileBand> Gains,
    double PreampDb, PlaybackProfileKind Kind);

/// <summary>Preferences attached to one exact native track in its owning library.</summary>
/// <remarks>2026-12-27: Key the persisted gain, outgoing offset, and EQ assignment by library and stable track for FR-PLAYBACKPROFILE-001#ac-loudness, ac-crossfade-offset and ac-eq-profiles.</remarks>
public sealed record NativeTrackPlaybackOptions(Guid LibraryId, Guid StableTrackId, long Revision, double? IntegratedLufs = null,
    double? GainOffsetDb = null, long? GainTargetRevision = null, long? CrossfadeOffsetTicks = null, Guid? EqProfileId = null);

/// <summary>The EQ assignment shared by members of one exact album in its owning library.</summary>
/// <remarks>2026-12-27: Keep album inheritance separate from per-track choices for FR-PLAYBACKPROFILE-001#ac-eq-profiles.</remarks>
public sealed record NativeAlbumPlaybackOptions(Guid LibraryId, Guid StableAlbumId, long Revision, Guid? EqProfileId = null);

/// <summary>Reads and commits local playback preferences off the audio callback.</summary>
/// <remarks>2026-12-27: Define revisioned persistence for TR-PLAYBACKPROFILE-ARCH-001#ac-contract and FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
public interface INativePlaybackPolicyStore
{
    /// <summary>Reads the global policy or its neutral defaults.</summary>
    Task<Outcome<NativePlaybackPolicy>> ReadPolicyAsync(CancellationToken token);

    /// <summary>Accepts changes only against both original policy revisions.</summary>
    Task<Outcome<NativePlaybackPolicy>> SavePolicyAsync(NativePlaybackPolicy original, NativePlaybackPolicy proposed, CancellationToken token);

    /// <summary>Lists all retained built-in and custom curves.</summary>
    Task<Outcome<ImmutableArray<NativePlaybackProfile>>> ListProfilesAsync(CancellationToken token);

    /// <summary>Reads a saved curve by stable profile identity.</summary>
    Task<Outcome<NativePlaybackProfile?>> ReadProfileAsync(Guid profileId, CancellationToken token);

    /// <summary>Creates or updates a curve against the proposed profile's original revision.</summary>
    Task<Outcome<NativePlaybackProfile>> SaveProfileAsync(NativePlaybackProfile proposed, CancellationToken token);

    /// <summary>Reads the options for one track in the specified library.</summary>
    Task<Outcome<NativeTrackPlaybackOptions>> ReadTrackAsync(Guid libraryId, Guid stableTrackId, CancellationToken token);

    /// <summary>Saves a complete track option draft against its original revision.</summary>
    Task<Outcome<NativeTrackPlaybackOptions>> SaveTrackAsync(NativeTrackPlaybackOptions proposed, CancellationToken token);

    /// <summary>Reads the EQ assignment for one album in the specified library.</summary>
    Task<Outcome<NativeAlbumPlaybackOptions>> ReadAlbumAsync(Guid libraryId, Guid stableAlbumId, CancellationToken token);

    /// <summary>Saves an album option draft against its original revision.</summary>
    Task<Outcome<NativeAlbumPlaybackOptions>> SaveAlbumAsync(NativeAlbumPlaybackOptions proposed, CancellationToken token,
        NativeEntityKey? expectedAlbum = null);
}
