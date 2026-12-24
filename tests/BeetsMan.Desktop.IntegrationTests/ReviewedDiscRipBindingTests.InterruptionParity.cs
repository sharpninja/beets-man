using Xunit;

namespace BeetsMan.Desktop.Tests;

public sealed partial class ReviewedDiscRipBindingTests
{
    /// <summary>Binds the admitted interrupted-rip scenario through both portable drive identities.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind verify private staged audio, explicit subset publication and the prepared native handoff.</remarks>
    [Theory]
    [InlineData("Linux")]
    [InlineData("Windows")]
    public Task RipDiscWithReviewedCompilationTagsInterrupted(string platform) =>
        VerifyInterruptedRipAsync(keepVerified: true, cancel: false, platform);
}
