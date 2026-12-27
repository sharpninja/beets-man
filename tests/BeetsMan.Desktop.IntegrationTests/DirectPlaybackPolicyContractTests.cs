using BeetsMan.Desktop.Application.Playback;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Checks the policy handed to the output for a selected recording in a Direct catalog.</summary>
/// <remarks>2026-12-27: Exercise the control path before binding FR-PLAYBACKPROFILE-001#ac-eq-profiles,
/// ac-loudness, ac-crossfade-offset and TEST-PLAYBACKPROFILE-001#ac-mock-then-bind to the admitted media route.</remarks>
public sealed class DirectPlaybackPolicyContractTests
{
    /// <summary>Checks track override and explicit album fallback on the same verified recording.</summary>
    [Fact]
    public void DirectPlaybackPolicyPreservesRecordingAndAlbumWithScriptedOutput()
    {
        var expected = new Expected("replica/single.flac", Guid.NewGuid(), Guid.NewGuid(), 6, TimeSpan.FromSeconds(2));
        Verify(expected, Scripted(expected, null));
    }

    /// <summary>Proves each observation rejects a distinct incorrect native policy handoff.</summary>
    [Theory]
    [InlineData("private-file", "Verified media")]
    [InlineData("logical-track-override", "Selected recording EQ")]
    [InlineData("drop-occurrence-album", "Occurrence album EQ")]
    [InlineData("ignore-gain", "Current-target gain")]
    [InlineData("ignore-offset", "Selected recording crossfade")]
    public void DirectPlaybackPolicyRejectsWrongScriptedOutput(string fault, string diagnostic)
    {
        var expected = new Expected("replica/single.flac", Guid.NewGuid(), Guid.NewGuid(), 6, TimeSpan.FromSeconds(2));
        var exception = Assert.ThrowsAny<XunitException>(() => Verify(expected, Scripted(expected, fault)));
        Assert.Contains(diagnostic, exception.Message, StringComparison.Ordinal);
    }

    /// <summary>Checks profile precedence, file identity, gain and crossfade at the same observable boundary.</summary>
    internal static void Verify(Expected expected, Observation actual)
    {
        Assert.True(actual.InitialFile == expected.File && actual.AfterClearingTrackEqFile == expected.File,
            "Verified media must remain the selected replica file across policy changes.");
        Assert.True(actual.InitialSource == PlaybackProfileSource.Track && actual.InitialProfile == expected.TrackEq,
            "Selected recording EQ must win over the logical queue track and the album.");
        Assert.True(actual.AfterClearingTrackEqSource == PlaybackProfileSource.Album && actual.AfterClearingTrackEqProfile == expected.AlbumEq,
            "Occurrence album EQ must apply after clearing the selected recording's track EQ.");
        Assert.True(actual.InitialGain == expected.Gain && actual.AfterClearingTrackEqGain == expected.Gain,
            "Current-target gain must follow the selected recording for both profile sources.");
        Assert.True(actual.InitialCrossfade == expected.Crossfade && actual.AfterClearingTrackEqCrossfade == expected.Crossfade,
            "Selected recording crossfade must follow the selected recording for both profile sources.");
    }

    /// <summary>Supplies deterministic output observations independently of the production policy resolver.</summary>
    private static Observation Scripted(Expected expected, string? fault) => fault switch
    {
        "private-file" => Scripted(expected, null) with { InitialFile = "private/single.flac" },
        "logical-track-override" => Scripted(expected, null) with { InitialProfile = expected.AlbumEq },
        "drop-occurrence-album" => Scripted(expected, null) with { AfterClearingTrackEqSource = PlaybackProfileSource.PlayerDefault },
        "ignore-gain" => Scripted(expected, null) with { InitialGain = 0 },
        "ignore-offset" => Scripted(expected, null) with { AfterClearingTrackEqCrossfade = null },
        null => new("replica/single.flac", PlaybackProfileSource.Track, expected.TrackEq, 6, TimeSpan.FromSeconds(2),
            "replica/single.flac", PlaybackProfileSource.Album, expected.AlbumEq, 6, TimeSpan.FromSeconds(2)),
        _ => throw new ArgumentOutOfRangeException(nameof(fault))
    };

    /// <summary>Captures the expected verified file and policy from the fixture's exact owners.</summary>
    internal sealed record Expected(string File, Guid TrackEq, Guid AlbumEq, double Gain, TimeSpan Crossfade);

    /// <summary>Captures both prepared file and policy observations before and after clearing the track assignment.</summary>
    internal sealed record Observation(string InitialFile, PlaybackProfileSource InitialSource, Guid? InitialProfile, double InitialGain,
        TimeSpan? InitialCrossfade, string AfterClearingTrackEqFile, PlaybackProfileSource AfterClearingTrackEqSource,
        Guid? AfterClearingTrackEqProfile, double AfterClearingTrackEqGain, TimeSpan? AfterClearingTrackEqCrossfade);
}
