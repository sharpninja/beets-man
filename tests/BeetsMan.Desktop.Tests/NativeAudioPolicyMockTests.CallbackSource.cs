using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.NativeAudioCallbackSourceAssertions;

namespace BeetsMan.Testing;

public sealed partial class NativeAudioPolicyMockTests
{
    /// <summary>Proves that the playback queue observation rejects premature and repeated transitions.</summary>
    /// <remarks>2026-12-28: Make the queue and playback clock observable for TEST-PLAYBACKPROFILE-001#ac-callback-source-isolation.</remarks>
    [Theory]
    [InlineData("ready", 4, 0)]
    [InlineData("starved", 4, 0)]
    [InlineData("seek", 52, 0)]
    [InlineData("last-block", 54, 0)]
    [InlineData("drained", 0, 1)]
    [InlineData("following-tick", 0, 1)]
    public void NativeAudioCallbackKeepsTheQueueUntilDrain(string phase, int samples, int index)
    {
        Guid[] queue = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
        var position = TimeSpan.FromSeconds(samples / 96_000d);
        var observed = phase switch
        {
            "ready" or "starved" => new QueueObservation(queue[0], [.. queue], TimeSpan.FromTicks(416), true),
            "seek" => new QueueObservation(queue[0], [.. queue], TimeSpan.FromTicks(5_416), true),
            "last-block" => new QueueObservation(queue[0], [.. queue], TimeSpan.FromTicks(5_625), true),
            "drained" or "following-tick" => new QueueObservation(queue[1], [.. queue], TimeSpan.Zero, true),
            _ => throw new ArgumentOutOfRangeException(nameof(phase))
        };

        VerifyQueue(observed, queue, index, position);
        Assert.ThrowsAny<XunitException>(() => VerifyQueue(observed with { ActiveOccurrence = queue[index + 1] }, queue, index, position));
        Assert.ThrowsAny<XunitException>(() => VerifyQueue(observed with { Position = position + TimeSpan.FromTicks(1) }, queue, index, position));
        Assert.ThrowsAny<XunitException>(() => VerifyQueue(observed with { Queue = [queue[1], queue[0], queue[2]] }, queue, index, position));
        Assert.ThrowsAny<XunitException>(() => VerifyQueue(observed with { IsPlaying = false }, queue, index, position));
    }

    /// <summary>Proves the callback source contract against scripted sample and transport observations.</summary>
    /// <remarks>2026-12-27: TEST-PLAYBACKPROFILE-001#ac-callback-source-isolation distinguishes underrun from true end, including across seek.</remarks>
    [Theory]
    [InlineData("ready")]
    [InlineData("starved")]
    [InlineData("seek")]
    [InlineData("last-block")]
    [InlineData("drained")]
    public void NativeAudioCallbackReadsPreparedSamplesOnly(string scenario)
    {
        var occurrence = Guid.NewGuid();
        var mock = new Dictionary<string, Observation>(StringComparer.Ordinal)
        {
            ["ready"] = new([0.125f, -0.125f, 0.25f, -0.25f], 4, 4, occurrence, false, 0, 0, 0),
            ["starved"] = new([0f, 0f, 0f, 0f], 4, 4, occurrence, false, 0, 0, 0),
            ["seek"] = new([0.75f, -0.75f, 0.5f, -0.5f], 4, 52, occurrence, false, 0, 0, 0),
            ["last-block"] = new([0.0625f, -0.0625f, 0f, 0f], 2, 54, occurrence, false, 0, 0, 0),
            ["drained"] = new([0f, 0f, 0f, 0f], 0, 54, occurrence, true, 0, 0, 0)
        };

        var observed = mock[scenario];
        Verify(scenario, occurrence, observed);
        Assert.ThrowsAny<XunitException>(() => Verify(scenario, occurrence, observed with { DecoderReadsInCallback = 1 }));
        Assert.ThrowsAny<XunitException>(() => Verify(scenario, occurrence, observed with { SourceReadsInCallback = 1 }));
        Assert.ThrowsAny<XunitException>(() => Verify(scenario, occurrence, observed with { SourceSeeksInCallback = 1 }));
        Assert.ThrowsAny<XunitException>(() => Verify(scenario, occurrence, observed with { Occurrence = Guid.NewGuid() }));

        switch (scenario)
        {
            case "starved":
                Assert.ThrowsAny<XunitException>(() => Verify(scenario, occurrence, mock["drained"] with { SamplePosition = 4 }));
                Assert.ThrowsAny<XunitException>(() => Verify(scenario, occurrence, observed with { SamplePosition = 8 }));
                break;
            case "seek":
                Assert.ThrowsAny<XunitException>(() => Verify(scenario, occurrence, observed with { Samples = mock["ready"].Samples }));
                break;
            case "last-block":
                Assert.ThrowsAny<XunitException>(() => Verify(scenario, occurrence, observed with { Ended = true }));
                break;
            case "drained":
                Assert.ThrowsAny<XunitException>(() => Verify(scenario, occurrence, observed with { Ended = false }));
                break;
        }
    }
}
