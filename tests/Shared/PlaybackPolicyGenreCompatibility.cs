using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using LiteDB;
using Xunit;

namespace BeetsMan.Testing;

/// <summary>Provides the same stored genre mapping cases and assertions for mock and real policy readers.</summary>
/// <remarks>2026-12-27: TEST-RECORDS-002#ac-task5-playback-mapper-parity and FR-PLAYBACKPROFILE-001#ac-genre-eq.</remarks>
internal static class PlaybackPolicyGenreCompatibility
{
    /// <summary>Builds the exact persisted policy for a legacy, cleared, or damaged mapping field.</summary>
    internal static BsonDocument CreateRow(string genreField)
    {
        var row = new BsonDocument
        {
            ["_id"] = "local",
            ["LoudnessEnabled"] = true,
            ["TargetLufs"] = -18d,
            ["TargetRevision"] = 4L,
            ["GenreEqEnabled"] = true,
            ["GenreRevision"] = 7L
        };
        switch (genreField)
        {
            case "missing": break;
            case "empty": row["OrderedGenreMappings"] = new BsonArray(); break;
            case "null": row["OrderedGenreMappings"] = BsonValue.Null; break;
            case "malformed": row["OrderedGenreMappings"] = "invalid"; break;
            default: throw new ArgumentOutOfRangeException(nameof(genreField));
        }
        return row;
    }

    /// <summary>Checks the fallback and preserves unrelated settings while refusing damaged data.</summary>
    internal static void Verify(bool valid, Outcome<NativePlaybackPolicy> result)
    {
        if (!valid)
        {
            var failure = Assert.IsType<Outcome<NativePlaybackPolicy>.DependencyFailure>(result);
            Assert.Equal("playback-options-invalid", failure.Code);
            return;
        }
        var policy = Assert.IsType<Outcome<NativePlaybackPolicy>.Success>(result).Value;
        Assert.True(policy.LoudnessEnabled);
        Assert.Equal(-18d, policy.TargetLufs);
        Assert.Equal(4, policy.TargetRevision);
        Assert.True(policy.GenreEqEnabled);
        Assert.Equal(7, policy.GenreRevision);
        Assert.False(policy.OrderedGenreMappings.IsDefault);
        Assert.Empty(policy.OrderedGenreMappings);
    }
}
