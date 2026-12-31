using Xunit;
using Xunit.Sdk;
using Contract = BeetsMan.Desktop.Tests.FluentSettingsLayoutAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Exercises the Settings assertions with independent layout observations and deliberate counterexamples.</summary>
/// <remarks>2026-11-28: Prove the layout assertions for TEST-SETTINGS-002#ac-fluent-settings-desktop before binding new screen observations.</remarks>
public sealed class FluentSettingsLayoutMockTests
{
    /// <summary>Rejects absent alternation, stale theme colors and parity that ignores the viewport offset.</summary>
    /// <remarks>2026-12-29: Prove the independent controls for TEST-DESKTOPSTYLE-001#ac-native-row-coverage.</remarks>
    [Fact]
    public void AlternatingRowsRejectTheWrongThemeOrVisibleOrder()
    {
        Contract.VerifyAlternatingRows(["white", "blue", "white"], "white", "blue");
        Contract.VerifyAlternatingRows(["slate", "black", "slate"], "black", "slate", firstIndex: 7);
        Assert.ThrowsAny<XunitException>(() => Contract.VerifyAlternatingRows(["white", "white"], "white", "blue"));
        Assert.ThrowsAny<XunitException>(() => Contract.VerifyAlternatingRows(["white", "blue"], "black", "slate"));
        Assert.ThrowsAny<XunitException>(() => Contract.VerifyAlternatingRows(["black", "slate"], "black", "slate", firstIndex: 7));
    }

    /// <summary>Rejects surfaces left at their old positions when a custom list hides or reorders an entry.</summary>
    /// <remarks>2026-12-29: Exercise visibility and reordering for TEST-DESKTOPSTYLE-001#ac-layout-and-recycling.</remarks>
    [Fact]
    public void CustomRowsRejectStaleParityAfterVisibilityAndOrderChanges()
    {
        Contract.VerifyAlternatingRows(["normal", "alternate", "normal"], "normal", "alternate");
        Assert.ThrowsAny<XunitException>(() =>
            Contract.VerifyAlternatingRows(["normal", "normal", "alternate"], "normal", "alternate"));

        Contract.VerifyAlternatingRows(["normal", "alternate", "normal", "alternate"], "normal", "alternate");
        Assert.ThrowsAny<XunitException>(() =>
            Contract.VerifyAlternatingRows(["alternate", "normal", "alternate", "normal"], "normal", "alternate"));
    }

    /// <summary>Rejects offset and clipped right-side controls in both card layouts.</summary>
    /// <remarks>2026-12-29: Prove the assertion for TEST-SETTINGS-002#ac-settings-right-control-alignment-regression.</remarks>
    [Theory]
    [InlineData(406)]
    [InlineData(1024)]
    public void RightSideControlsRejectOffsetOrClippedBounds(double rowWidth)
    {
        const double actionWidth = 84;
        const string control = "Playback toggle";
        Contract.VerifyRightAligned(rowWidth, rowWidth - actionWidth, rowWidth, control);
        Assert.ThrowsAny<XunitException>(() => Contract.VerifyRightAligned(rowWidth, 0, actionWidth, control));
        Assert.ThrowsAny<XunitException>(() => Contract.VerifyRightAligned(rowWidth, rowWidth - actionWidth, rowWidth + 10, control));
        Assert.ThrowsAny<XunitException>(() => Contract.VerifyRightAligned(rowWidth, -10, rowWidth, control));
    }

    /// <summary>Rejects fixed-width inputs, clipped fields, missing browse actions, and read-only storage cards.</summary>
    /// <remarks>2026-12-29: Verify that the Settings layout checks discriminate the reported defects before binding them to Avalonia.</remarks>
    [Fact]
    public void TextAndPathInputsRejectWastedSpaceAndDisplayOnlyEntries()
    {
        Contract.VerifyInputRow(512, 512, pathInput: false, browseVisible: false);
        Contract.VerifyInputRow(608, 608, pathInput: true, browseVisible: true);
        Contract.VerifyReadOnlyStorageIsAbsent(["Settings.Library.NativeSetup.Music", "Settings.Library.NativeSetup.ChooseMusic"]);
        Assert.ThrowsAny<XunitException>(() => Contract.VerifyInputRow(512, 112, pathInput: false, browseVisible: false));
        Assert.ThrowsAny<XunitException>(() => Contract.VerifyInputRow(608, 640, pathInput: true, browseVisible: true));
        Assert.ThrowsAny<XunitException>(() => Contract.VerifyInputRow(608, 608, pathInput: true, browseVisible: false));
        Assert.ThrowsAny<XunitException>(() => Contract.VerifyReadOnlyStorageIsAbsent(["Settings.Library.MusicRootCard"]));
        Assert.ThrowsAny<XunitException>(() => Contract.VerifyReadOnlyStorageIsAbsent(["Settings.Library.Catalog"]));
    }

