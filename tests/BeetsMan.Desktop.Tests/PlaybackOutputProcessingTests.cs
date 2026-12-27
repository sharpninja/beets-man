using BeetsMan.Desktop.Application.Playback;
using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Checks the production processing verifications against stale scopes and request revisions.</summary>
/// <remarks>2026-12-27: Bind the approved late-result fallback for TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
public sealed class PlaybackOutputProcessingTests
{
    /// <summary>Preserves active proof after a late outcome from any replaced stream scope.</summary>
    [Theory]
    [InlineData("backend")]
    [InlineData("endpoint")]
    [InlineData("stream")]
    public void OnlyTheLiveScopeCanChangeVerifiedBypass(string difference)
    {
        var studio = new PlaybackOutputEndpoint("wasapi", "studio0", Guid.NewGuid(), "Studio DAC", true);
        var alternate = difference switch
        {
            "backend" => studio with { BackendId = "other" },
            "endpoint" => studio with { EndpointId = "studio1" },
            _ => studio with { StreamId = Guid.NewGuid() }
        };
        var state = new PlaybackOutputProcessing();
        Assert.Null(state.Select(studio));
        Assert.Equal(PlaybackOutputProcessingState.Disabled, state.Read().State);
        var oldAttempt = Assert.IsType<PlaybackOutputVerification>(state.Request(true));
        Assert.Equal(PlaybackOutputProcessingState.Requested, state.Read().State);
        var newAttempt = Assert.IsType<PlaybackOutputVerification>(state.Select(alternate));
        Assert.False(state.Complete(oldAttempt, true));
        Assert.Equal(PlaybackOutputProcessingState.Requested, state.Read().State);
        Assert.True(state.Complete(newAttempt, true));
        Assert.False(state.Complete(oldAttempt, false));
        Assert.Equal(PlaybackOutputProcessingState.Active, state.Read().State);
        Assert.False(state.Read().VerificationFailed);
        Assert.True(state.Complete(newAttempt, false));
        Assert.Equal(PlaybackOutputProcessingState.Requested, state.Read().State);
        Assert.True(state.Read().VerificationFailed);
    }

    /// <summary>Retains the request on an unsupported output and rejects results from the previous request generation.</summary>
    [Fact]
    public void MissingCapabilityAndNewRequestDoNotReuseOldSuccess()
    {
        var endpoint = new PlaybackOutputEndpoint("default", "endpoint0", Guid.NewGuid(), "Studio DAC", true);
        var state = new PlaybackOutputProcessing();
        state.Select(endpoint);
        var first = Assert.IsType<PlaybackOutputVerification>(state.Request(true));
        state.Request(false);
        var second = Assert.IsType<PlaybackOutputVerification>(state.Request(true));
        Assert.False(state.Complete(first, true));
        Assert.True(state.Complete(second, true));
        Assert.Null(state.Select(endpoint with { DisplayName = "Studio DAC (renamed)" }));
        Assert.Equal(PlaybackOutputProcessingState.Active, state.Read().State);
        Assert.Null(state.Select(endpoint with { SupportsBypass = false }));
        Assert.True(state.Read().Requested);
        Assert.Equal(PlaybackOutputProcessingState.Unavailable, state.Read().State);
        Assert.False(state.Complete(second, true));
    }
}
