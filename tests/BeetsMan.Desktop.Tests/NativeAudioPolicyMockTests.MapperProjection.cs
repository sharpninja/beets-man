using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.NativeReplicaMappingAssertions;

namespace BeetsMan.Testing;

public sealed partial class NativeAudioPolicyMockTests
{
    private const string MockMaps = """
        desktopProfile|playback_profiles|ProfileId (Guid)|Kind PreampDb Gains Name Revision|
        desktopPlaybackPolicy|playback_policy|singleton local|OrderedGenreMappings GenreRevision GenreEqEnabled TargetRevision TargetLufs LoudnessEnabled|desktopProfile
        desktopTrackOptions|track_playback_options|(LibraryId, StableTrackId)|EqProfileId CrossfadeOffsetTicks GainTargetRevision GainOffsetDb IntegratedLufs Revision StableTrackId LibraryId|desktopProfile desktopNativeKey desktopPlaybackPolicy
        desktopAlbumOptions|album_playback_options|(LibraryId, StableAlbumId)|EqProfileId Revision StableAlbumId LibraryId|desktopProfile desktopNativeKey
        desktopRecordingRelation|recording_versions|(LibraryId, SubjectTrackId)|Relations PreferredTrackId Revision SubjectTrackId LibraryId|desktopNativeKey
        """;

    /// <summary>Proves that the same mapper comparison rejects missing, extra, and independently wrong observations.</summary>
    /// <remarks>2026-12-27: Mock gate for TEST-RECORDS-002#ac-task5-playback-mapper-parity.</remarks>
    [Fact]
    public void Task5PlaybackMapperProjectionRejectsInventoryAndShapeDrift()
    {
        var observed = MockMaps.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split('|')).Select(row => new CollectionShape(row[0], "Desktop", row[1], row[2],
                row[3].Split(' ', StringSplitOptions.RemoveEmptyEntries), row[4].Split(' ', StringSplitOptions.RemoveEmptyEntries)))
            .ToArray();

        Task5PlaybackMapperAssertions.Verify(observed);
        Assert.ThrowsAny<XunitException>(() => Task5PlaybackMapperAssertions.Verify(observed[..^1]));
        Assert.ThrowsAny<XunitException>(() => Task5PlaybackMapperAssertions.Verify(
            [.. observed, observed[0] with { Symbol = "unexpectedPlayback" }]));
        Assert.ThrowsAny<XunitException>(() => Task5PlaybackMapperAssertions.Verify(
            [observed[0], observed[1], observed[2] with { Key = "(StableTrackId, LibraryId)" }, observed[3], observed[4]]));
        Assert.ThrowsAny<XunitException>(() => Task5PlaybackMapperAssertions.Verify(
            [observed[0], observed[1], observed[2] with { Fields = [.. observed[2].Fields.Where(key => key != "GainTargetRevision")] },
                observed[3], observed[4]]));
        Assert.ThrowsAny<XunitException>(() => Task5PlaybackMapperAssertions.Verify(
            [observed[0], observed[1], observed[2], observed[3] with { References = ["desktopProfile"] }, observed[4]]));
    }
}
