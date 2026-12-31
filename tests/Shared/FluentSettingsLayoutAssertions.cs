using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Checks the observable adaptive navigation and card layout contract.</summary>
/// <remarks>2026-11-28: Share the independent and mounted observations for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
internal static class FluentSettingsLayoutAssertions
{
    /// <summary>Checks the actual surfaces of rows in their displayed order.</summary>
    /// <remarks>2026-12-29: Verify theme-aware and recycled row parity for TEST-DESKTOPSTYLE-001#ac-layout-and-recycling.</remarks>
    internal static void VerifyAlternatingRows<T>(IReadOnlyList<T> surfaces, T normal, T alternate, int firstIndex = 0)
    {
        Assert.NotEqual(normal, alternate);
        Assert.True(surfaces.Count >= 2, "Observe at least two adjacent rows.");
        for (var index = 0; index < surfaces.Count; index++)
            Assert.Equal((firstIndex + index) % 2 == 0 ? normal : alternate, surfaces[index]);
    }

    /// <summary>Checks that the input fills its slot and that editable path inputs expose a browse action.</summary>
    /// <remarks>2026-12-29: Verify usable Settings width and path actions for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    internal static void VerifyInputRow(double available, double occupied, bool pathInput, bool browseVisible)
    {
        Assert.True(available > 0 && Math.Abs(available - occupied) <= 2, "The input row must fill its available width.");
        Assert.True(!pathInput || browseVisible, "An editable path must have a visible browse action.");
    }

    /// <summary>Checks the space consumed by the label and the editor in either card layout.</summary>
    /// <remarks>2026-12-29: Reject an oversized label slot or a shrunken editor for TEST-SETTINGS-002#ac-settings-field-layout-regression.</remarks>
    internal static void VerifyEditorBetweenEdges(double rowWidth, double labelRight, double editorLeft,
        double editorRight, bool stacked)
    {
        VerifyRightAligned(rowWidth, editorLeft, editorRight, "Text editor");
        if (stacked)
            Assert.InRange(editorLeft, -2, 2);
        else
            Assert.InRange(editorLeft - labelRight, 0, 18);
    }

    /// <summary>Checks that a Settings action slot ends at the row's inner right edge.</summary>
    /// <remarks>2026-12-29: Check wide and stacked rows for TEST-SETTINGS-002#ac-settings-right-control-alignment-regression.</remarks>
    internal static void VerifyRightAligned(double rowWidth, double left, double right, string control)
    {
        Assert.True(left >= -2 && right > left && Math.Abs(rowWidth - right) <= 2,
            $"{control} must align with the Settings row's right edge. Row width {rowWidth}, control bounds {left} to {right}.");
    }

    /// <summary>Checks that effective storage paths are absent from the Settings card list.</summary>
    /// <remarks>2026-12-29: Keep effective paths in Diagnostics for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    internal static void VerifyReadOnlyStorageIsAbsent(IEnumerable<string?> automationIds)
    {
        Assert.DoesNotContain(automationIds, id =>
            id is "Settings.Library.MusicRoot" or "Settings.Library.MusicRootCard" or "Settings.Library.Catalog" or "Settings.Library.CatalogCard");
    }

    internal static IReadOnlyList<Route> Routes { get; } =
    [
        new("Library", "SCR29.C02", "Library settings"),
        new("Playback", "Settings.Playback.Resume"),
        new("Appearance", "Settings.Appearance.Theme"),
        new("Notifications", "Settings.Notifications.SyncCompleted"),
        new("Shortcuts", "Shortcuts.Scope"),
        new("Plugins", "SCR22.C01"),
        new("Diagnostics", "Diagnostics.Category")
    ];

    internal sealed record Route(string Category, string PrimaryControl, string? PageHeading = null)
    {
        internal string AutomationId => $"Settings.{Category}";
    }

    internal sealed record Observation(string[] MenuOrder, bool ToggleVisible, bool MenuVisibleAfterSelection,
        string ActiveHeading, bool HeadingFocused, bool DarkTheme, bool PrimaryControlEnabled,
        double PrimaryControlWidth, double WidthInsideScrollColumn);

    /// <summary>Describes the accepted preference, its draft, and the padding the current density actually renders.</summary>
    /// <remarks>2026-11-28: Observe each Appearance transition for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    internal sealed record DensityState(string Accepted, string? Draft, long Revision, double CardPadding, bool ApplyEnabled);

