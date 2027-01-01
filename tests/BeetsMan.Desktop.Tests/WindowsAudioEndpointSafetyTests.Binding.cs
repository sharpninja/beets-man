using BeetsMan.Desktop.Adapters.Playback;
using BeetsMan.Desktop.Application.Playback;
using Xunit;

namespace BeetsMan.Testing;

public sealed partial class WindowsAudioEndpointSafetyTests
{
    /// <summary>Binds the mock-verified initialization and evidence assertions to the production route.</summary>
    /// <remarks>2027-01-01: Exercise TEST-PLAYBACKPROFILE-001#ac-raw-endpoint-crash-isolation with controlled endpoint metadata.</remarks>
    [Theory]
    [InlineData(false, "eligible", true, false)]
    [InlineData(true, "known-crashing-effect", false, false)]
    [InlineData(true, "not-declared", false, false)]
    [InlineData(true, "unknown-effects", false, false)]
    [InlineData(true, "eligible", true, true)]
    public void WindowsRouteStartsOnlyAnEligibleRequestedRawStream(
        bool enabled, string endpoint, bool supportsBypass, bool raw)
    {
        var native = new WindowsPlaybackOutputContractTests.ScriptedAudioClients();
        var capabilityReads = new List<string>();
        using var route = new WindowsPlaybackRenderRoute(native.Open, selected =>
        {
            capabilityReads.Add(selected);
            return selected switch
            {
                "eligible" => !WindowsRawEndpointCompatibility.IsUnsafeEffect("RltkAPOU642.dll", new Version(11, 0, 6000, 955)),
                "known-crashing-effect" => !WindowsRawEndpointCompatibility.IsUnsafeEffect("rltkapou642.DLL", new Version(11, 0, 6000, 954)),
                _ => false
            };
        });
        Assert.True(route.Apply(endpoint, new(enabled, 12)));
        Assert.True(route.Apply(endpoint, new(enabled, 12)));
        Assert.Equal([endpoint], capabilityReads);
        var current = Assert.IsType<WindowsPlaybackOutputContractTests.ScriptedAudioClients.ScriptedStream>(native.Running);
        var result = Assert.IsType<(PlaybackOutputEndpoint Endpoint, long? VerifiedRevision)>(route.Read());
        Verify(enabled, endpoint, current.StreamId, supportsBypass, raw, new(result.Endpoint.EndpointId,
            result.Endpoint.StreamId, result.Endpoint.SupportsBypass, current.Raw, result.VerifiedRevision, [.. native.Calls]));
        Assert.Equal(raw ? true : (bool?)null, route.ReadProof(new(result.Endpoint, 1, 12))?.Verified);
    }

    /// <summary>Checks that the compatibility rule matches the demonstrated effect and version only.</summary>
    /// <remarks>2027-01-01: Scope the compatibility rule to TEST-PLAYBACKPROFILE-001#ac-raw-endpoint-crash-isolation.</remarks>
    [Theory]
    [InlineData("RltkAPOU642.dll", "11.0.6000.954", true)]
    [InlineData("RltkAPOU642.dll", "11.0.6000.955", false)]
    [InlineData("WMALFXGFXDSP.dll", "11.0.6000.954", false)]
    public void RawCompatibilityTargetsTheExactCrashingEffect(string dll, string version, bool unsafeEffect) =>
        Assert.Equal(unsafeEffect, WindowsRawEndpointCompatibility.IsUnsafeEffect(dll, Version.Parse(version)));
}
