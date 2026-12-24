namespace BeetsMan.MediaSetup;

/// <summary>One audio format offered by the desktop media worker.</summary>
public sealed record FfmpegAudioFormat(string Muxer, string Container, string Encoder, string Codec,
    string? Setting, int? Minimum, int? Maximum);

/// <summary>The supported combinations shared by runtime admission and Desktop capability reporting.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-runtime-capabilities and ac-wix-ffmpeg share the matching encoder and muxer combinations required for runtime admission.</remarks>
public static class FfmpegAudioFormats
{
    /// <summary>Formats the app can use when the runtime supports the named muxer and encoder.</summary>
    public static IReadOnlyList<FfmpegAudioFormat> Supported { get; } = Array.AsReadOnly<FfmpegAudioFormat>(
    [
        new("flac", "flac", "flac", "flac", "compression", 0, 12),
        new("mp4", "m4a", "aac", "aac", "bitrate-kbps", 64, 320),
        new("mp3", "mp3", "libmp3lame", "mp3", "bitrate-kbps", 64, 320),
        new("opus", "opus", "libopus", "opus", "bitrate-kbps", 32, 320),
        new("wav", "wav", "pcm_s16le", "pcm_s16le", null, null, null)
    ]);

    /// <summary>Returns audio formats for which the executable reports both the named encoder and its muxer.</summary>
    public static IEnumerable<FfmpegAudioFormat> AvailableEncodings(FfmpegCapabilityReport capabilities) =>
        Supported.Where(format => capabilities.Encoders.Contains(format.Encoder, StringComparer.Ordinal)
            && capabilities.Containers.Contains(format.Muxer, StringComparer.Ordinal));
}
