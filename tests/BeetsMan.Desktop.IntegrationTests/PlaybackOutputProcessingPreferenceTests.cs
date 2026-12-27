using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Verifies durable output intent and live capability through the normal playback and settings routes.</summary>
/// <remarks>2026-12-27: Bind app-local persistence and honest capability projection for FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
public sealed class PlaybackOutputProcessingPreferenceTests
{
    /// <summary>Saves and reopens the preference independently from the selected output's current capability.</summary>
    [Fact]
    public async Task LocalIntentSurvivesRestartAndNeverCountsAsStreamProof()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("beets-output-preference-");
        try
        {
            var path = Path.Combine(directory.FullName, "preferences.db");
            var library = Guid.NewGuid();
            var request = new RequestContext(Guid.NewGuid(), null);
            var unsupported = new PlaybackOutputEndpoint("native", "headphones", Guid.NewGuid(), "Headphones", false);
            var output = new PlaybackEndpoint(unsupported);
            using (var initial = LiteDbDesktopPlaylistStore.Open(path, allowCreate: true))
            {
                var bus = Open(initial);
                var before = await Read(bus);
                Assert.Equal(unsupported, before.Endpoint);
                Assert.False(before.Requested);
                Assert.Equal(PlaybackOutputProcessingState.Unavailable, before.State);

                var saved = await bus.SendAsync(new SetLocalOverride(PlaybackPreferences.SystemProcessingBypass,
                    new PreferenceValue.Flag(true), 0), new(request, Guid.NewGuid()), token);
                Assert.IsType<Outcome<EffectivePreference>.Success>(saved);
                var unavailable = await Read(bus);
                Assert.True(unavailable.Requested);
                Assert.Equal(PlaybackOutputProcessingState.Unavailable, unavailable.State);
            }

            output.Endpoint = unsupported with { EndpointId = "new-device", StreamId = Guid.NewGuid(), SupportsBypass = true };
            using var reopened = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false);
            var restored = Open(reopened);
            var newStream = await Read(restored);
            Assert.Equal(output.Endpoint, newStream.Endpoint);
            Assert.True(newStream.Requested);
            Assert.Equal(PlaybackOutputProcessingState.Requested, newStream.State);

            output.Endpoint = null;
            var closed = await Read(restored);
            Assert.Null(closed.Endpoint);
            Assert.True(closed.Requested);
            Assert.Equal(PlaybackOutputProcessingState.Unavailable, closed.State);

            IRequestDispatcher Open(LiteDbDesktopPlaylistStore store)
            {
                var preferences = new PlaybackPreferenceHandlers(library, store);
                var player = new PlaybackSessionHandlers(new(Guid.NewGuid(), 0, new(0, [], false), PlaybackCapabilities.Transport,
                    TransportStatus.Stopped), DeckId.A, output, outputProcessingPreference: preferences);
                return player.Register(preferences.Register(new())).Build();
            }

            async Task<PlaybackOutputProcessingSnapshot> Read(IRequestDispatcher bus) =>
                Assert.IsType<Outcome<PlaybackOutputProcessingSnapshot>.Success>(
                    await bus.QueryAsync(new GetPlaybackOutputProcessing(), request, token)).Value;
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>Supplies observed stream replacements without opening physical audio hardware.</summary>
    private sealed class PlaybackEndpoint(PlaybackOutputEndpoint? endpoint) : IPlaybackSeekTarget, IPlaybackOutputEndpointSource
    {
        internal PlaybackOutputEndpoint? Endpoint { get; set; } = endpoint;

        /// <inheritdoc />
        public PlaybackOutputEndpoint? ReadOutputEndpoint() => Endpoint;

        /// <inheritdoc />
        public Task<Outcome<DeckState>> SeekAsync(DeckId deck, Guid trackId, TimeSpan position, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The settings query must not operate the playback deck.");
    }
}