    /// <summary>Rejects extra label space, overlap and trailing gaps at wide and compact widths.</summary>
    /// <remarks>2026-12-29: Prove the editor sizing assertions for TEST-SETTINGS-002#ac-settings-field-layout-regression.</remarks>
    [Fact]
    public void TextEditorRejectsUnusedSpaceBetweenLabelAndField()
    {
        Contract.VerifyEditorBetweenEdges(800, 135, 147, 800, stacked: false);
        Contract.VerifyEditorBetweenEdges(400, 135, 0, 400, stacked: true);
        Assert.ThrowsAny<XunitException>(() => Contract.VerifyEditorBetweenEdges(800, 135, 270, 800, stacked: false));
        Assert.ThrowsAny<XunitException>(() => Contract.VerifyEditorBetweenEdges(800, 135, 130, 800, stacked: false));
        Assert.ThrowsAny<XunitException>(() => Contract.VerifyEditorBetweenEdges(800, 135, 147, 725, stacked: false));
        Assert.ThrowsAny<XunitException>(() => Contract.VerifyEditorBetweenEdges(400, 135, 132, 400, stacked: true));
    }

    /// <summary>Proves the new review owns initial keyboard focus once its Cancel action can receive it.</summary>
    /// <remarks>2026-12-12: TEST-SETTINGS-002#ac-fluent-settings-desktop rejects a dismissed review, a blocked action, missing focus and focus left on the previous surface.</remarks>
    [Fact]
    public void ImportReviewFocusRejectsNoninteractiveOrForeignTargets()
    {
        const string cancel = "Settings.Library.Native.Cancel";
        Contract.VerifyImportReviewInitialFocus(true, true, cancel);
        Assert.ThrowsAny<XunitException>(() => Contract.VerifyImportReviewInitialFocus(false, true, cancel));
        Assert.ThrowsAny<XunitException>(() => Contract.VerifyImportReviewInitialFocus(true, false, cancel));
        Assert.ThrowsAny<XunitException>(() => Contract.VerifyImportReviewInitialFocus(true, true, null));
        Assert.ThrowsAny<XunitException>(() => Contract.VerifyImportReviewInitialFocus(true, true, "Settings.Library.Native.Review"));
        Assert.ThrowsAny<XunitException>(() => Contract.VerifyImportReviewInitialFocus(true, true, "Settings.Reset.Cancel"));
    }

    /// <summary>Checks that both trust decisions remain visible when the review body needs scrolling.</summary>
    /// <remarks>2026-11-30: Prove the compact trust-dialog regression check for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    [Fact]
    public void CompactPluginTrustActionsRejectClipping()
    {
        Contract.VerifyVerticalAccess(new(32, 32, 32, 0, 0));
        Assert.ThrowsAny<XunitException>(() => Contract.VerifyVerticalAccess(new(32, 14, 14, 0, 0)));
        Assert.ThrowsAny<XunitException>(() => Contract.VerifyVerticalAccess(new(32, 0, 32, 0, 0)));
    }

