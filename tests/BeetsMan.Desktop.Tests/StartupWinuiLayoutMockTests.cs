using Xunit;
using Xunit.Sdk;
using Contract = BeetsMan.Desktop.Tests.StartupWinuiLayoutAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Proves the corrective startup assertions against independent good and deliberately defective observations.</summary>
/// <remarks>2026-11-28: Pin the SCR01 and SCR02 minimum-size checks for TEST-STARTUP-001 and TEST-CONFIG-002.</remarks>
public sealed class StartupWinuiLayoutMockTests
{
    /// <summary>Rejects mismatched startup actions, clipped bounds and insufficient contrast.</summary>
    /// <remarks>2026-11-28: Use the SCR01 and SCR02 labels and test swapped names for TEST-STARTUP-001 and TEST-CONFIG-002.</remarks>
    [Theory]
    [InlineData("SCR01.C01", "Use defaults", "Choose locations", 570, 395, 102, 38)]
    [InlineData("SCR01.C02", "Choose locations", "Browse", 430, 395, 130, 38)]
    [InlineData("SCR02.C01", "Retry", "Open configuration", 589, 341, 50, 36)]
    [InlineData("SCR02.C02", "Open configuration", "Retry", 528, 341, 50, 36)]
    public void MinimumSizeActionsRejectMismatchedNamesClippingAndUnreadableStates(
        string id, string label, string wrongLabel, int x, int y, int width, int height)
    {
        var correct = new Contract.Action(id, label, x, y, width, height, 6.5, 7.8, 9.2);
        Contract.VerifyAction(correct);
        Reject(correct with { Name = "" });
        Reject(correct with { Name = wrongLabel });
        Reject(correct with { Id = "Startup.Unknown" });
        Reject(correct with { X = -1 });
        Reject(correct with { Y = -1 });
        Reject(correct with { X = 699 });
        Reject(correct with { Y = 479 });
        Reject(correct with { Width = 0 });
        Reject(correct with { Normal = 4.4 });
        Reject(correct with { Hover = 4.4 });
        Reject(correct with { Pressed = 4.4 });

        static void Reject(Contract.Action action) =>
            Assert.ThrowsAny<XunitException>(() => Contract.VerifyAction(action));
    }

    [Fact]
    public void RepairModalRejectsLostFocusAndInvalidRecovery()
    {
        var correct = new Contract.RepairState(true, false, true, true, false);
        Contract.VerifyRepair(correct);
        Reject(correct with { LocationInsideDialog = false });
        Reject(correct with { SetupEnabled = true });
        Reject(correct with { RetryFocused = false });
        Reject(correct with { VisibleAfterInvalidRetry = false });
        Reject(correct with { OpenedWorkspaceAfterInvalidRetry = true });

        static void Reject(Contract.RepairState state) =>
            Assert.ThrowsAny<XunitException>(() => Contract.VerifyRepair(state));
    }
}
