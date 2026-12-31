using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Tests;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises explicit Stop and natural continuation after the same interrupted checkpoint.</summary>
public sealed partial class PLAYERAcceptanceTests
{
    /// <summary>Checks that Stop suppresses a deferred fade advance while the no-Stop control continues once.</summary>
    /// <remarks>2026-12-30: Bind TEST-PLAYBACKPROFILE-001#ac-crossfade-stop-checkpoint-retry-binding to real dispatch and persistence.</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StopSuppressesCompletedFadeContinuationAfterCheckpointRetry(bool explicitStop)
    {
        var outgoing = Guid.NewGuid();
        var audio = new AudioClock(TimeSpan.FromSeconds(120), new Dictionary<Guid, TimeSpan?>
        {
            [outgoing] = TimeSpan.FromSeconds(120)
        }, TimeSpan.FromSeconds(12));
        var denyWrite = false;
        using var fixture = await OpenAsync(deckClock: audio, outgoing: outgoing,
            checkpointStore: store => new InterruptibleFadeCheckpoint(store, RejectWrite));
        Assert.True((await fixture.Tick()).Output!.FadeActive);
        audio.SetPosition(DeckId.A, 12.4);
        audio.ObserveStop(DeckId.B, 12);
        denyWrite = true;

        var advance = new AdvancePlayback(fixture.Session);
        var failed = Assert.IsType<Outcome<PlaybackState>.DependencyFailure>(
            await fixture.Bus.SendAsync(advance, new(fixture.Request, Guid.NewGuid()), Token));
        var failedWrite = Value(await fixture.Store.ReadCheckpointAsync(fixture.Session, Token));
        var stop = explicitStop ? Observe(await fixture.Send(new Transport(fixture.Session, TransportAction.Stop))) : null;
        var first = Observe(await fixture.Tick());
        var second = Observe(await fixture.Tick());
        var saved = Value(await fixture.Store.ReadCheckpointAsync(fixture.Session, Token));
        AutomaticFadeAssertions.VerifyCheckpointRetry(new(failed.Code, failedWrite?.ActiveEntryId, stop, first, second,
            saved?.ActiveEntryId), fixture.Started.Queue.Entries.ToArray(), explicitStop);

        AutomaticFadeAssertions.DelayedObservation Observe(PlaybackState state) => new(state.ActiveQueueEntryId, state.Status,
            state.Output!.FadeActive, state.Output.FadeErrorCode, audio.StartedTracks.ToArray());

        bool RejectWrite()
        {
            if (!denyWrite)
                return false;
            denyWrite = false;
            return true;
        }
    }

    /// <summary>Injects a single checkpoint write failure while preserving the real store's revision checks.</summary>
    /// <remarks>2026-12-30: Exercise the production repair path for TR-PLAYBACKPROFILE-ARCH-001#ac-crossfade-stop-clears-retry-continuation.</remarks>
    private sealed class InterruptibleFadeCheckpoint(IPlaybackCheckpointStore store, Func<bool> rejectWrite) : IPlaybackCheckpointStore
    {
        /// <inheritdoc />
        public Task<Outcome<PlaybackCheckpoint?>> ReadCheckpointAsync(Guid sessionId, CancellationToken token) =>
            store.ReadCheckpointAsync(sessionId, token);

        /// <inheritdoc />
        public Task<Outcome<PlaybackCheckpoint>> SaveCheckpointAsync(PlaybackCheckpoint checkpoint, long expectedRevision, CancellationToken token) =>
            rejectWrite()
                ? Task.FromResult<Outcome<PlaybackCheckpoint>>(new Outcome<PlaybackCheckpoint>.DependencyFailure("checkpoint-unavailable", true))
                : store.SaveCheckpointAsync(checkpoint, expectedRevision, token);
    }
}
