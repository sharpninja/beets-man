using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.ReviewedDiscRipRecoveryAssertions;

namespace BeetsMan.Desktop.Tests;

public sealed partial class ReviewedDiscRipRecoveryMockTests
{
    /// <summary>Follows actual optical reads, verified staged PCM and tags, and worker lifetime across outcome paths.</summary>
    [Theory]
    [InlineData("success", "verified", true, true)]
    [InlineData("interrupt", "interrupted", true, true)]
    [InlineData("wrong-audio", "staged-output-does-not-match-review", true, false)]
    [InlineData("wrong-tags", "staged-output-does-not-match-review", true, false)]
    [InlineData("missing-disc", "disc-unavailable", false, false)]
    public void OpticalProgressFollowsVerifiedReadback(string scenario, string terminal, bool encoder, bool track) =>
        CheckProgress(ObserveFailure(scenario, ""), terminal, encoder, track);

    [Theory]
    [InlineData("success", "verified", true, "early-progress", "Verified track progress must follow independent staged PCM and tag readback")]
    [InlineData("interrupt", "interrupted", true, "early-progress", "Verified track progress must follow independent staged PCM and tag readback")]
    [InlineData("wrong-tags", "staged-output-does-not-match-review", false, "early-progress", "Verified track progress must follow independent staged PCM and tag readback")]
    [InlineData("success", "verified", true, "progress-after-terminal", "do not publish progress after it")]
    [InlineData("interrupt", "interrupted", true, "progress-after-terminal", "do not publish progress after it")]
    [InlineData("wrong-audio", "staged-output-does-not-match-review", false, "progress-after-terminal", "do not publish progress after it")]
    [InlineData("success", "verified", true, "encoder-undisposed", "Dispose every acquired optical and encoder port exactly once")]
    [InlineData("success", "verified", true, "optical-double-dispose", "Dispose every acquired optical and encoder port exactly once at its call boundary")]
    [InlineData("success", "verified", true, "encoder-double-dispose", "Dispose every acquired optical and encoder port exactly once at its call boundary")]
    [InlineData("interrupt", "interrupted", true, "optical-double-dispose", "Dispose every acquired optical and encoder port exactly once")]
    [InlineData("interrupt", "interrupted", true, "encoder-double-dispose", "Dispose every acquired optical and encoder port exactly once at its call boundary")]
    [InlineData("wrong-audio", "staged-output-does-not-match-review", false, "optical-undisposed", "Dispose every acquired optical and encoder port exactly once")]
    [InlineData("wrong-audio", "staged-output-does-not-match-review", false, "optical-double-dispose", "Dispose every acquired optical and encoder port exactly once at its call boundary")]
    [InlineData("wrong-tags", "staged-output-does-not-match-review", false, "encoder-double-dispose", "Dispose every acquired optical and encoder port exactly once")]
    [InlineData("success", "verified", true, "encoder-dispose-before-readback", "Read, verify and dispose while the corresponding worker ports are owned")]
    [InlineData("interrupt", "interrupted", true, "read-wrong-disc", "Read exact approved disc sectors through the acquired optical port")]
    /// <summary>Rejects misordered progress, wrong reads, and duplicate cleanup invocation.</summary>
    /// <remarks>2026-12-12. Task 4 F04 and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind.
    /// The duplicate controls call a previously released port again on success, failure and interruption.</remarks>
    public void OpticalProgressFollowsVerifiedReadbackRejectsWrongLifetime(
        string scenario, string terminal, bool track, string fault, string reason)
    {
        var observed = ObserveFailure(scenario, fault);
        Assert.Contains(reason, Assert.ThrowsAny<XunitException>(() => CheckProgress(observed, terminal, true, track)).Message,
            StringComparison.Ordinal);
    }

    /// <summary>Proves duplicate calls are visible even when the disc is unavailable before a read or encoder acquisition.</summary>
    [Fact]
    public void DiscUnavailableRejectsSecondOpticalDispose() =>
        CheckOpticalOnlyDuplicate("missing-disc", "disc-unavailable");

    /// <summary>Applies the same check to the existing out-of-scope read that stops before encoder acquisition.</summary>
    [Fact]
    public void OutOfScopeOpticalReadRejectsSecondOpticalDispose() =>
        CheckOpticalOnlyDuplicate("unsafe-range", "optical-read-out-of-scope");

    private static void CheckOpticalOnlyDuplicate(string scenario, string terminal)
    {
        var normal = ObserveFailure(scenario, "");
        CheckProgress(normal, terminal, encoder: false, track: false);
        var duplicate = ObserveFailure(scenario, "optical-double-dispose");
        Assert.Equal(normal.ActualCode, duplicate.ActualCode);
        Assert.Equal(normal.Calls, duplicate.Calls);
        Assert.Equal(normal.OpticalReads, duplicate.OpticalReads);
        Assert.Empty(duplicate.StagedReads);
        Assert.Empty(duplicate.Published);
        Assert.Empty(duplicate.Imported);
        Assert.Equal(["optical"], normal.DisposalCalls);
        Assert.Equal(["optical", "optical"], duplicate.DisposalCalls);
        var rejection = Assert.ThrowsAny<XunitException>(() => CheckProgress(duplicate, terminal, encoder: false, track: false));
        Assert.Contains(DisposeInvocationCount, rejection.Message, StringComparison.Ordinal);
    }

    private static void CheckProgress(Failure evidence, string terminal, bool encoder, bool track) =>
        VerifyLifetime(evidence, terminal, encoder, track, First, Digest(Pcm), Digest([Pcm[0]]));
}
