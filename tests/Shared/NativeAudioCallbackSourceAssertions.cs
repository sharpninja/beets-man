using Xunit;

namespace BeetsMan.Testing;

/// <summary>Shares the exact observable source and transport contract between mock and real rendering.</summary>
/// <remarks>2026-12-27: TEST-PLAYBACKPROFILE-001#ac-callback-source-isolation and TR-PLAYBACKPROFILE-ARCH-001#ac-contract.</remarks>
internal static class NativeAudioCallbackSourceAssertions
{
    /// <summary>Records one fixed render block and lifetime effects observed at the provider and playback boundaries.</summary>
    internal sealed record Observation(float[] Samples, int SuppliedSamples, int SamplePosition, Guid Occurrence,
        bool Ended, int DecoderReadsInCallback, int SourceReadsInCallback, int SourceSeeksInCallback);

    /// <summary>Captures the active occurrence and current position from the playback session clock.</summary>
    /// <remarks>2026-12-28: Read the production queue during starvation, seek, and drain for TEST-PLAYBACKPROFILE-001#ac-callback-source-isolation.</remarks>
    internal sealed record QueueObservation(Guid? ActiveOccurrence, Guid[] Queue, TimeSpan Position, bool IsPlaying);

    /// <summary>Requires the original queue order and a single handoff after the source drains.</summary>
    /// <remarks>2026-12-28: Verify the independent playback clock for TEST-PLAYBACKPROFILE-001#ac-callback-source-isolation.</remarks>
    internal static void VerifyQueue(QueueObservation observed, Guid[] queue, int expectedIndex, TimeSpan expectedPosition)
    {
        Assert.Equal(queue, observed.Queue);
        Assert.Equal(queue[expectedIndex], observed.ActiveOccurrence);
        Assert.Equal(expectedPosition, observed.Position);
        Assert.True(observed.IsPlaying);
    }

    /// <summary>Verifies a full or silent block, the exact new seek position, or the real drained end.</summary>
    internal static void Verify(string scenario, Guid occurrence, Observation observed)
    {
        var (samples, supplied, position, ended) = scenario switch
        {
            "ready" => (new[] { 0.125f, -0.125f, 0.25f, -0.25f }, 4, 4, false),
            "starved" => (new float[4], 4, 4, false),
            "seek" => (new[] { 0.75f, -0.75f, 0.5f, -0.5f }, 4, 52, false),
            "last-block" => (new[] { 0.0625f, -0.0625f, 0f, 0f }, 2, 54, false),
            "drained" => (new float[4], 0, 54, true),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        Assert.Equal(samples, observed.Samples);
        Assert.Equal(supplied, observed.SuppliedSamples);
        Assert.Equal(position, observed.SamplePosition);
        Assert.Equal(occurrence, observed.Occurrence);
        Assert.Equal(ended, observed.Ended);
        Assert.Equal(0, observed.DecoderReadsInCallback);
        Assert.Equal(0, observed.SourceReadsInCallback);
        Assert.Equal(0, observed.SourceSeeksInCallback);
    }
}
