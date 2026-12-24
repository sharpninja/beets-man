using static BeetsMan.Testing.NativeFfmpegWorkflowScenario;

namespace BeetsMan.Testing;

internal enum MockStagedMediaFault { None, Missing, WrongStream, WrongContainer, LostTag, ChangedCopyPayload, VideoRetained, WrongInputMap, WorkerFailed, WorkerInterrupted }

/// <summary>Supplies the same pre-approved conversion inputs to the mock and file-backed acceptance cases.</summary>
/// <remarks>2026-12-13: TEST-MEDIAWORKFLOW-001#ac-mock-then-bind.</remarks>
internal static class NativeFfmpegCaseInputs
{
    internal static (string Tool, NativeMediaDraft Draft) RejectedCase(string rejected) => rejected switch
    {
        "missing executable" => (MissingTool, AudioDraft()),
        "missing encoder" => (LimitedTool, AudioDraft()),
        "wrong format" => (PrimaryTool, AudioDraft() with { Container = "m4a", Destination = "Intake/Night Drive.m4a" }),
        "invalid compression" => (PrimaryTool, AudioDraft() with { QualityValue = 13 }),
        "quality kind mismatch" => (PrimaryTool, AudioDraft() with { Quality = "bitrate-kbps" }),
        "restricted runtime range" => (LimitedTool, AlternateAudioDraft() with { QualityValue = 256 }),
        "graphics stream" => (PrimaryTool, VideoDraft() with { Stream = 0 }),
        "missing stream" => (PrimaryTool, VideoDraft() with { Stream = 7 }),
        _ => throw new ArgumentOutOfRangeException(nameof(rejected))
    };

    internal static NativeMediaDraft AlternateAudioDraft() => AudioDraft() with
    {
        Destination = "Intake/Night Drive.m4a", Container = "m4a", Encoder = "aac", Quality = "bitrate-kbps", QualityValue = 128
    };
}
