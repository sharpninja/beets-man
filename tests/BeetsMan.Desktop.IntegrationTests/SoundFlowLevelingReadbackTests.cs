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
