using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Verifies the saved intent and verified backend proof as separate output observations.</summary>
/// <remarks>2026-12-27: Cover FR-PLAYBACKPROFILE-001#ac-system-processing and TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
public sealed partial class PlaybackOutputProofContractTests
{
    /// <summary>Proves the expected observation sequence using scripted backend responses.</summary>
    [Fact]
    public void OutputProofRequiresCurrentStreamAndIntentUsingScriptedReadbacks()
    {
        var streams = new Streams();
        Verify(streams, Scripted(streams, null));
    }

    /// <summary>Proves that an incorrect result fails the same output assertions.</summary>
    [Theory]
    [InlineData("preference-is-proof", "saved intent")]
    [InlineData("stale-success", "retired stream")]
    [InlineData("stale-failure", "stale failure")]
    [InlineData("same-stream-old-intent", "older request")]
    [InlineData("ignore-negative-readback", "backend rejection")]
    public void OutputProofRejectsBadScriptedReadbacks(string fault, string reason)
    {
        var streams = new Streams();
        var error = Assert.ThrowsAny<XunitException>(() => Verify(streams, Scripted(streams, fault)));
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
    }

    /// <summary>Binds the scripted assertions to real Settings persistence and the scoped playback dispatcher.</summary>
    /// <remarks>2026-12-27: Drive a replacement during proof collection and replay an older request for TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    [Fact]
    public async Task OutputProofRequiresCurrentStreamAndIntentThroughTheSettingsQuery()
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("beets-output-proof-");
        try
        {
            using var store = LiteDbDesktopPlaylistStore.Open(Path.Combine(folder.FullName, "output.db"), allowCreate: true);
            var streams = new Streams();
            var output = new ProofBackend(streams.First);
            var preferences = new PlaybackPreferenceHandlers(Guid.NewGuid(), store);
            var player = new PlaybackSessionHandlers(new(Guid.NewGuid(), 0, new(0, [], false), PlaybackCapabilities.Transport,
                TransportStatus.Stopped), DeckId.A, output, outputProcessingPreference: preferences);
            var dispatcher = player.Register(preferences.Register(new())).Build();
            var revision = await SetAsync(true, 0);
            var unverified = await ReadAsync();
            var firstAttempt = Assert.IsType<PlaybackOutputVerification>(output.LastAttempt);

            output.Proof = current => new(current, true);
            var firstVerified = await ReadAsync();
            output.Proof = _ =>
            {
                output.Endpoint = streams.Second;
                return new(firstAttempt, true);
            };
            var staleSuccess = await ReadAsync();
            output.Proof = current => new(current, true);
            Assert.Equal(PlaybackOutputProcessingState.Active, (await ReadAsync()).State);
            var secondAttempt = Assert.IsType<PlaybackOutputVerification>(output.LastAttempt);
            output.Proof = _ => new(firstAttempt, false);
            var staleFailure = await ReadAsync();

            // The next query must see a new request even when neither write was followed by a read.
            revision = await SetAsync(false, revision);
            revision = await SetAsync(true, revision);
            output.Proof = _ => new(secondAttempt, true);
            var olderIntent = await ReadAsync();
            output.Proof = current => new(current, false);
            var newFailure = await ReadAsync();

            Verify(streams, new(unverified, firstVerified, staleSuccess, staleFailure, olderIntent, newFailure));
            _ = await SetAsync(false, revision);
            Assert.Equal(PlaybackOutputProcessingState.Disabled, (await ReadAsync()).State);

            async Task<long> SetAsync(bool enabled, long expected) =>
                Assert.IsType<Outcome<EffectivePreference>.Success>(await dispatcher.SendAsync(new SetLocalOverride(
                    PlaybackPreferences.SystemProcessingBypass, new PreferenceValue.Flag(enabled), expected),
                    new(new(Guid.NewGuid(), null), Guid.NewGuid()), token)).Value.Revision;

            async Task<PlaybackOutputProcessingSnapshot> ReadAsync() =>
                Assert.IsType<Outcome<PlaybackOutputProcessingSnapshot>.Success>(await dispatcher.QueryAsync(new GetPlaybackOutputProcessing(),
                    new(Guid.NewGuid(), null), token)).Value;
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    /// <summary>Checks the exact scope and state of six observations across device and intent changes.</summary>
    private static void Verify(Streams streams, Journey observed)
    {
        Assert.True(observed.Unverified == Snapshot(streams.First, PlaybackOutputProcessingState.Requested), "saved intent is not stream proof");
        Assert.True(observed.FirstVerified == Snapshot(streams.First, PlaybackOutputProcessingState.Active), "current stream can report active");
        Assert.True(observed.StaleSuccess == Snapshot(streams.Second, PlaybackOutputProcessingState.Requested), "retired stream success cannot activate a replacement");
        Assert.True(observed.StaleFailure == Snapshot(streams.Second, PlaybackOutputProcessingState.Active), "stale failure cannot clear current proof");
        Assert.True(observed.OlderIntent == Snapshot(streams.Second, PlaybackOutputProcessingState.Requested), "an older request on the same stream cannot activate the current request");
        Assert.True(observed.NewFailure == Snapshot(streams.Second, PlaybackOutputProcessingState.Requested, failed: true), "current backend rejection is visible");
    }

    /// <summary>Supplies independent expected stream observations and one deliberate fault at a time.</summary>
    private static Journey Scripted(Streams streams, string? fault) => fault switch
    {
        "preference-is-proof" => Scripted(streams, null) with { Unverified = Snapshot(streams.First, PlaybackOutputProcessingState.Active) },
        "stale-success" => Scripted(streams, null) with { StaleSuccess = Snapshot(streams.Second, PlaybackOutputProcessingState.Active) },
        "stale-failure" => Scripted(streams, null) with { StaleFailure = Snapshot(streams.Second, PlaybackOutputProcessingState.Requested, true) },
        "same-stream-old-intent" => Scripted(streams, null) with { OlderIntent = Snapshot(streams.Second, PlaybackOutputProcessingState.Active) },
        "ignore-negative-readback" => Scripted(streams, null) with { NewFailure = Snapshot(streams.Second, PlaybackOutputProcessingState.Requested) },
        null => new(Snapshot(streams.First, PlaybackOutputProcessingState.Requested), Snapshot(streams.First, PlaybackOutputProcessingState.Active),
            Snapshot(streams.Second, PlaybackOutputProcessingState.Requested), Snapshot(streams.Second, PlaybackOutputProcessingState.Active),
            Snapshot(streams.Second, PlaybackOutputProcessingState.Requested), Snapshot(streams.Second, PlaybackOutputProcessingState.Requested, true)),
        _ => throw new ArgumentOutOfRangeException(nameof(fault))
    };

    /// <summary>Describes one output state with the local request enabled.</summary>
    private static PlaybackOutputProcessingSnapshot Snapshot(PlaybackOutputEndpoint endpoint, PlaybackOutputProcessingState state,
        bool failed = false) => new(endpoint, true, state, failed);

    /// <summary>Provides distinct endpoint and stream identities that share a display label.</summary>
    private sealed record Streams
    {
        internal PlaybackOutputEndpoint First { get; } = new("backend", "old", Guid.NewGuid(), "Studio DAC", true);
        internal PlaybackOutputEndpoint Second { get; } = new("backend", "new", Guid.NewGuid(), "Studio DAC", true);
    }

    /// <summary>Retains every distinct assertion point in the verified output journey.</summary>
    private sealed record Journey(PlaybackOutputProcessingSnapshot Unverified, PlaybackOutputProcessingSnapshot FirstVerified,
        PlaybackOutputProcessingSnapshot StaleSuccess, PlaybackOutputProcessingSnapshot StaleFailure,
        PlaybackOutputProcessingSnapshot OlderIntent, PlaybackOutputProcessingSnapshot NewFailure);

    /// <summary>Supplies matching, late and negative proofs through the real backend interface.</summary>
    /// <remarks>2026-12-27: Let the dispatcher observe results without opening a real device for TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    /// <remarks>2026-12-28: Surface the mounted Settings test's real mixer readback for TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    internal sealed class ProofBackend(PlaybackOutputEndpoint endpoint, IPlaybackLevelingReadback? leveling = null,
        Func<DeckId, Guid, CancellationToken, Task<Outcome<DeckState>>>? readDeck = null) :
        IPlaybackTransportTarget, IPlaybackOutputProcessingProofSource, IPlaybackLevelingReadback, IPlaybackOutputChangeSource
    {
        internal PlaybackOutputEndpoint Endpoint { get; set; } = endpoint;
        internal Func<PlaybackOutputVerification, PlaybackOutputProcessingProof?>? Proof { get; set; }
        internal PlaybackOutputVerification? LastAttempt { get; private set; }

        /// <inheritdoc />
        public event Action? OutputProcessingChanged;

        /// <summary>Completes a controlled proof and signals the production desktop loop.</summary>
        /// <remarks>2026-12-30: Drive the live Settings publication for TEST-PLAYBACKPROFILE-001#ac-live-output-proof-publication.</remarks>
        internal void NotifyOutputChange() => OutputProcessingChanged?.Invoke();

        /// <summary>Gets the transport mutations dispatched by the mounted settings test.</summary>
        internal List<string> TransportCalls { get; } = [];

        /// <inheritdoc />
        public PlaybackOutputEndpoint ReadOutputEndpoint() => Endpoint;

        /// <inheritdoc />
        public AppliedPlaybackLeveling? ReadAppliedLeveling() => leveling?.ReadAppliedLeveling();

        /// <inheritdoc />
        public PlaybackOutputProcessingProof? ReadOutputProcessingProof(PlaybackOutputVerification attempt)
        {
            LastAttempt = attempt;
            return Proof?.Invoke(attempt);
        }

        /// <inheritdoc />
        public Task<Outcome<DeckState>> SeekAsync(DeckId deck, Guid trackId, TimeSpan position, CancellationToken cancellationToken) =>
            RejectTransport(nameof(SeekAsync));

        /// <inheritdoc />
        public Task<Outcome<DeckState>> ChangeAsync(DeckId deck, Guid trackId, TimeSpan? startPosition, TransportStatus status,
            CancellationToken cancellationToken) => RejectTransport($"{nameof(ChangeAsync)}({status})");

        /// <inheritdoc />
        public Task<Outcome<DeckState>> ReadAsync(DeckId deck, Guid trackId, CancellationToken cancellationToken) =>
            (readDeck ?? throw new InvalidOperationException("The proof fixture does not own a prepared deck."))(deck, trackId, cancellationToken);

        private Task<Outcome<DeckState>> RejectTransport(string call)
        {
            TransportCalls.Add(call);
            throw new InvalidOperationException("Reading Settings must not operate the audio deck.");
        }
    }
}
