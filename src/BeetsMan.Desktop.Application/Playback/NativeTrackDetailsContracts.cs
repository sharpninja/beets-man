using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.MetadataProviders;

namespace BeetsMan.Desktop.Application.Playback;

/// <summary>Captures a visible native Item and its verified, optionally available local file.</summary>
/// <remarks>2026-12-27: Preserve the exact recording identity in FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
public sealed record NativeTrackDetailsFile(NativeEntityKey Identity, string Title, string? LocalPath, NativeTrackDetailsAlbum? Album = null,
    ImmutableDictionary<string, string>? ExtendedCatalogTags = null);

/// <summary>Names extended track tags that can be read from both native metadata and embedded media.</summary>
/// <remarks>2026-12-27: Expose the supported extended fields without granting native writes under FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
public static class TrackDetailsExtendedTags
{
    /// <summary>Returns the ordered extended tag keys and screen labels.</summary>
    public static ImmutableArray<(string Key, string Label)> Fields { get; } =
    [
        ("title_sort", "Title sort"), ("artist_sort", "Artist sort"), ("albumartist_sort", "Album artist sort"),
        ("composer", "Composer"), ("comments", "Comments"), ("lyrics", "Lyrics"),
        ("mb_albumid", "MusicBrainz release ID"), ("mb_trackid", "MusicBrainz track ID"),
        ("tracktotal", "Track total"), ("disctotal", "Disc total")
    ];
}

/// <summary>Identifies the exact native album attached to the selected Item.</summary>
/// <remarks>2026-12-27: Scope album profile edits for FR-PLAYBACKPROFILE-001#ac-eq-profiles.</remarks>
public sealed record NativeTrackDetailsAlbum(NativeEntityKey Identity, string Name);

/// <summary>Changes the explicit profile assigned to the verified album of an open recording.</summary>
/// <remarks>2026-12-27: Keep the album write independent of the track's own assignment under FR-PLAYBACKPROFILE-001#ac-eq-profiles.</remarks>
public sealed record SaveTrackDetailsAlbumProfile(NativeEntityKey Track, NativeEntityKey Album, NativeAlbumPlaybackOptions Options)
    : ICommand<NativeAlbumPlaybackOptions>;

/// <summary>Contains a read-only projection of tags and format from the selected file.</summary>
/// <remarks>2026-12-27: Keep the embedded and catalog tag owners distinct for FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
public sealed record NativeTrackDetailsMedia(ImmutableDictionary<string, string> Tags, string Format, TimeSpan? Duration);

/// <summary>Reads only the exact native Item in the current verified catalog.</summary>
/// <remarks>2026-12-27: Fence cross-catalog Track Details for TR-PLAYBACKPROFILE-ARCH-001#ac-contract.</remarks>
public interface INativeTrackDetailsSource
{
    /// <summary>Returns the current mapped Item and its verified local media path.</summary>
    Task<Outcome<NativeTrackDetailsFile>> ReadDetailsFileAsync(Guid trackId, RequestContext context, CancellationToken token);
}

/// <summary>Inspects tags and audio format without writing the media.</summary>
/// <remarks>2026-12-27: Expose audio format as read-only for FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
public interface INativeTrackDetailsMediaReader
{
    /// <summary>Reads the verified path through the application media reader.</summary>
    Task<Outcome<NativeTrackDetailsMedia>> ReadDetailsMediaAsync(string path, CancellationToken token);
}

/// <summary>Requests the same exact-track dialog data from Library or Now Playing.</summary>
/// <remarks>2026-12-27: Use an explicit native track ID for FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
public sealed record GetNativeTrackDetails(Guid TrackId, Guid? LocalCatalogId = null) : IQuery<NativeTrackDetailsSnapshot>;

/// <summary>Submits reviewed native tags and local option edits as independent storage outcomes.</summary>
/// <remarks>2026-12-27: Preserve successful partial saves and rejected drafts for FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
public sealed record SaveNativeTrackDetails(NativeEntityKey Identity, long ExpectedTagRevision,
    ImmutableDictionary<string, string?>? TagChanges, NativeTrackPlaybackOptions? Options)
    : ICommand<NativeTrackDetailsSaveResult>;

/// <summary>Saves a reusable custom equalizer independently of all track and album assignments.</summary>
/// <remarks>2026-12-27: Author named curves from the verified Track Details owner for FR-PLAYBACKPROFILE-001#ac-eq-profiles.</remarks>
public sealed record SaveTrackDetailsProfile(NativeEntityKey Track, NativePlaybackProfile Profile) : ICommand<NativePlaybackProfile>;

/// <summary>Requests lookup suggestions for the same verified native Item without modifying its tags.</summary>
/// <remarks>2026-12-27: Use the configured provider for Track Details under FR-MEDIAWORKFLOW-001#ac-explicit-provider.</remarks>
public sealed record LookupNativeTrackDetailsMetadata(NativeEntityKey Identity, string? OneTimeProviderId = null) : IQuery<MetadataLookupResult>;

/// <summary>Displays one confirmed related file within the same native catalog.</summary>
/// <remarks>2026-12-27: Identify alternate recordings by their exact native Item for FR-TRACKVERSION-001#ac-confirmed-versions.</remarks>
public sealed record TrackDetailsVersionInfo(Guid StableTrackId, string Title, long? NativeKey, RecordingClassification Classification, bool Preferred);

/// <summary>Contains the opened tag, audio, and app option inputs for one exact recording.</summary>
/// <remarks>2026-12-27: Keep native and app revisions separate for TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
/// <remarks>2026-12-27: Read the saved fallback for FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
public sealed record NativeTrackDetailsSnapshot(NativeTrackDetailsFile File, TrackTagSnapshot CatalogTags, NativeTrackDetailsMedia? Embedded,
    NativeTrackPlaybackOptions Options, StoredRecordingVersions Versions, ImmutableArray<NativePlaybackProfile> Profiles, string? MetadataSource,
    ImmutableArray<TrackDetailsVersionInfo> VersionRows, NativeAlbumPlaybackOptions? AlbumOptions = null, NativePlaybackPolicy? PlaybackPolicy = null);

/// <summary>Distinguishes an absent draft, accepted write, stale edit, and actionable failure.</summary>
/// <remarks>2026-12-27: Display each owner's outcome for FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
public enum TrackDetailsSaveDisposition { Unchanged, Pending, Saved, Stale, Failed }

/// <summary>Reports the exact outcome and diagnostic of one owner's part of a Track Details edit.</summary>
/// <remarks>2026-12-27: Preserve native and app result identities for TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
public sealed record TrackDetailsSaveStage(TrackDetailsSaveDisposition Disposition, string? Code = null, LibraryJobReceipt? PendingJob = null);

/// <summary>Contains the distinct native catalog and app playback option results.</summary>
/// <remarks>2026-12-27: Preserve partial save semantics for FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
public sealed record NativeTrackDetailsSaveResult(TrackDetailsSaveStage NativeTags, TrackDetailsSaveStage PlaybackOptions);
