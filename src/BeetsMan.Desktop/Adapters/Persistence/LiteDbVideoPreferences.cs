using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Extensions;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Stores local video choices separately from the listening and catalog records.</summary>
/// <remarks>2026-12-29: Use exact native identity and a revisioned clear for FR-MUSICVIDEO-001#ac-video-choice.</remarks>
public sealed partial class LiteDbDesktopPlaylistStore : IVideoPreferenceStore
{
    /// <inheritdoc />
    public Task<Outcome<VideoPreference>> ReadVideoPreferenceAsync(VideoRecordingKey recording, CancellationToken token) =>
        OnLaneAsync<VideoPreference>(() => ValidVideoRecording(recording)
            ? new Outcome<VideoPreference>.Success(ReadVideoPreference(VideoPreferenceKey(recording), recording))
            : new Outcome<VideoPreference>.Invalid([new("invalid-video-recording")]), token);

    /// <inheritdoc />
    public Task<Outcome<VideoPreference>> SaveVideoPreferenceAsync(VideoRecordingKey recording, string? videoId, long expectedRevision,
        CancellationToken token) => OnLaneAsync<VideoPreference>(() => Transact<VideoPreference>(() =>
    {
        if (!ValidVideoRecording(recording) || expectedRevision is < 0 or long.MaxValue ||
            videoId is not null && !VideoCandidate.IsValidId(videoId))
            return new Outcome<VideoPreference>.Invalid([new("invalid-video-preference")]);
        var key = VideoPreferenceKey(recording);
        var previous = ReadVideoPreference(key, recording);
        if (previous.Revision != expectedRevision)
            return new Outcome<VideoPreference>.Conflict("stale-video-preference", previous.Revision);
        if (string.Equals(previous.VideoId, videoId, StringComparison.Ordinal))
            return new Outcome<VideoPreference>.Success(previous);
        var next = new VideoPreference(recording, expectedRevision + 1, videoId);
        database.GetCollection<BsonDocument>("video_preferences").Upsert(new BsonDocument
        {
            ["_id"] = key, ["revision"] = next.Revision, ["videoId"] = videoId is null ? BsonValue.Null : new BsonValue(videoId)
        });
        return new Outcome<VideoPreference>.Success(next);
    }, token), token);

    /// <summary>Reads a single choice without consulting display names or playback queues.</summary>
    private VideoPreference ReadVideoPreference(string key, VideoRecordingKey recording)
    {
        var row = database.GetCollection<BsonDocument>("video_preferences").FindById(key);
        return row is null ? new(recording, 0, null) :
            new(recording, row["revision"].AsInt64, row["videoId"].IsString ? row["videoId"].AsString : null);
    }

    /// <summary>Requires the full recording scope for both current and legacy clients.</summary>
    private static bool ValidVideoRecording(VideoRecordingKey recording) =>
        recording.LibraryId != Guid.Empty && recording.CatalogId != Guid.Empty && recording.RecordingId != Guid.Empty;

    /// <summary>Returns the composite collection key for the complete recording scope.</summary>
    /// <remarks>2026-12-29: Prevent same-title and cross-catalog collisions for FR-MUSICVIDEO-001#ac-video-choice.</remarks>
    private static string VideoPreferenceKey(VideoRecordingKey recording) =>
        $"{recording.LibraryId:N}:{recording.CatalogId:N}:{recording.RecordingId:N}";
}
