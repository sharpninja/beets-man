using BeetsMan.Desktop.Adapters.Playback;
using BeetsMan.Desktop.Application.Playback;
using Xunit;

namespace BeetsMan.Testing;

public sealed partial class WindowsPlaybackOutputContractTests
{
    /// <summary>Runs the verified handoff assertions against the production route with controlled native devices.</summary>
    /// <remarks>2026-12-27: Bind TEST-PLAYBACKPROFILE-001#ac-mock-then-bind to the live controller boundary.</remarks>
    [Theory]
    [InlineData("raw-accepted")]
    [InlineData("raw-initialize-rejected")]
    [InlineData("raw-start-rejected")]
    [InlineData("off")]
    [InlineData("new-endpoint")]
    [InlineData("older-revision")]
    public void WindowsOutputControllerUsesOnlyTheCurrentStartedStream(string journey)
    {
        var before = new PlaybackBookmark(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            TimeSpan.FromSeconds(18), TransportStatus.Paused, 0.42f);
        var native = new ScriptedAudioClients();
        using var controller = new WindowsPlaybackRenderRoute(native.Open, _ => true);
        var oldMode = journey == "off";
        Assert.True(controller.Apply("endpoint-a", new(oldMode, 11)));
        var first = Assert.IsType<(PlaybackOutputEndpoint Endpoint, long? VerifiedRevision)>(controller.Read());
        if (journey == "older-revision")
            Assert.True(controller.Apply("endpoint-a", new(true, 12)));
        native.Calls.Clear();
        native.Fault = journey;
        var target = journey == "new-endpoint" ? "endpoint-b" : "endpoint-a";
        Assert.True(controller.Apply(target, new(!oldMode, journey == "older-revision" ? 10 : 12)));
        var result = Assert.IsType<(PlaybackOutputEndpoint Endpoint, long? VerifiedRevision)>(controller.Read());
        var current = native.Running;
        Assert.NotNull(current);
        Assert.Equal(current.StreamId, result.Endpoint.StreamId);
        Assert.Equal(current.EndpointId, result.Endpoint.EndpointId);
        if (current.Raw)
            Assert.True(result.Endpoint.SupportsBypass);
        Verify(journey, first.Endpoint.StreamId, before, new(
            new(result.Endpoint.EndpointId, result.Endpoint.StreamId, current.Raw, result.VerifiedRevision, result.Endpoint.SupportsBypass),
            before, [.. native.Calls], native.MaximumRenderers));
    }

    /// <summary>Checks that ordinary Windows playback makes the Settings switch available without opening a RAW stream.</summary>
    /// <remarks>2027-01-01: Bind read-only capability discovery for TEST-PLAYBACKPROFILE-001#ac-raw-endpoint-crash-isolation.</remarks>
    [Fact]
    public void WindowsOutputChecksCapabilityBeforeTheSwitchIsEnabled()
    {
        var before = new PlaybackBookmark(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            TimeSpan.FromSeconds(18), TransportStatus.Paused, 0.42f);
        var native = new ScriptedAudioClients();
        using var controller = new WindowsPlaybackRenderRoute(native.Open, _ => true);
        Assert.True(controller.Apply("endpoint-a", new(false, 11)));
        var result = Assert.IsType<(PlaybackOutputEndpoint Endpoint, long? VerifiedRevision)>(controller.Read());
        var current = Assert.IsType<ScriptedAudioClients.ScriptedStream>(native.Running);
        Assert.Equal(current.StreamId, result.Endpoint.StreamId);
        Verify("ordinary-capability", Guid.Empty, before, new(
            new(result.Endpoint.EndpointId, result.Endpoint.StreamId, current.Raw, result.VerifiedRevision, result.Endpoint.SupportsBypass),
            before, [.. native.Calls], native.MaximumRenderers));
    }

