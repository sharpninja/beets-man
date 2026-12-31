using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Checks the visible First Run and Configuration Repair contract at the minimum client size.</summary>
/// <remarks>2026-11-28: Share the independent and mounted screen observations for TEST-STARTUP-001 and TEST-CONFIG-002.</remarks>
internal static class StartupWinuiLayoutAssertions
{
    internal sealed record Action(string Id, string? Name, double X, double Y, double Width, double Height,
        double Normal, double Hover, double Pressed);

    internal sealed record RepairState(bool LocationInsideDialog, bool SetupEnabled, bool RetryFocused,
        bool VisibleAfterInvalidRetry, bool OpenedWorkspaceAfterInvalidRetry);

    /// <summary>Checks the visible picker and usable path editor in a first-run storage row.</summary>
    /// <remarks>2026-12-29: Check the first-run location controls for TEST-CONFIG-002#ac-initial-storage-folder-picker-regression.</remarks>
    internal static void VerifyStorageRow(bool pickerVisible, bool pickerEnabled, double inputWidth,
        double inputRight, double pickerLeft, double lastActionRight, double rowWidth, double scrollClearance)
    {
        Assert.True(pickerVisible && pickerEnabled, "The first-run folder picker must be available.");
        Assert.True(inputWidth >= 120, $"The storage path needs a usable editor. Actual width {inputWidth}.");
        Assert.InRange(pickerLeft - inputRight, 0, 18);
        Assert.InRange(rowWidth - lastActionRight, -2, 2);
        Assert.True(scrollClearance >= 15, $"The picker must clear the scrollbar. Actual clearance {scrollClearance}.");
    }

    /// <summary>Requires selection to affect only the draft, with explicit approval for a missing database.</summary>
    /// <remarks>2026-12-29: Observe accepted and canceled picks for TEST-CONFIG-002#ac-initial-storage-folder-picker-regression.</remarks>
    internal static void VerifyStorageSelection(string expectedDatabase, string expectedMusic, string actualDatabase,
        string actualMusic, bool expectEditing, bool editing, bool configurationSaved)
    {
        Assert.Equal(expectedDatabase, actualDatabase);
        Assert.Equal(expectedMusic, actualMusic);
        Assert.Equal(expectEditing, editing);
        Assert.False(configurationSaved, "A picker cannot save the configuration.");
    }

    /// <summary>Requires the documented action name and a readable action inside the client area.</summary>
    /// <remarks>2026-11-28: Match SCR01 and SCR02 action IDs to their accessible names for TEST-STARTUP-001 and TEST-CONFIG-002.</remarks>
    internal static void VerifyAction(Action action)
    {
        var expectedName = action.Id switch
        {
            "SCR01.C01" => "Use defaults",
            "SCR01.C02" => "Choose locations",
            "SCR02.C01" => "Retry",
            "SCR02.C02" => "Open configuration",
            _ => null
        };
        Assert.True(expectedName is not null, $"Unknown startup action ID {action.Id}.");
        Assert.Equal(expectedName, action.Name);
        Assert.True(action.Width > 0 && action.Height > 0 && action.X >= 0 && action.Y >= 0 &&
            action.X + action.Width <= 700.5 && action.Y + action.Height <= 480.5,
            $"The {action.Id} action must fit inside the 700 × 480 client area.");
        Assert.True(action.Normal >= 4.5, "Button content requires 4.5:1 contrast in the normal state.");
        Assert.True(action.Hover >= 4.5, "Button content requires 4.5:1 contrast in the pointerover state.");
        Assert.True(action.Pressed >= 4.5, "Button content requires 4.5:1 contrast in the pressed state.");
    }

    /// <summary>Requires the modal to own its error location and keep repair open after an invalid retry.</summary>
    internal static void VerifyRepair(RepairState state)
    {
        Assert.True(state.LocationInsideDialog, "The parse location must be inside the repair dialog.");
        Assert.False(state.SetupEnabled, "Setup must be disabled behind the repair dialog.");
        Assert.True(state.RetryFocused, "Retry must receive the initial dialog focus.");
        Assert.True(state.VisibleAfterInvalidRetry, "An invalid retry must keep the repair dialog visible.");
        Assert.False(state.OpenedWorkspaceAfterInvalidRetry, "An invalid retry must leave the workspace unopened.");
    }
}
