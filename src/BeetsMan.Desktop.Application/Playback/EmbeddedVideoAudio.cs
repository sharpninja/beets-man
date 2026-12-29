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

/// <summary>Retains an attached player silently while a replacement is being verified.</summary>
/// <remarks>2026-12-29: Transfer video audio without replaying the local deck for TEST-MUSICVIDEO-001#ac-silence-during-video-replacement.</remarks>
public interface ISuspendableEmbeddedVideoAudio : IEmbeddedVideoAudio
{
    /// <summary>Confirms the attached player's audio is silent without discarding its identity.</summary>
    Task<Outcome<bool>> SuspendAsync(CancellationToken token);

    /// <summary>Confirms the same attached player resumed after its replacement failed.</summary>
    Task<Outcome<bool>> ResumeAsync(CancellationToken token);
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

    /// <summary>Replaces one exact embed while preserving the local decks and the recoverable prior player.</summary>
    /// <remarks>2026-12-29: Confirm prior silence before preview and preserve the audio authority on failed replacement for TEST-MUSICVIDEO-001#ac-silence-during-video-replacement.</remarks>
    public Task<Outcome<PlaybackState>> ReplaceVideoAudioAsync(VideoLookupSubject subject, long expectedRevision, Guid previousAttempt,
        IEmbeddedVideoAudio replacement, Func<bool> isCurrent, CancellationToken token) => RunAsync(subject.SessionId, async ct =>
    {
        if (videoAudio is not { Player: ISuspendableEmbeddedVideoAudio previous, Released: false, Replacement: null } handoff ||
            previous.AttemptId != previousAttempt || replacement.AttemptId == Guid.Empty || replacement.AttemptId == previousAttempt ||
            expectedRevision != state.Revision || !MatchesVideoRecording(subject) || !handoff.IsCurrent() || !isCurrent())
            return Conflict("stale-video-replacement", state.Revision);
        var suspended = await previous.SuspendAsync(CancellationToken.None).ConfigureAwait(false);
        if (suspended is not Outcome<bool>.Success { Value: true })
            return VideoFailure(suspended, "video-suspend-unconfirmed");

        handoff.Replacement = replacement;
        try
        {
            if (ct.IsCancellationRequested || !isCurrent())
                return await RecoverVideoReplacementAsync(handoff, previous, Conflict("stale-video-attempt", state.Revision)).ConfigureAwait(false);
            var started = await replacement.StartAsync(ct).ConfigureAwait(false);
            if (started is not Outcome<bool>.Success { Value: true })
                return await RecoverVideoReplacementAsync(handoff, previous, VideoFailure(started, "video-start-unconfirmed")).ConfigureAwait(false);
            if (ct.IsCancellationRequested || !isCurrent())
                return await RecoverVideoReplacementAsync(handoff, previous, Conflict("stale-video-attempt", state.Revision)).ConfigureAwait(false);

            var stopped = await previous.StopAsync(CancellationToken.None).ConfigureAwait(false);
            if (stopped is not Outcome<bool>.Success { Value: true })
                return await RecoverVideoReplacementAsync(handoff, previous, VideoFailure(stopped, "video-stop-unconfirmed")).ConfigureAwait(false);
            var accepted = new VideoAudioHandoff(replacement, isCurrent);
            accepted.Paused.AddRange(handoff.Paused);
            videoAudio = accepted;
            return Success();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return await RecoverVideoReplacementAsync(handoff, previous, new Outcome<PlaybackState>.Cancelled()).ConfigureAwait(false);
        }
    }, token);

    /// <summary>Stops the unaccepted replacement before restoring the retained embed or local audio.</summary>
    private async Task<Outcome<PlaybackState>> RecoverVideoReplacementAsync(VideoAudioHandoff handoff, ISuspendableEmbeddedVideoAudio previous,
        Outcome<PlaybackState> failure)
    {
        var stopped = await StopVideoReplacementAsync(handoff).ConfigureAwait(false);
        if (stopped is not Outcome<PlaybackState>.Success)
            return stopped;
        if (handoff.IsCurrent() && await previous.ResumeAsync(CancellationToken.None).ConfigureAwait(false) is Outcome<bool>.Success { Value: true })
            return failure;
        var released = await ReleaseVideoAudioAsync(resume: true).ConfigureAwait(false);
        return released is Outcome<PlaybackState>.Success ? failure : released;
    }

    /// <summary>Confirms that an unaccepted replacement can no longer produce audio.</summary>
    private async Task<Outcome<PlaybackState>> StopVideoReplacementAsync(VideoAudioHandoff handoff)
    {
        if (handoff.Replacement is not { } replacement)
            return Success();
        var stopped = await replacement.StopAsync(CancellationToken.None).ConfigureAwait(false);
        if (stopped is not Outcome<bool>.Success { Value: true })
            return VideoFailure(stopped, "video-stop-unconfirmed");
        handoff.Replacement = null;
        return Success();
    }

    /// <summary>Preserves an embed failure code and rejects an unconfirmed acknowledgement.</summary>
    private Outcome<PlaybackState> VideoFailure(Outcome<bool> outcome, string unconfirmed) =>
        outcome is Outcome<bool>.Success ? Invalid(unconfirmed) : CopyFailure(outcome);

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
        var pending = await StopVideoReplacementAsync(handoff).ConfigureAwait(false);
        if (pending is not Outcome<PlaybackState>.Success)
            return pending;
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
        internal IEmbeddedVideoAudio? Replacement { get; set; }
    }
}
