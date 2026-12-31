using BeetsMan.Desktop.Application.Playback;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Testing;

public sealed partial class WindowsPlaybackOutputContractTests
{
    /// <summary>Checks that a native RAW start failure is proof only for the current supported fallback stream.</summary>
    /// <remarks>2026-12-30: Prove TEST-PLAYBACKPROFILE-001#ac-native-raw-failure-fallback with independent positive and negative observations.</remarks>
    [Fact]
    public void WindowsRawFailureProofRejectsUnrelatedOutputAndRequest()
    {
        var fallback = new PlaybackOutputVerification(
            new("WASAPI", "endpoint-a", Guid.NewGuid(), "Studio DAC", true), 7, 12);
        var recovered = new PlaybackOutputVerification(
            fallback.Endpoint with { StreamId = Guid.NewGuid() }, 8, 13);
        var expected = new RawFailureProofObservation(new(fallback, false), new(recovered, true), [null, null, null, null, null]);

        VerifyRawFailureProof(fallback, recovered, expected);
        Reject(expected with { Failure = null });
        Reject(expected with { Failure = new(fallback, true) });
        Reject(expected with { Failure = new(fallback with { PreferenceRevision = 11 }, false) });
        Reject(expected with { Failure = new(fallback with { Endpoint = recovered.Endpoint }, false) });
        Reject(expected with { Recovery = new(recovered, false) });
        for (var index = 0; index < expected.Rejected.Length; index++)
        {
            var accepted = (PlaybackOutputProcessingProof?[])expected.Rejected.Clone();
            accepted[index] = new(fallback, false);
            Reject(expected with { Rejected = accepted });
        }

        void Reject(RawFailureProofObservation mutation) =>
            Assert.ThrowsAny<XunitException>(() => VerifyRawFailureProof(fallback, recovered, mutation));
    }

    /// <summary>Verifies both signed outcomes and the rejected backend, endpoint, stream, revision, and unsupported observations.</summary>
    /// <remarks>2026-12-30: Share the same observations with the native route binding for TEST-PLAYBACKPROFILE-001#ac-native-raw-failure-fallback.</remarks>
    private static void VerifyRawFailureProof(PlaybackOutputVerification fallback, PlaybackOutputVerification recovered,
        RawFailureProofObservation observation)
    {
        Assert.True(fallback.Endpoint.SupportsBypass);
        Assert.Equal(new PlaybackOutputProcessingProof(fallback, false), observation.Failure);
        Assert.Equal(new PlaybackOutputProcessingProof(recovered, true), observation.Recovery);
        Assert.Equal(5, observation.Rejected.Length);
        Assert.All(observation.Rejected, Assert.Null);
    }

    /// <summary>Captures the actual negative proof, recovery proof, and rejected probes.</summary>
    /// <remarks>2026-12-30: Keep request and output ownership visible for TEST-PLAYBACKPROFILE-001#ac-native-raw-failure-fallback.</remarks>
    private sealed record RawFailureProofObservation(PlaybackOutputProcessingProof? Failure,
        PlaybackOutputProcessingProof? Recovery, PlaybackOutputProcessingProof?[] Rejected);
}
