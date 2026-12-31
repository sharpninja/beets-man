using Xunit;

namespace BeetsMan.Testing;

/// <summary>Checks the Manual queue caption and explicit checked-occurrence playback in mock and mounted cases.</summary>
/// <remarks>2026-12-29: Bind the queue-manual storyboard to FR-PLAYQUEUE-001#ac-checked-occurrence and ac-mode-order.</remarks>
internal static class ManualQueueScreenAssertions
{
    /// <summary>Captures the queue labels, action availability, and transport effects around an explicit start.</summary>
    /// <remarks>2026-12-29: Observe the Manual queue interaction for TEST-PLAYQUEUE-001#ac-mock-then-bind.</remarks>
    internal sealed record Observation(string ModeLabel, string ActionLabel, bool ActionVisible, bool EnabledBeforeRecheck,
        bool EnabledAfterRecheck, int StartsBeforeClick, int StartsAfterClick, string? ActiveOccurrence);

    /// <summary>Requires the explicit action to start only the rechecked occurrence in the unchanged order.</summary>
    /// <remarks>2026-12-29: Keep media stopped through the recheck for TEST-PLAYQUEUE-001#ac-mock-then-bind.</remarks>
    internal static void Verify(Observation actual, string expectedOccurrence)
    {
        Assert.StartsWith("Manual queue", actual.ModeLabel, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Play checked", actual.ActionLabel);
        Assert.True(actual.ActionVisible);
        Assert.False(actual.EnabledBeforeRecheck);
        Assert.True(actual.EnabledAfterRecheck);
        Assert.Equal(0, actual.StartsBeforeClick);
        Assert.Equal(1, actual.StartsAfterClick);
        Assert.Equal(expectedOccurrence, actual.ActiveOccurrence);
    }
}
