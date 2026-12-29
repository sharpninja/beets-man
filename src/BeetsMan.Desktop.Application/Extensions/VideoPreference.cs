using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Application.Extensions;

/// <summary>Stores the chosen video and the preference revision of the exact recording.</summary>
/// <remarks>2026-12-29: Preserve preference identity across updates and clears for FR-MUSICVIDEO-001#ac-video-choice.</remarks>
public sealed record VideoPreference(VideoRecordingKey Recording, long Revision, string? VideoId);

/// <summary>Persists local video preferences independently of the queue and media catalog.</summary>
/// <remarks>2026-12-29: Keep video selection local and recording scoped for FR-MUSICVIDEO-001#ac-video-choice.</remarks>
public interface IVideoPreferenceStore
{
    /// <summary>Reads the latest version, including evidence of a previous clear.</summary>
    Task<Outcome<VideoPreference>> ReadVideoPreferenceAsync(VideoRecordingKey recording, CancellationToken token);

    /// <summary>Changes or clears the choice at the revision shown in the chooser.</summary>
    Task<Outcome<VideoPreference>> SaveVideoPreferenceAsync(VideoRecordingKey recording, string? videoId, long expectedRevision,
        CancellationToken token);
}