    /// <summary>Proves that every category and both sides of the navigation breakpoint are checked.</summary>
    [Theory]
    [InlineData(700, true)]
    [InlineData(1007, true)]
    [InlineData(1008, false)]
    [InlineData(1280, false)]
    public void FluentSettingsLayout_MatchesContract(int width, bool compact)
    {
        string[] fixtureOrder = ["Settings.Library", "Settings.Playback", "Settings.Appearance",
            "Settings.Notifications", "Settings.Shortcuts", "Settings.Plugins", "Settings.Diagnostics"];
        foreach (var dark in new[] { false, true })
        {
            foreach (var connectedOperator in new[] { false, true })
            {
                foreach (var route in Contract.Routes)
                {
                    var enabled = route.Category is not "Library" || connectedOperator;
                    var heading = route.Category is "Library" ? "Library settings" : route.Category;
                    var good = new Contract.Observation(fixtureOrder, compact, !compact, heading, true, dark, enabled, 138, 138);
                    Contract.Verify(width, route, dark, connectedOperator, good);
                    Reject(good with { MenuOrder = fixtureOrder[..^1] });
                    Reject(good with { MenuOrder = [.. fixtureOrder.Reverse()] });
                    Reject(good with { ToggleVisible = !compact });
                    Reject(good with { MenuVisibleAfterSelection = compact });
                    Reject(good with { ActiveHeading = "Library overview" });
                    Reject(good with { HeadingFocused = false });
                    Reject(good with { DarkTheme = !dark });
                    Reject(good with { PrimaryControlEnabled = !enabled });
                    Reject(good with { WidthInsideScrollColumn = 104 });

                    void Reject(Contract.Observation observation) =>
                        Assert.ThrowsAny<XunitException>(() => Contract.Verify(width, route, dark, connectedOperator, observation));
                }
            }
        }
    }

    /// <summary>Proves that the shared assertions detect premature writes, inaccessible actions, and reset side effects.</summary>
    /// <remarks>2026-11-28: Establish the independent Appearance interaction cases for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    [Theory]
    [InlineData(480, 14, 208)]
    [InlineData(680, 36, 0)]
    [InlineData(800, 36, 0)]
    public void AppearanceInteractionRejectsIncorrectTransitions(int height, double visibleBefore, double scrollDistance)
    {
        var initial = new Contract.DensityState("normal", null, 4, 16, ApplyEnabled: false);
        var staged = new Contract.DensityState("normal", "spacious", 4, 16, ApplyEnabled: true);
        var applied = new Contract.DensityState("spacious", null, 5, 20, ApplyEnabled: false);
        Contract.VerifyDensityApply(initial, staged, applied);
        Reject(() => Contract.VerifyDensityApply(initial, staged with { Revision = 5 }, applied));
        Reject(() => Contract.VerifyDensityApply(initial, staged with { CardPadding = 20 }, applied));
        Reject(() => Contract.VerifyDensityApply(initial, staged with { ApplyEnabled = false }, applied));
        Reject(() => Contract.VerifyDensityApply(initial, staged with { Draft = null }, applied));
        Reject(() => Contract.VerifyDensityApply(initial, staged, applied with { Revision = 4 }));
        Reject(() => Contract.VerifyDensityApply(initial, staged, applied with { CardPadding = 16 }));
        Reject(() => Contract.VerifyDensityApply(initial, staged, applied with { Draft = "spacious" }));

        var access = new Contract.VerticalAccess(36, visibleBefore, 36, 0, scrollDistance);
        Contract.VerifyVerticalAccess(access);
        Reject(() => Contract.VerifyVerticalAccess(access with { Height = 0 }));
        Reject(() => Contract.VerifyVerticalAccess(access with { VisibleAfter = 19 }));
        if (height == 480)
            Reject(() => Contract.VerifyVerticalAccess(access with { OffsetAfter = 0 }));

        var open = new Contract.ResetReview(true, true, false, "normal");
        var closed = new Contract.ResetReview(false, false, true, null);
        Contract.VerifyResetCancel(applied, open, closed, applied);
        Reject(() => Contract.VerifyResetCancel(applied, open with { CancelFocused = false }, closed, applied));
        Reject(() => Contract.VerifyResetCancel(applied, open with { NavigationAvailable = true }, closed, applied));
        Reject(() => Contract.VerifyResetCancel(applied, open with { ReviewedDensity = "minimal" }, closed, applied));
        Reject(() => Contract.VerifyResetCancel(applied, open, closed with { Visible = true }, applied));
        Reject(() => Contract.VerifyResetCancel(applied, open, closed, applied with { Accepted = "normal" }));
        Reject(() => Contract.VerifyResetCancel(applied, open, closed, applied with { Revision = 6 }));

        static void Reject(Action assertion) => Assert.ThrowsAny<XunitException>(assertion);
    }