    /// <summary>Binds the native RAW failure and recovery oracle to the production Windows render-route owner.</summary>
    /// <remarks>2026-12-30: Verify fallback stream proof, stale requests, and unsupported initialization for TEST-PLAYBACKPROFILE-001#ac-native-raw-failure-fallback.</remarks>
    [Fact]
    public void WindowsRenderRoutePublishesCurrentRawStartFailureAndRecovery()
    {
        var clients = new ScriptedAudioClients();
        using var controller = new WindowsPlaybackRenderRoute(clients.Open, _ => true);
        Assert.True(controller.Apply("endpoint-a", new(false, 11)));
        var original = Assert.IsType<(PlaybackOutputEndpoint Endpoint, long? VerifiedRevision)>(controller.Read());

        clients.Fault = "raw-start-rejected";
        Assert.True(controller.Apply("endpoint-a", new(true, 12)));
        var ordinary = Assert.IsType<ScriptedAudioClients.ScriptedStream>(clients.Running);
        Assert.False(ordinary.Raw);
        var actual = Assert.IsType<(PlaybackOutputEndpoint Endpoint, long? VerifiedRevision)>(controller.Read());
        Assert.Equal(original.Endpoint.StreamId, actual.Endpoint.StreamId);
        Assert.Equal(ordinary.StreamId, actual.Endpoint.StreamId);
        var fallback = new PlaybackOutputVerification(actual.Endpoint, 7, 12);
        var rejected = new PlaybackOutputProcessingProof?[]
        {
            controller.ReadProof(fallback with { Endpoint = fallback.Endpoint with { BackendId = "retired" } }),
            controller.ReadProof(fallback with { Endpoint = fallback.Endpoint with { EndpointId = "retired" } }),
            controller.ReadProof(fallback with { Endpoint = fallback.Endpoint with { StreamId = Guid.NewGuid() } }),
            controller.ReadProof(fallback with { PreferenceRevision = 11 }),
            null
        };
        var failure = controller.ReadProof(fallback);

        var unsupportedClients = new ScriptedAudioClients { Fault = "raw-initialize-rejected" };
        using var unsupported = new WindowsPlaybackRenderRoute(unsupportedClients.Open, _ => true);
        Assert.True(unsupported.Apply("endpoint-b", new(true, 12)));
        var other = Assert.IsType<(PlaybackOutputEndpoint Endpoint, long? VerifiedRevision)>(unsupported.Read());
        Assert.False(other.Endpoint.SupportsBypass);
        rejected[4] = unsupported.ReadProof(new(other.Endpoint, 7, 12));

        clients.Fault = null;
        Assert.True(controller.Apply("endpoint-a", new(true, 13)));
        var raw = Assert.IsType<ScriptedAudioClients.ScriptedStream>(clients.Running);
        Assert.True(raw.Raw);
        var now = Assert.IsType<(PlaybackOutputEndpoint Endpoint, long? VerifiedRevision)>(controller.Read());
        Assert.NotEqual(fallback.Endpoint.StreamId, now.Endpoint.StreamId);
        var recovered = new PlaybackOutputVerification(now.Endpoint, 8, 13);
        Assert.Null(controller.ReadProof(fallback));
        VerifyRawFailureProof(fallback, recovered, new(failure, controller.ReadProof(recovered), rejected));
    }

    /// <summary>Implements native open failures, start failures and exclusive renderer observations.</summary>
    /// <remarks>2026-12-27: Keep device responses isolated for TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    internal sealed class ScriptedAudioClients
    {
        internal string? Fault { get; set; }
        internal List<string> Calls { get; } = [];
        internal ScriptedStream? Running { get; private set; }
        internal int MaximumRenderers { get; private set; }

        /// <summary>Prepares a stream without making it audible.</summary>
        internal IWindowsPlaybackRenderStream? Open(string endpoint, bool raw)
        {
            Calls.Add(raw ? "open raw" : "open ordinary");
            if (raw && string.Equals(Fault, "raw-initialize-rejected", StringComparison.Ordinal))
            {
                Calls.Add("reject initialization");
                return null;
            }
            return new ScriptedStream(this, endpoint, raw);
        }

        /// <summary>Reports the actual effects of calls at the renderer boundary.</summary>
        internal sealed class ScriptedStream(ScriptedAudioClients client, string endpoint, bool raw) : IWindowsPlaybackRenderStream
        {
            private bool hasStarted;

            /// <inheritdoc />
            public string EndpointId => endpoint;
            /// <inheritdoc />
            public string DisplayName => "Studio DAC";
            /// <inheritdoc />
            public Guid StreamId { get; } = Guid.NewGuid();
            /// <inheritdoc />
            public bool Raw => raw;
            /// <inheritdoc />
            public bool IsRunning => ReferenceEquals(client.Running, this);

            /// <inheritdoc />
            public bool Start()
            {
                client.Calls.Add(hasStarted ? "restart old" : raw ? "start raw" : "start ordinary");
                if (raw && string.Equals(client.Fault, "raw-start-rejected", StringComparison.Ordinal))
                {
                    client.Calls.Add("reject start");
                    return false;
                }
                client.MaximumRenderers = Math.Max(client.MaximumRenderers, client.Running is null ? 1 : 2);
                client.Running = this;
                hasStarted = true;
                return true;
            }

            /// <inheritdoc />
            public void Stop()
            {
                if (!IsRunning)
                    return;
                client.Calls.Add("stop old");
                client.Running = null;
            }

            /// <inheritdoc />
            public void Dispose()
            {
                Stop();
                client.Calls.Add(hasStarted ? "release old" : "release candidate");
            }
        }
    }
}
