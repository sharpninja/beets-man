using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Testing;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Checks the audio and listener readback from a leveled, equalized overlap.</summary>
/// <remarks>2026-12-27: Cover FR-PLAYBACKPROFILE-001#ac-loudness and TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
public sealed partial class SoundFlowLevelingReadbackTests
{
    /// <summary>Proves the prepared gain and callback contract with independently scripted observations.</summary>
    [Fact]
    public void LevelingReadbackMatchesPreparedHeadroomInTheScriptedFixture()
    {
        var (frame, observed) = Scripted(null);
        Verify(frame, observed);
    }

    /// <summary>Rejects incorrect headroom readback, clipping, silence and control work inside the callback.</summary>
    [Theory]
    [InlineData("target", "requested loudness target")]
    [InlineData("gain", "headroom-limited gain")]
    [InlineData("peak", "rendered overlap peak")]
    [InlineData("omit-centered-pan", "rendered overlap peak")]
    [InlineData("silence", "rendered overlap peak")]
    [InlineData("inside-callback", "render callback must avoid")]
    public void LevelingReadbackRejectsScriptedFaults(string fault, string failure)
    {
        var (frame, observed) = Scripted(fault);
        var error = Assert.ThrowsAny<XunitException>(() => Verify(frame, observed));
        Assert.Contains(failure, error.Message, StringComparison.Ordinal);
    }

    /// <summary>Checks the listener gain and paused player after enabling leveling with cached loudness and no peak.</summary>
    /// <remarks>2026-12-28: Cover the missing-peak path in TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    [Theory]
    [InlineData(null)]
    [InlineData("missing peak")]
    [InlineData("suppressed gain")]
    [InlineData("player replaced")]
    [InlineData("playback resumed")]
    [InlineData("position changed")]
    public void CachedLoudnessLiveEnableDetectsScriptedFaults(string? fault)
    {
        var player = new object();
        var position = TimeSpan.FromMilliseconds(80);
        var expected = new LiveEnableObservation(player, TransportStatus.Paused, position, -20, 6, 6);
        var observed = fault switch
        {
            "missing peak" => expected with { SourcePeakDb = null },
            "suppressed gain" => expected with { AppliedGainDb = 0 },
            "player replaced" => expected with { Player = new object() },
            "playback resumed" => expected with { Status = TransportStatus.Playing },
            "position changed" => expected with { Position = TimeSpan.Zero },
            _ => expected
        };

        if (fault is null)
            VerifyLiveEnable(expected, observed);
        else
            Assert.ThrowsAny<XunitException>(() => VerifyLiveEnable(expected, observed));
    }

    /// <summary>Compares independent headroom expectations and the original paused player with actual readback.</summary>
    private static void VerifyLiveEnable(LiveEnableObservation expected, LiveEnableObservation observed)
    {
        Assert.NotNull(observed.SourcePeakDb);
        Assert.Equal(expected.SourcePeakDb!.Value, observed.SourcePeakDb.Value, precision: 6);
        Assert.Equal(expected.RequestedGainDb, observed.RequestedGainDb, precision: 6);
        Assert.Equal(expected.AppliedGainDb, observed.AppliedGainDb, precision: 6);
        Assert.Same(expected.Player, observed.Player);
        Assert.Equal(expected.Status, observed.Status);
        Assert.Equal(expected.Position, observed.Position);
    }

    /// <summary>Captures the named player, transport, source peak and gain after enabling leveling.</summary>
    private sealed record LiveEnableObservation(object Player, TransportStatus Status, TimeSpan Position,
        double? SourcePeakDb, double RequestedGainDb, double AppliedGainDb);

    /// <summary>Uses the precomputed two-tone envelope and the original callback activity assertion.</summary>
    private static void Verify(Frame frame, AudioCallbackObserver observed)
    {
        Assert.True(frame.TargetLufs == -18 && frame.RequestedGainDb == 6, "the requested loudness target and gain are visible");
        Assert.True(frame.Deck == DeckId.B && frame.AppliedGainDb is >= -3.35 and <= -3.25, "the headroom-limited gain belongs to the selected deck");
        // The pinned SoundFlow player and master mixer both apply their default centered equal-power pan.
        // Each multiplies a stereo channel by sqrt(0.5), so the bounded unit-peak signal reaches the output at 0.5.
        // https://github.com/LSXPrime/SoundFlow/blob/0a1f2c98ba13fa40fffe720fafe60d8f52ae81fd/Src/Abstracts/SoundComponent.cs#L190-L203
        Assert.True(frame.Peak is >= 0.48 and <= 0.52, $"the rendered overlap peak matches the bounded centered stereo mix (peak {frame.Peak:R})");
        NativeAudioPolicyScenario.VerifyCallbackActivity(observed);
    }

    /// <summary>Produces independent expected values and changes only the effect targeted by each negative control.</summary>
    private static (Frame Frame, AudioCallbackObserver Observed) Scripted(string? fault)
    {
        var observed = new AudioCallbackObserver();
        observed.Record(AudioActivity.Repository);
        observed.Record(AudioActivity.Profile);
        var frame = observed.InCallback(() =>
        {
            if (fault == "inside-callback") observed.Record(AudioActivity.Repository);
            return new Frame(DeckId.B, -18, 6, -3.3, 0.5);
        });
        return (fault switch
        {
            "target" => frame with { TargetLufs = -16 },
            "gain" => frame with { AppliedGainDb = 6 },
            "peak" => frame with { Peak = 1.1 },
            "omit-centered-pan" => frame with { Peak = 1 },
            "silence" => frame with { Peak = 0 },
            _ => frame
        }, observed);
    }

    /// <summary>Combines the playback readback and observed steady-state sample peak.</summary>
    private sealed record Frame(DeckId Deck, double TargetLufs, double RequestedGainDb, double AppliedGainDb, double Peak);
}