    /// <summary>Checks that a rejected save stays actionable at the current scroll position.</summary>
    /// <remarks>2026-11-28: Prove failure feedback and explicit retry for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    [Fact]
    public void AppearanceConflictPreservesTheDraftAndShowsRetry()
    {
        var staged = new Contract.DensityState("normal", "spacious", 4, 16, ApplyEnabled: true);
        var conflict = new Contract.DensityConflict(staged, 6, "stale-local-preferences",
            "Appearance settings changed. Review them, then select Apply again.", 22, 22, ThemePreserved: true);
        Contract.VerifyDensityConflict(staged, conflict, feedbackAfterRetry: false);
        Reject(conflict with { State = staged with { Draft = null } });
        Reject(conflict with { State = staged with { ApplyEnabled = false } });
        Reject(conflict with { State = staged with { CardPadding = 20 } });
        Reject(conflict with { DraftRevision = 4 });
        Reject(conflict with { Code = "dependency-failed" });
        Reject(conflict with { Feedback = "stale-local-preferences" });
        Reject(conflict with { VisibleHeight = 0 });
        Reject(conflict with { VisibleHeight = 11 });
        Reject(conflict with { ThemePreserved = false });
        Assert.ThrowsAny<XunitException>(() => Contract.VerifyDensityConflict(staged, conflict, feedbackAfterRetry: true));

        void Reject(Contract.DensityConflict observed) =>
            Assert.ThrowsAny<XunitException>(() => Contract.VerifyDensityConflict(staged, observed, feedbackAfterRetry: false));
    }

    /// <summary>Distinguishes correct table targeting, filtering and cancellation from meaningful wrong observations.</summary>
    /// <remarks>2026-11-28: Prove table interaction assertions before binding the live controls for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    [Fact]
    public void TableInteractionsRejectWrongRowsAndSideEffects()
    {
        var shortcut = new Contract.ShortcutSelection("Space", false, "playback.play-pause", "player", true, true);
        Contract.VerifyShortcutSelection(shortcut);
        Reject(() => Contract.VerifyShortcutSelection(shortcut with { Gesture = null }));
        Reject(() => Contract.VerifyShortcutSelection(shortcut with { ReassignInitiallyEnabled = true }));
        Reject(() => Contract.VerifyShortcutSelection(shortcut with { CaptureAction = "playback.skip-next" }));
        Reject(() => Contract.VerifyShortcutSelection(shortcut with { CaptureScope = "library" }));
        Reject(() => Contract.VerifyShortcutSelection(shortcut with { CaptureFocused = false }));
        Reject(() => Contract.VerifyShortcutSelection(shortcut with { CaptureClosedByReselection = false }));

        var plugin = new Contract.PackageSelection("Listening Notes · 1.0.0", "Listening Notes · 1.1.0",
            "example.visualizer · Version 1.1.0", false, true, "Awaiting local trust");
        Contract.VerifyPackageSelection(plugin);
        Reject(() => Contract.VerifyPackageSelection(plugin with { First = "Listening Notes · 1.1.0" }));
        Reject(() => Contract.VerifyPackageSelection(plugin with { Second = "Listening Notes · 1.0.0" }));
        Reject(() => Contract.VerifyPackageSelection(plugin with { Reviewed = "example.visualizer · Version 1.0.0" }));
        Reject(() => Contract.VerifyPackageSelection(plugin with { EnableAvailable = true }));
        Reject(() => Contract.VerifyPackageSelection(plugin with { ReviewDismissed = false }));
        Reject(() => Contract.VerifyPackageSelection(plugin with { TrustAfterDismissal = "Trusted" }));

        var diagnostics = new Contract.DiagnosticsSelection("Desktop.Lifetime", ["9201"], "Settings event · Event 9201", null, 5, 5);
        Contract.VerifyDiagnosticsSelection(diagnostics);
        Reject(() => Contract.VerifyDiagnosticsSelection(diagnostics with { Filter = "Catalog" }));
        Reject(() => Contract.VerifyDiagnosticsSelection(diagnostics with { FilteredEventCodes = ["9200"] }));
        Reject(() => Contract.VerifyDiagnosticsSelection(diagnostics with { FilteredEventCodes = ["9201", "9202"] }));
        Reject(() => Contract.VerifyDiagnosticsSelection(diagnostics with { Detail = "Settings event · Event 9200" }));
        Reject(() => Contract.VerifyDiagnosticsSelection(diagnostics with { FilterAfterClear = "Desktop.Lifetime" }));
        Reject(() => Contract.VerifyDiagnosticsSelection(diagnostics with { EventCountBeforeFilter = 1 }));
        Reject(() => Contract.VerifyDiagnosticsSelection(diagnostics with { EventCountAfterClear = 1 }));

        static void Reject(Action assertion) => Assert.ThrowsAny<XunitException>(assertion);
    }
}
