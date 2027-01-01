using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Recognizes when the native Settings client reaches the requested viewport.</summary>
/// <remarks>2027-01-01: Reject incomplete or stale native resize observations for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
internal static class NativeSettingsViewportAssertions
{
    /// <summary>Compares both observed dimensions using the native Settings viewport tolerance.</summary>
    internal static bool Matches(int requestedWidth, int requestedHeight, double clientWidth, double clientHeight) =>
        Math.Abs(clientWidth - requestedWidth) < 0.5 && Math.Abs(clientHeight - requestedHeight) < 0.5;
}

/// <summary>Verifies the native Settings resize oracle with independent viewport observations.</summary>
/// <remarks>2027-01-01: Cover both accepted viewports and stale, partial, and out-of-tolerance results for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
public sealed class NativeSettingsViewportAssertionsTests
{
    /// <summary>Checks that representative successful observations and rejected intermediate states are distinguishable.</summary>
    [Theory]
    [InlineData(1280, 800, 1280, 800, true)]
    [InlineData(700, 480, 700, 480, true)]
    [InlineData(700, 480, 700.25, 479.75, true)]
    [InlineData(1280, 800, 700, 480, false)]
    [InlineData(1280, 800, 1280, 480, false)]
    [InlineData(1280, 800, 700, 800, false)]
    [InlineData(700, 480, 699.5, 480, false)]
    [InlineData(700, 480, 700, 480.5, false)]
    public void DistinguishesSettledAndIntermediateSizes(
        int requestedWidth, int requestedHeight, double clientWidth, double clientHeight, bool expected)
    {
        Assert.Equal(expected, NativeSettingsViewportAssertions.Matches(requestedWidth, requestedHeight, clientWidth, clientHeight));
    }
}
