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
    /// <remarks>2026-12-29: Keep an optional display title on the same revision as the exact saved match for FR-MUSICVIDEO-001#ac-video-choice.</remarks>
    public Task<Outcome<VideoPreference>> SaveVideoPreferenceAsync(VideoRecordingKey recording, string? videoId, long expectedRevision,
        CancellationToken token, string? title = null) => OnLaneAsync<VideoPreference>(() => Transact<VideoPreference>(() =>
    {
        if (!ValidVideoRecording(recording) || expectedRevision is < 0 or long.MaxValue ||
            videoId is not null && !VideoCandidate.IsValidId(videoId) ||
            title is not null && (videoId is null || title.Length is 0 or > 256 || title.Any(char.IsControl)))
            return new Outcome<VideoPreference>.Invalid([new("invalid-video-preference")]);
        var key = VideoPreferenceKey(recording);
        var previous = ReadVideoPreference(key, recording);
        if (previous.Revision != expectedRevision)
            return new Outcome<VideoPreference>.Conflict("stale-video-preference", previous.Revision);
        if (string.Equals(previous.VideoId, videoId, StringComparison.Ordinal) &&
            (title is null || string.Equals(previous.Title, title, StringComparison.Ordinal)))
            return new Outcome<VideoPreference>.Success(previous);
        var next = new VideoPreference(recording, expectedRevision + 1, videoId) { Title = title };
        database.GetCollection<BsonDocument>("video_preferences").Upsert(new BsonDocument
        {
            ["_id"] = key, ["revision"] = next.Revision, ["videoId"] = videoId is null ? BsonValue.Null : new BsonValue(videoId),
            ["title"] = title is null ? BsonValue.Null : new BsonValue(title)
        });
        return new Outcome<VideoPreference>.Success(next);
    }, token), token);

    /// <summary>Reads one saved choice while accepting older rows without a title.</summary>
    private VideoPreference ReadVideoPreference(string key, VideoRecordingKey recording)
    {
        var row = database.GetCollection<BsonDocument>("video_preferences").FindById(key);
        return row is null ? new(recording, 0, null) :
            new(recording, row["revision"].AsInt64, row["videoId"].IsString ? row["videoId"].AsString : null)
            { Title = row["title"].IsString ? row["title"].AsString : null };
    }

    /// <summary>Requires the full recording scope for both current and legacy clients.</summary>
    private static bool ValidVideoRecording(VideoRecordingKey recording) =>
        recording.LibraryId != Guid.Empty && recording.CatalogId != Guid.Empty && recording.RecordingId != Guid.Empty;

    /// <summary>Returns the composite collection key for the complete recording scope.</summary>
    /// <remarks>2026-12-29: Prevent same-title and cross-catalog collisions for FR-MUSICVIDEO-001#ac-video-choice.</remarks>
    private static string VideoPreferenceKey(VideoRecordingKey recording) =>
        $"{recording.LibraryId:N}:{recording.CatalogId:N}:{recording.RecordingId:N}";
}
