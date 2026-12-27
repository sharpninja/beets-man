namespace BeetsMan.Desktop.Application.Playback;

/// <summary>Contains integrated loudness and the true peak of one decoded audio input.</summary>
/// <remarks>2026-12-27: Use measured source headroom for FR-PLAYBACKPROFILE-001#ac-loudness.</remarks>
public sealed record PlaybackLoudnessMeasurement(double IntegratedLufs, double TruePeakDb);

/// <summary>Measures the exact local media off the mixer callback.</summary>
/// <remarks>2026-12-27: Keep media inspection on the control path for TR-PLAYBACKPROFILE-ARCH-001#ac-contract.</remarks>
public interface IPlaybackLoudnessAnalyzer
{
    /// <summary>Returns a measurement when the media and the validated decoder are available.</summary>
    Task<PlaybackLoudnessMeasurement?> MeasureAsync(string path, CancellationToken token);
}
