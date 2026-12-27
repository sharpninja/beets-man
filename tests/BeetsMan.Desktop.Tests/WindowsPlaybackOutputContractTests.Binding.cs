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
        using var controller = new WindowsPlaybackRenderRoute(native.Open);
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

    /// <summary>Checks that ordinary Windows playback makes the Settings switch available without starting a RAW stream.</summary>
    /// <remarks>2026-12-27: Bind the stopped capability probe to production for TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    [Fact]
    public void WindowsOutputChecksCapabilityBeforeTheSwitchIsEnabled()
    {
        var before = new PlaybackBookmark(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            TimeSpan.FromSeconds(18), TransportStatus.Paused, 0.42f);
        var native = new ScriptedAudioClients();
        using var controller = new WindowsPlaybackRenderRoute(native.Open);
        Assert.True(controller.Apply("endpoint-a", new(false, 11)));
        var result = Assert.IsType<(PlaybackOutputEndpoint Endpoint, long? VerifiedRevision)>(controller.Read());
        var current = Assert.IsType<ScriptedAudioClients.ScriptedStream>(native.Running);
        Assert.Equal(current.StreamId, result.Endpoint.StreamId);
        Verify("ordinary-capability", Guid.Empty, before, new(
            new(result.Endpoint.EndpointId, result.Endpoint.StreamId, current.Raw, result.VerifiedRevision, result.Endpoint.SupportsBypass),
            before, [.. native.Calls], native.MaximumRenderers));
    }

    /// <summary>Implements native open failures, start failures and exclusive renderer observations.</summary>
    /// <remarks>2026-12-27: Keep device responses isolated for TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    private sealed class ScriptedAudioClients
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
