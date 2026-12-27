using static BeetsMan.Testing.NativeReplicaMappingAssertions;

namespace BeetsMan.Testing;

/// <summary>Defines the Task 5-owned playback mapper projection before the full release comparison.</summary>
/// <remarks>2026-12-27: TEST-RECORDS-002#ac-task5-playback-mapper-parity and TR-RECORDS-ARCH-001#ac-litedb-c4-entities.</remarks>
internal static class Task5PlaybackMapperAssertions
{
    /// <summary>Returns the five documented desktop entities at the Task 5 boundary.</summary>
    internal static CollectionShape[] Expected() =>
    [
        new("desktopProfile", "Desktop", "playback_profiles", "ProfileId (Guid)",
            ["Revision", "Name", "Gains", "PreampDb", "Kind"], []),
        new("desktopPlaybackPolicy", "Desktop", "playback_policy", "singleton local",
            ["LoudnessEnabled", "TargetLufs", "TargetRevision", "GenreEqEnabled", "GenreRevision", "OrderedGenreMappings"],
            ["desktopProfile"]),
        new("desktopTrackOptions", "Desktop", "track_playback_options", "(LibraryId, StableTrackId)",
            ["LibraryId", "StableTrackId", "Revision", "IntegratedLufs", "GainOffsetDb", "GainTargetRevision",
                "CrossfadeOffsetTicks", "EqProfileId"], ["desktopPlaybackPolicy", "desktopNativeKey", "desktopProfile"]),
        new("desktopAlbumOptions", "Desktop", "album_playback_options", "(LibraryId, StableAlbumId)",
            ["LibraryId", "StableAlbumId", "Revision", "EqProfileId"], ["desktopNativeKey", "desktopProfile"]),
        new("desktopRecordingRelation", "Desktop", "recording_versions", "(LibraryId, SubjectTrackId)",
            ["LibraryId", "SubjectTrackId", "Revision", "PreferredTrackId", "Relations"], ["desktopNativeKey"])
    ];

    /// <summary>Compares the observed Task 5 mapper projection against its approved shape.</summary>
    internal static void Verify(CollectionShape[] observed) => MatchesReplicaMapper(observed, Expected());
}
