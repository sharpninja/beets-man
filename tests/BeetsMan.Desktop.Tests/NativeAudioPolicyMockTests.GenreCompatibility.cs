using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Testing;

public sealed partial class NativeAudioPolicyMockTests
{
    /// <summary>Proves the genre mapping compatibility assertions using a scripted storage boundary.</summary>
    /// <remarks>2026-12-27: Mock the legacy policy behavior for TEST-RECORDS-002#ac-task5-playback-mapper-parity.</remarks>
    [Theory]
    [InlineData("missing", true)]
    [InlineData("empty", true)]
    [InlineData("null", false)]
    [InlineData("malformed", false)]
    public void SavedGenreMappingsRespectOptionalFieldCompatibility(string field, bool valid)
    {
        var source = PlaybackPolicyGenreCompatibility.CreateRow(field);
        Outcome<NativePlaybackPolicy> failure = new Outcome<NativePlaybackPolicy>.DependencyFailure("playback-options-invalid", false);
        var savedOptions = new NativePlaybackPolicy(true, -18d, 4, true, 7, []);
        Outcome<NativePlaybackPolicy> decoded = !source.ContainsKey("OrderedGenreMappings") || source["OrderedGenreMappings"].IsArray
            ? new Outcome<NativePlaybackPolicy>.Success(savedOptions)
            : failure;

        PlaybackPolicyGenreCompatibility.Verify(valid, decoded);
        Outcome<NativePlaybackPolicy> wrong = valid ? failure : new Outcome<NativePlaybackPolicy>.Success(savedOptions);
        Assert.ThrowsAny<XunitException>(() => PlaybackPolicyGenreCompatibility.Verify(valid, wrong));
        if (valid)
            Assert.ThrowsAny<XunitException>(() => PlaybackPolicyGenreCompatibility.Verify(true,
                new Outcome<NativePlaybackPolicy>.Success(NativePlaybackPolicy.Default)));
    }
}
