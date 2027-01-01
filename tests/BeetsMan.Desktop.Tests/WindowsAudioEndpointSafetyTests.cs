using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Testing;

/// <summary>Checks that the Windows render route initializes RAW only when requested and eligible.</summary>
/// <remarks>2027-01-01: Preserve ordinary playback on endpoints with unsafe or unverifiable RAW support for TEST-PLAYBACKPROFILE-001#ac-raw-endpoint-crash-isolation.</remarks>
public sealed partial class WindowsAudioEndpointSafetyTests
{
    /// <summary>Validates the stream and native-call assertions against independent scripted observations.</summary>
    [Theory]
    [InlineData(false, "eligible", true, false)]
    [InlineData(true, "known-crashing-effect", false, false)]
    [InlineData(true, "not-declared", false, false)]
    [InlineData(true, "unknown-effects", false, false)]
    [InlineData(true, "eligible", true, true)]
    public void RawEndpointSafetyRejectsIncorrectStreamObservations(
        bool enabled, string endpoint, bool supportsBypass, bool raw)
    {
        var calls = raw ? new[] { "open raw", "start raw" } : ["open ordinary", "start ordinary"];
        var stream = Guid.NewGuid();
        var played = new Observation(endpoint, stream, supportsBypass, raw, raw ? 12 : null, calls);
        Verify(enabled, endpoint, stream, supportsBypass, raw, played);

        Reject(played with { Endpoint = "different-endpoint" });
        Reject(played with { Stream = Guid.Empty });
        Reject(played with { SupportsBypass = !supportsBypass });
        Reject(played with { Raw = !raw });
        Reject(played with { Revision = raw ? 11 : 12 });
        Reject(played with { Calls = [.. calls, "open raw"] });
        Reject(played with { Calls = [calls[0]] });
        Reject(played with { Calls = ["open default device", .. calls] });

        void Reject(Observation fault) =>
            Assert.ThrowsAny<XunitException>(() => Verify(enabled, endpoint, stream, supportsBypass, raw, fault));
    }

    /// <summary>Checks endpoint identity, actual renderer startup, and proof of the requested revision.</summary>
    private static void Verify(bool enabled, string endpoint, Guid stream, bool supportsBypass, bool raw, Observation result)
    {
        Assert.Equal(endpoint, result.Endpoint);
        Assert.Equal(stream, result.Stream);
        Assert.Equal(supportsBypass, result.SupportsBypass);
        Assert.Equal(raw, result.Raw);
        Assert.Equal(raw ? 12 : (long?)null, result.Revision);
        Assert.Equal(raw ? ["open raw", "start raw"] : new[] { "open ordinary", "start ordinary" }, result.Calls);
        if (!enabled || !supportsBypass)
            Assert.DoesNotContain(result.Calls, call => string.Equals(call, "open raw", StringComparison.Ordinal));
    }

    /// <summary>Records the running stream and all initialization and start attempts within the request.</summary>
    private sealed record Observation(string Endpoint, Guid Stream, bool SupportsBypass, bool Raw, long? Revision,
        string[] Calls);
}
