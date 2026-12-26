using Xunit;

namespace BeetsMan.Testing;

/// <summary>Checks the same independently read executable pair, source and effects in unit and process-bound runs.</summary>
/// <remarks>
/// 2026-12-13: FR-MEDIAWORKFLOW-001#ac-runtime-capabilities, ac-wix-ffmpeg, TR-MEDIAWORKFLOW-ARCH-001#ac-contract and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind.
/// 2026-12-24: TEST-MEDIAWORKFLOW-001#ac-mock-then-bind preserves the actionable-failure assertion
/// identifier in negative controls and includes the compared failures for diagnosis.
/// </remarks>
internal static class FfmpegPairReadinessAssertions
{
    internal sealed record Pair(string Encoder, string EncoderSha256, string Probe, string ProbeSha256);
    internal sealed record Observation(Pair? Selected, Pair? Before, Pair? After, string? Failure, bool Reused, int Acquisitions);

    internal static void Verify(Pair? expected, Pair? retained, string? failure, bool reused, int acquisitions, Observation actual)
    {
        Assert.True(string.Equals(failure, actual.Failure, StringComparison.Ordinal),
            $"Invalid setup must return the exact actionable failure. Expected: '{failure ?? "<null>"}'. Actual: '{actual.Failure ?? "<null>"}'.");
        Assert.True(actual.Selected == expected, "Readiness must identify the exact executable and probe paths and digests.");
        Assert.True(actual.Before == retained && actual.After == (failure is null && !reused && acquisitions > 0 ? expected : retained),
            "Check both owning files after reuse, rejection, or committed installation.");
        Assert.True(actual.Reused == reused && actual.Acquisitions == acquisitions,
            "Reuse must leave both existing files untouched and avoid acquisition.");
    }
}
