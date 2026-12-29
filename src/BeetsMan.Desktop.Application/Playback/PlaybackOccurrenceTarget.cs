using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Application.Playback;

/// <summary>Lets native output prepare an occurrence with its own explicit album context.</summary>
/// <remarks>2026-12-27: Carry saved album context to native policy selection for FR-TRACKVERSION-001#ac-album-precedence and FR-PLAYBACKPROFILE-001#ac-eq-profiles.</remarks>
public interface IPlaybackOccurrenceTarget
{
    /// <summary>Prepares the exact occurrence input without deriving absent album context.</summary>
    Task<Outcome<DeckState>> PrepareOccurrenceAsync(DeckId deck, Guid track, Guid? albumContext, TimeSpan position,
        TransportStatus status, CancellationToken token);

    /// <summary>Gets the resolved outgoing offset only while the named track still owns the deck.</summary>
    TimeSpan? ReadPreparedCrossfadeOffset(DeckId deck, Guid track);
}

/// <summary>Prepares a verified version while retaining the original occurrence identity in the playback engine.</summary>
/// <remarks>2026-12-27: Apply the selected recording's own playback options for FR-PLAYBACKPROFILE-001#ac-eq-profiles and FR-TRACKVERSION-001#ac-album-precedence.</remarks>
public interface IPlaybackRecordingTarget
{
    /// <summary>Resolves policy and verifies the exact native recording again before opening the media stream.</summary>
    Task<Outcome<DeckState>> PrepareRecordingAsync(DeckId deck, QueueEntry occurrence, RecordingVersionCandidate recording,
        TimeSpan position, TransportStatus status, CancellationToken token);
}

/// <summary>Prepares a native optical stream in the shared playback mixer.</summary>
/// <remarks>2026-12-29: Keep audio CD playback independent of catalog files for FR-PLAYQUEUE-001#ac-cd-album-mode.</remarks>
public interface IOpticalPlaybackTarget
{
    /// <summary>Prepares the exact track and takes stream ownership on success.</summary>
    Task<Outcome<DeckState>> PrepareOpticalAsync(DeckId deck, Guid track, Stream stream, TimeSpan position,
        TransportStatus status, CancellationToken token);
}