    /// <summary>Records the layout, rebased draft and current viewport feedback after a rejected Appearance save.</summary>
    /// <remarks>2026-11-28: Check failure and explicit retry for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    internal sealed record DensityConflict(DensityState State, long DraftRevision, string? Code, string? Feedback,
        double FeedbackHeight, double VisibleHeight, bool ThemePreserved);

    /// <summary>Describes clipping and scroll position before and after bringing an action into view.</summary>
    /// <remarks>2026-11-28: Prove vertical reach for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    internal sealed record VerticalAccess(double Height, double VisibleBefore, double VisibleAfter, double OffsetBefore, double OffsetAfter);

    /// <summary>Describes the reviewed reset and the state that remains when the operator dismisses it.</summary>
    /// <remarks>2026-11-28: Check reset dismissal for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    internal sealed record ResetReview(bool Visible, bool CancelFocused, bool NavigationAvailable, string? ReviewedDensity);

    /// <summary>Requires the newly mounted import override review to focus its own enabled Cancel action.</summary>
    /// <remarks>2026-12-12: Bind the pre-resize keyboard target to the rendered review for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    internal static void VerifyImportReviewInitialFocus(bool reviewVisible, bool cancelEnabled, string? focusedAction)
    {
        Assert.True(reviewVisible);
        Assert.True(cancelEnabled);
        Assert.Equal("Settings.Library.Native.Cancel", focusedAction);
    }

    /// <summary>Records the target and focus produced by selecting a shortcut row and starting capture.</summary>
    /// <remarks>2026-11-28: Check the shortcut table's actual row action for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    internal sealed record ShortcutSelection(string? Gesture, bool ReassignInitiallyEnabled, string? CaptureAction,
        string? CaptureScope, bool CaptureFocused, bool CaptureClosedByReselection);

    /// <summary>Records the selected package before and after reviewing its local trust.</summary>
    /// <remarks>2026-11-28: Check the version identity and cancellation for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    internal sealed record PackageSelection(string? First, string? Second, string? Reviewed, bool EnableAvailable,
        bool ReviewDismissed, string? TrustAfterDismissal);

    /// <summary>Records category filtering, row details and the effects of clearing a filter.</summary>
    /// <remarks>2026-11-28: Check the diagnostics table's actual data actions for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    internal sealed record DiagnosticsSelection(string? Filter, string[] FilteredEventCodes, string? Detail,
        string? FilterAfterClear, int EventCountBeforeFilter, int EventCountAfterClear);

    /// <summary>Requires the selected page to retain focus and expose its primary control within the scroll column.</summary>
    /// <remarks>2026-12-05: TEST-SETTINGS-002#ac-fluent-settings-desktop also verifies resized geometry while the Library review owns focus.</remarks>
    internal static void Verify(int width, Route route, bool dark, bool connectedOperator, Observation observed, bool requireHeadingFocus = true)
    {
        var compact = width < 1008;
        Assert.Equal(Routes.Select(static item => item.AutomationId), observed.MenuOrder);
        Assert.Equal(compact, observed.ToggleVisible);
        Assert.Equal(!compact, observed.MenuVisibleAfterSelection);
        Assert.Equal(route.PageHeading ?? route.Category, observed.ActiveHeading);
        if (requireHeadingFocus)
        {
            Assert.True(observed.HeadingFocused, $"The {route.Category} heading must receive focus.");
        }
        Assert.Equal(dark, observed.DarkTheme);
        Assert.Equal(route.Category is not "Library" || connectedOperator, observed.PrimaryControlEnabled);
        Assert.True(observed.PrimaryControlWidth > 0 &&
            observed.WidthInsideScrollColumn >= observed.PrimaryControlWidth - 0.5,
            $"The primary {route.Category} control must fit horizontally in the scroll column.");
    }

    /// <summary>Requires staging to preserve the applied layout and Apply to publish the new density.</summary>
    /// <remarks>2026-11-28: Separate the displayed draft, persisted revision and rendered layout for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    internal static void VerifyDensityApply(DensityState initial, DensityState staged, DensityState applied)
    {
        Assert.Equal("normal", initial.Accepted);
        Assert.Null(initial.Draft);
        Assert.False(initial.ApplyEnabled);
        Assert.True(initial.CardPadding > 0);
        Assert.Equal(initial with { Draft = "spacious", ApplyEnabled = true }, staged);

        Assert.Equal("spacious", applied.Accepted);
        Assert.Null(applied.Draft);
        Assert.False(applied.ApplyEnabled);
        Assert.True(applied.Revision > initial.Revision, "Apply must advance the local preference revision.");
        Assert.Equal(initial.CardPadding * 1.25, applied.CardPadding, precision: 2);
    }

    /// <summary>Requires the failed write to preserve the draft and layout and visibly explain how to retry.</summary>
    /// <remarks>2026-11-28: Reject feedback that requires scrolling away from Apply for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    internal static void VerifyDensityConflict(DensityState staged, DensityConflict conflict, bool feedbackAfterRetry)
    {
        Assert.Equal(staged, conflict.State);
        Assert.True(conflict.DraftRevision > staged.Revision, "Retry needs the updated Appearance revision.");
        Assert.Equal("stale-local-preferences", conflict.Code);
        Assert.True(conflict.FeedbackHeight > 0 && conflict.VisibleHeight >= conflict.FeedbackHeight - 0.5,
            $"The failure must be visible immediately after Apply. Height: {conflict.FeedbackHeight}. Visible: {conflict.VisibleHeight}.");
        Assert.Equal("Appearance settings changed. Review them, then select Apply again.", conflict.Feedback);
        Assert.True(conflict.ThemePreserved);
        Assert.False(feedbackAfterRetry);
    }

    /// <summary>Requires a full-height target to be reachable through the vertical viewport.</summary>
    /// <remarks>2026-11-28: Reject clipped scroll results for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    internal static void VerifyVerticalAccess(VerticalAccess observed)
    {
        Assert.True(observed.Height > 0, "The scroll target must have a rendered height.");
        Assert.InRange(observed.VisibleBefore, 0, observed.Height + 0.5);
        Assert.InRange(observed.VisibleAfter, observed.Height - 0.5, observed.Height + 0.5);
        if (observed.VisibleBefore < observed.Height - 0.5)
            Assert.True(observed.OffsetAfter > observed.OffsetBefore, "A target below the fold must scroll into view.");
    }

    /// <summary>Requires the displayed reset to be dismissible without writing a preference.</summary>
    /// <remarks>2026-11-28: Compare the exact applied state before and after cancel for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    internal static void VerifyResetCancel(DensityState applied, ResetReview open, ResetReview dismissed, DensityState afterCancel)
    {
        Assert.Equal(new ResetReview(true, true, false, "normal"), open);
        Assert.Equal(new ResetReview(false, false, true, null), dismissed);
        Assert.Equal(applied, afterCancel);
    }

    /// <summary>Requires the selected Play or pause row to open and dismiss its own capture.</summary>
    /// <remarks>2026-11-28: Pin the command and scope to the selected row for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    internal static void VerifyShortcutSelection(ShortcutSelection observed) =>
        Assert.Equal(new ShortcutSelection("Space", false, "playback.play-pause", "player", true, true), observed);

    /// <summary>Requires the highlighted package and reviewed version to match the row selection.</summary>
    /// <remarks>2026-11-28: Keep review cancellation free of trust changes for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    internal static void VerifyPackageSelection(PackageSelection observed) =>
        Assert.Equal(new PackageSelection("Listening Notes · 1.0.0", "Listening Notes · 1.1.0",
            "example.visualizer · Version 1.1.0", false, true, "Awaiting local trust"), observed);

    /// <summary>Requires the filtered event to drive the details and the clear action to restore other rows.</summary>
    /// <remarks>2026-11-28: Pin the fixture marker and require a multi-category result after clear for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    internal static void VerifyDiagnosticsSelection(DiagnosticsSelection observed)
    {
        Assert.Equal("Desktop.Lifetime", observed.Filter);
        Assert.Equal("9201", Assert.Single(observed.FilteredEventCodes));
        Assert.Contains("Event 9201", observed.Detail, StringComparison.Ordinal);
        Assert.Null(observed.FilterAfterClear);
        Assert.True(observed.EventCountBeforeFilter > 1);
        Assert.True(observed.EventCountAfterClear > 1);
    }
}
