using BeetsMan.Desktop.Application.Playback;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Testing;

/// <summary>Checks the Windows renderer handoff independently of Core Audio hardware.</summary>
/// <remarks>2026-12-27: Pin app-stream provenance, ordinary fallback, and deck continuity for FR-PLAYBACKPROFILE-001#ac-system-processing and TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
public sealed partial class WindowsPlaybackOutputContractTests
{
    /// <summary>Checks the same output lifecycle assertions with correct and deliberately defective traces.</summary>
    [Theory]
    [InlineData("raw-accepted")]
    [InlineData("raw-initialize-rejected")]
    [InlineData("raw-start-rejected")]
    [InlineData("off")]
    [InlineData("new-endpoint")]
    [InlineData("older-revision")]
    [InlineData("ordinary-capability")]
    public void WindowsOutputTraceDiscriminatesIncorrectHandoffs(string journey)
    {
        var before = new PlaybackBookmark(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            TimeSpan.FromSeconds(18), TransportStatus.Paused, 0.42f);
        var first = Guid.NewGuid();
        var replacement = Guid.NewGuid();
        var verified = new StreamObservation("endpoint-a", replacement, true, 12, true);
        OutputObservation observation = journey switch
        {
            "raw-accepted" => new(verified, before, ["open raw", "stop old", "start raw", "release old"], 1),
            "raw-initialize-rejected" => new(new("endpoint-a", first, false, null, false), before, ["open raw", "reject initialization"], 1),
            "raw-start-rejected" => new(new("endpoint-a", first, false, null, true), before,
                ["open raw", "stop old", "start raw", "reject start", "release candidate", "restart old"], 1),
            "off" => new(new("endpoint-a", replacement, false, null, true), before, ["open ordinary", "stop old", "start ordinary", "release old"], 1),
            "new-endpoint" => new(verified with { Endpoint = "endpoint-b" }, before, ["open raw", "stop old", "start raw", "release old"], 1),
            "older-revision" => new(verified, before, [], 1),
            "ordinary-capability" => new(new("endpoint-a", replacement, false, null, true), before,
                ["open ordinary", "start ordinary"], 1),
            _ => throw new ArgumentOutOfRangeException(nameof(journey))
        };
        Verify(journey, first, before, observation);
        Reject(observation with { MaximumRenderers = 2 });
        Reject(observation with { Bookmark = before with { Occurrence = Guid.NewGuid() } });
        Reject(observation with { Bookmark = before with { Position = TimeSpan.Zero } });
        Reject(observation with { Bookmark = before with { Status = TransportStatus.Playing } });
        Reject(observation with { Bookmark = before with { EqualizerGain = 0 } });
        Reject(observation with { Bookmark = before with { FirstInQueue = before.SecondInQueue, SecondInQueue = before.FirstInQueue } });
        Reject(observation with { Stream = observation.Stream with { Endpoint = "wrong-endpoint" } });
        Reject(observation with { Stream = observation.Stream with { Raw = !observation.Stream.Raw } });
        Reject(observation with { Stream = observation.Stream with { Capable = !observation.Stream.Capable } });
        Reject(observation with { Stream = observation.Stream with { VerifiedRevision = observation.Stream.Raw ? 10L : 12L } });
        Reject(observation with { Stream = observation.Stream with { Id = observation.Stream.Id == first ? replacement : first } });
        Reject(observation with { Calls = [.. observation.Calls, "extra start"] });

        void Reject(OutputObservation fault) =>
            Assert.ThrowsAny<XunitException>(() => Verify(journey, first, before, fault));
    }

    /// <summary>Asserts exclusive render ownership, preserved playback, and proof tied to the stream that started.</summary>
    /// <remarks>2026-12-27: Use the same assertions with controlled native results when binding TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    /// <remarks>2026-12-30: Preserve known RAW capability when an initialized client fails to start for TEST-PLAYBACKPROFILE-001#ac-native-raw-failure-fallback.</remarks>
    /// <remarks>2027-01-01: Ordinary startup does not initialize RAW for TEST-PLAYBACKPROFILE-001#ac-raw-endpoint-crash-isolation.</remarks>
    private static void Verify(string journey, Guid oldId, PlaybackBookmark before, OutputObservation observed)
    {
        Assert.Equal(1, observed.MaximumRenderers);
        Assert.Equal(before, observed.Bookmark);
        Assert.Equal(string.Equals(journey, "new-endpoint", StringComparison.Ordinal) ? "endpoint-b" : "endpoint-a", observed.Stream.Endpoint);
        Assert.NotEqual(Guid.Empty, observed.Stream.Id);
        switch (journey)
        {
            case "raw-initialize-rejected":
                Assert.Equal(oldId, observed.Stream.Id);
                Assert.Equal(["open raw", "reject initialization"], observed.Calls);
                break;
            case "raw-start-rejected":
                Assert.Equal(oldId, observed.Stream.Id);
                Assert.Equal(["open raw", "stop old", "start raw", "reject start", "release candidate", "restart old"], observed.Calls);
                break;
            case "off":
                Assert.NotEqual(oldId, observed.Stream.Id);
                Assert.Equal(["open ordinary", "stop old", "start ordinary", "release old"], observed.Calls);
                break;
            case "older-revision":
                Assert.NotEqual(oldId, observed.Stream.Id);
                Assert.Empty(observed.Calls);
                break;
            case "ordinary-capability":
                Assert.NotEqual(oldId, observed.Stream.Id);
                Assert.Equal(["open ordinary", "start ordinary"], observed.Calls);
                break;
            default:
                Assert.NotEqual(oldId, observed.Stream.Id);
                Assert.Equal(["open raw", "stop old", "start raw", "release old"], observed.Calls);
                break;
        }
        var raw = journey is "raw-accepted" or "new-endpoint" or "older-revision";
        Assert.Equal(raw, observed.Stream.Raw);
        Assert.Equal(raw ? 12L : (long?)null, observed.Stream.VerifiedRevision);
        Assert.Equal(journey is not "raw-initialize-rejected", observed.Stream.Capable);
    }

    /// <summary>Captures application state whose continuity must survive a stream handoff.</summary>
    /// <remarks>2026-12-27: Preserve the existing mixer and transport under FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
    private sealed record PlaybackBookmark(Guid Occurrence, Guid FirstInQueue, Guid SecondInQueue, TimeSpan Position,
        TransportStatus Status, float EqualizerGain);

    /// <summary>Names the initialized and started stream that supplies the observation.</summary>
    /// <remarks>2026-12-27: Use exact native endpoint and app stream identity for FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
    private sealed record StreamObservation(string Endpoint, Guid Id, bool Raw, long? VerifiedRevision, bool Capable);

    /// <summary>Captures renderer calls, peak audible ownership, and preserved application state.</summary>
    /// <remarks>2026-12-27: Make renderer side effects observable for TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    private sealed record OutputObservation(StreamObservation Stream, PlaybackBookmark Bookmark, string[] Calls, int MaximumRenderers);
}
