using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Extensions;

namespace BeetsMan.Desktop.Application.Playback;

/// <summary>Owns one prepared embedded player whose audio is initially inactive.</summary>
/// <remarks>2026-12-29: Route video audio through the desktop handoff for FR-MUSICVIDEO-001#ac-single-source-fallback.</remarks>
public interface IEmbeddedVideoAudio
{
    /// <summary>Identifies this player instance independently of the worker activation.</summary>
    Guid AttemptId { get; }

    /// <summary>Starts the prepared player after local audio has paused.</summary>
    Task<Outcome<bool>> StartAsync(CancellationToken token);

    /// <summary>Confirms the embedded output has stopped and its player is detached.</summary>
    Task<Outcome<bool>> StopAsync(CancellationToken token);
}

/// <summary>Serializes embedded audio ownership with the existing local transport.</summary>
/// <remarks>2026-12-29: Fence stale attempts and restore paused decks for TR-MUSICVIDEO-ARCH-001#ac-contract.</remarks>
public sealed partial class PlaybackSessionHandlers
{
    private VideoAudioHandoff? videoAudio;

    /// <summary>Acquires the audio lane for one prepared and still-authorized player.</summary>
    public Task<Outcome<PlaybackState>> BeginVideoAudioAsync(VideoLookupSubject subject, long expectedRevision, IEmbeddedVideoAudio player,
        Func<bool> isCurrent, CancellationToken token) => RunAsync(subject.SessionId, async ct =>
    {
        if (player.AttemptId == Guid.Empty || expectedRevision != state.Revision || !MatchesVideoRecording(subject) || !isCurrent())
            return Conflict("stale-video-attempt", state.Revision);
        if (videoAudio is not null)
            return Conflict("video-audio-already-active", state.Revision);
        if (checkpointPending)
        {
            var persisted = await PersistAsync(state, ct).ConfigureAwait(false);
            if (persisted is not Outcome<PlaybackState>.Success)
                return persisted;
        }

        var handoff = new VideoAudioHandoff(player, isCurrent);
        videoAudio = handoff;
        try
        {
            foreach (var deck in state.Decks.Where(deck => deck.Status == TransportStatus.Playing))
            {
                var paused = await SetVideoDeckStatusAsync(deck, TransportStatus.Paused).ConfigureAwait(false);
                if (paused is not Outcome<PlaybackState>.Success)
                    return await UndoVideoStartAsync(paused).ConfigureAwait(false);
                handoff.Paused.Add(deck);
            }
            if (ct.IsCancellationRequested || !isCurrent())
                return await UndoVideoStartAsync(Conflict("stale-video-attempt", state.Revision)).ConfigureAwait(false);
            var started = await player.StartAsync(ct).ConfigureAwait(false);
            if (started is not Outcome<bool>.Success { Value: true })
                return await UndoVideoStartAsync(started is Outcome<bool>.Success ? Invalid("video-start-unconfirmed") : CopyFailure(started))
                    .ConfigureAwait(false);
            return isCurrent() && !ct.IsCancellationRequested ? Success() :
                await UndoVideoStartAsync(Conflict("stale-video-attempt", state.Revision)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return await UndoVideoStartAsync(new Outcome<PlaybackState>.Cancelled()).ConfigureAwait(false);
        }
    }, token);

    /// <summary>Detaches the exact embedded player before resuming decks paused for that attempt.</summary>
    public Task<Outcome<PlaybackState>> EndVideoAudioAsync(Guid sessionId, Guid attemptId, CancellationToken token) => RunAsync(sessionId,
        _ => videoAudio?.Player.AttemptId == attemptId ? ReleaseVideoAudioAsync(resume: true) : Task.FromResult(Success()), token);

    /// <summary>Rejects lookups for a superseded queue occurrence or audible recording.</summary>
    private bool MatchesVideoRecording(VideoLookupSubject subject) => subject.EntryId is { } entry
        ? entry == state.ActiveQueueEntryId && subject.Recording.RecordingId == (state.Recording?.SelectedTrackId ?? state.ActiveTrackId)
        : state.Status == TransportStatus.Stopped && !state.Decks.Any(deck => deck.Status == TransportStatus.Playing);

    /// <summary>Preserves the original failure unless stopping the embed or restoring local audio fails.</summary>
    private async Task<Outcome<PlaybackState>> UndoVideoStartAsync(Outcome<PlaybackState> failure)
    {
        var restored = await ReleaseVideoAudioAsync(resume: true).ConfigureAwait(false);
        return restored is Outcome<PlaybackState>.Success ? failure : restored;
    }

    /// <summary>Stops the embed first and changes only decks paused by its acquisition.</summary>
    private async Task<Outcome<PlaybackState>> ReleaseVideoAudioAsync(bool resume)
    {
        if (videoAudio is not { } handoff)
            return Success();
        if (!handoff.Released)
        {
            var stopped = await handoff.Player.StopAsync(CancellationToken.None).ConfigureAwait(false);
            if (stopped is not Outcome<bool>.Success { Value: true })
                return stopped is Outcome<bool>.Success ? Invalid("video-stop-unconfirmed") : CopyFailure(stopped);
            handoff.Released = true;
        }
        if (resume)
        {
            foreach (var deck in handoff.Paused.ToArray())
            {
                var restored = await SetVideoDeckStatusAsync(deck, TransportStatus.Playing).ConfigureAwait(false);
                if (restored is not Outcome<PlaybackState>.Success)
                    return restored;
                handoff.Paused.Remove(deck);
            }
        }
        videoAudio = null;
        return Success();
    }

    /// <summary>Changes a prepared deck in place and keeps transient video effects out of the durable checkpoint.</summary>
    private async Task<Outcome<PlaybackState>> SetVideoDeckStatusAsync(DeckState deck, TransportStatus status)
    {
        if (deck.TrackId is not { } track || TransportBackend is not { } transport)
            return Invalid("video-local-output-unavailable");
        var changed = await transport.ChangeAsync(deck.DeckId, track, null, status, CancellationToken.None).ConfigureAwait(false);
        if (changed is not Outcome<DeckState>.Success { Value: var accepted })
            return CopyFailure(changed);
        if (!MatchesDeck(accepted, deck.DeckId, track) || accepted.Status != status)
            return InvalidDeckReceipt();
        state = WithDeck(state, accepted) with { Revision = checked(state.Revision + 1) };
        if (deck.DeckId == PrimaryDeck)
            state = state with { Position = accepted.Position, Duration = accepted.Duration, Status = accepted.Status };
        return Success();
    }

    /// <summary>Retains the audio effects still owned by the current embed.</summary>
    private sealed record VideoAudioHandoff(IEmbeddedVideoAudio Player, Func<bool> IsCurrent)
    {
        internal List<DeckState> Paused { get; } = [];
        internal bool Released { get; set; }
    }
}
