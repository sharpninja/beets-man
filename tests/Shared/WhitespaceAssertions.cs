using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Specifies preference persistence and visible layout independently of the implementations.</summary>
/// <remarks>2026-11-27: Pin the outcomes for FR-SETTINGS-001#ac-ui-whitespace, TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout, TEST-SETTINGS-001#ac-ui-whitespace-contract and TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
/// <remarks>2026-11-27: Capture interleaved Appearance edits and the acknowledged state before recovery for TEST-SETTINGS-001#ac-ui-whitespace-contract.</remarks>
internal static class WhitespaceAssertions
{
    internal sealed record Preference(string Missing, string UnsupportedStored, string[] AcceptedValues, string Reopened,
        string AfterFailure, string AfterReset, string Theme, bool UnsupportedRejected, bool StaleWriteRejected,
        bool StaleResetRejected, bool RevisionStableOnRepeat, bool SharedWriteRejected, bool NoHostPublication);

    internal sealed record Layout(string[] Choices, string Draft, string AcceptedWhileDrafting, string AcceptedAfterFailure,
        string AcceptedAfterRetry, string Restart, string Reset, Surface[] Surfaces);

    internal sealed record Surface(string Name, double Minimal, double Normal, double Spacious, double NewlyOpened,
        double DarkTheme, double SmallestTarget, double RequiredTarget);

    internal sealed record AppearanceEdit(string Theme, string Whitespace, string? ThemeDraft, string? WhitespaceDraft,
        long? ThemeDraftRevision, long? WhitespaceDraftRevision, string? Failure);

    internal sealed record Recovery(AppearanceEdit WhitespaceFirst, AppearanceEdit ThemeFirst,
        AppearanceEdit StaleWhitespace, AppearanceEdit RetriedWhitespace, AppearanceEdit FailedWrite, AppearanceEdit RetriedWrite);

    internal sealed record StartupReadRecovery(bool WorkspaceExposedBeforeRetry, string? Failure, bool VisibleFeedback,
        bool RetryEnabled, double BeforeRetryGap, bool WorkspaceMountedAfterRetry, string? RecoveredValue, double RecoveredGap);

    /// <summary>Checks that a rejected startup preference read retains Normal and can retry to the saved choice.</summary>
    /// <remarks>2026-11-28: Share the pre-mount recovery criteria between mock and startup for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    internal static void VerifyStartupReadRecovery(StartupReadRecovery observed)
    {
        Assert.Equal(new(false, "desktop-appearance-unavailable", true, true, 18, true, "spacious", 15), observed);
    }

    /// <summary>Checks the rejected save and both subsequent acknowledgments against the same accepted local layout.</summary>
    /// <remarks>2026-11-28: Verify theme Apply during a pending stale whitespace retry for TEST-SETTINGS-001#ac-ui-whitespace-contract.</remarks>
    internal static void VerifyThemeDuringWhitespaceRetry(AppearanceEdit rejected, AppearanceEdit savedTheme, AppearanceEdit retried)
    {
        Assert.Equal(new("system", "normal", "dark", "minimal", 1, 1, "stale-local-preferences"), rejected);
        Assert.Equal(new("dark", "normal", null, "minimal", null, 2, null), savedTheme);
        Assert.Equal(new("dark", "minimal", null, null, null, null, null), retried);
    }

    internal sealed record NativeLayout(double Normal, double Draft, double Minimal, double Spacious,
        double Reopened, double Reset, bool ApplyEnabledAfterRestart, bool ApplyEnabledAfterReset);

    internal sealed record SaveFeedback(string Draft, string? Error, bool ApplyEnabled, double Spacing);

    internal sealed record GridLayout(double NormalMinimum, double MinimalMinimum, double SpaciousMinimum,
        double LargerFontMinimum, double NarrowViewport, double NarrowWindow, double RatingTarget,
        double RequiredRatingTarget, int WrappedLines, bool Sortable, bool Resizable);

    internal sealed record PlayerLayout(string Mode, double Minimal, double Normal, double Spacious, double SmallestTransport,
        bool SeekVisible, bool VolumeVisible);

    internal sealed record TargetBounds(double Width, double Height, double VisibleWidth, double VisibleHeight, bool Focused = false);

    /// <summary>Preserves the historical visible size of each notification switch.</summary>
    /// <remarks>2026-12-03: Pin the reconstructed Normal sizes for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    internal static void VerifyNotificationTarget(string flag, TargetBounds measured, int horizontalHits, int verticalHits)
    {
        var minimumWidth = flag switch
        {
            "SyncCompleted" => 152,
            "PeerNeedsAttention" => 182,
            "PlaybackErrors" => 150,
            _ => throw new ArgumentOutOfRangeException(nameof(flag), flag, "Unknown notification switch.")
        };
        VerifyTarget(measured, minimumWidth, 32);
        Assert.True(horizontalHits >= minimumWidth, $"Horizontal hit span {horizontalHits} is below {minimumWidth}.");
        Assert.True(verticalHits >= 22, $"Vertical hit span {verticalHits} is below 22.");
    }

    internal sealed record AppearanceTargets(string State, TargetBounds Picker, TargetBounds Apply);

    internal sealed record ResetDialog(string Composition, string Theme, double ViewportWidth, double ViewportHeight, double Padding,
        TargetBounds Confirm, TargetBounds Cancel, bool Dismissed);

    internal sealed record NarrowGrid(double ViewportWidth, double WindowWidth, double FontSize, double PreviousFontSize,
        double HorizontalOverflow, double FitWidth, double NaturalWidth, double DragWidth, double MinimumWidth,
        int SortRequests, int Activations, int WrappedLines, TargetBounds[] RatingStars);

    internal sealed record VisiblePlayerMode(string Mode, string Density, double TransportGap, TargetBounds Play, TargetBounds Seek,
        string? VolumeId, TargetBounds? Volume, string[] ModeActions, bool FullWindow);

    internal sealed record PlayerModeGeometry(double WindowWidth, double WindowHeight, TargetBounds[] Actions, TargetBounds? CompactArtwork,
        TargetBounds? Plot);

    /// <summary>Checks the laid-out chooser and Apply targets throughout the native persistence workflow.</summary>
    /// <remarks>2026-11-28: Cover height and ancestor clipping for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    internal static void VerifyAppearanceTargets(AppearanceTargets[] states)
    {
        Assert.Equal(["Normal", "Draft", "Minimal", "Spacious", "Reopened", "Reset"], states.Select(state => state.State));
        Assert.All(states, state =>
        {
            VerifyTarget(state.Picker, 190, 24);
            VerifyTarget(state.Apply, 32, 24);
        });
    }

    /// <summary>Requires a usable, keyboard-ready reset dialog within a narrow viewport in both themes.</summary>
    /// <remarks>2026-11-28: Check the opened modal in local and host-connected Settings for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    internal static void VerifyResetDialog(ResetDialog observed, string composition, string theme)
    {
        Assert.Equal(composition, observed.Composition);
        Assert.Equal(theme, observed.Theme);
        Assert.InRange(observed.ViewportWidth, 1, composition == "standalone" ? 850 : 760);
        Assert.InRange(observed.ViewportHeight, 1, composition == "standalone" ? 580 : 540);
        Assert.Equal(40, observed.Padding);
        VerifyTarget(observed.Confirm, 32, 24);
        VerifyTarget(observed.Cancel, 32, 24);
        Assert.True(observed.Cancel.Focused);
        Assert.True(observed.Dismissed);
    }

    /// <summary>Checks that an actually opened native reset dialog presents two usable targets and takes focus.</summary>
    /// <remarks>2026-11-28: Verify both native controls before confirmation for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    internal static void VerifyNativeResetTargets(TargetBounds confirm, TargetBounds cancel)
    {
        VerifyTarget(confirm, 32, 24);
        VerifyTarget(cancel, 32, 24);
        Assert.True(cancel.Focused);
    }

    /// <summary>Checks fit, drag, sort, scroll and wrapped text in one narrow, large-font grid.</summary>
    /// <remarks>2026-11-28: Exercise the existing grid interactions together for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    internal static void VerifyNarrowGrid(NarrowGrid observed)
    {
        Assert.InRange(observed.ViewportWidth, 1, observed.WindowWidth);
        Assert.InRange(observed.WindowWidth, 1, 760);
        Assert.Equal(6, observed.FontSize - observed.PreviousFontSize);
        Assert.True(observed.HorizontalOverflow > 0);
        Assert.InRange(observed.FitWidth, observed.NaturalWidth - 2, observed.NaturalWidth + 4);
        Assert.True(observed.FitWidth > observed.DragWidth + 30);
        Assert.InRange(observed.DragWidth, observed.MinimumWidth - 0.5, observed.MinimumWidth + 1);
        Assert.Equal(1, observed.SortRequests);
        Assert.Equal(0, observed.Activations);
        Assert.True(observed.WrappedLines > 1);
        Assert.Equal(5, observed.RatingStars.Length);
        Assert.All(observed.RatingStars, target => VerifyTarget(target, 15, 22));
    }

    /// <summary>Checks independently observed controls, spacing and actions for a visible player presentation.</summary>
    /// <remarks>2026-11-28: Verify bound controls for each presentation and density for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    internal static void VerifyVisiblePlayerMode(VisiblePlayerMode observed, string mode, string density)
    {
        Assert.Equal(mode, observed.Mode);
        Assert.Equal(density, observed.Density);
        Assert.Equal(density switch { "minimal" => 5.25, "spacious" => 8.75, _ => 7 }, observed.TransportGap);
        VerifyTarget(observed.Play, 45, 24);
        VerifyTarget(observed.Seek, 32, 16);
        Assert.Equal(mode == "FullVisualization", observed.FullWindow);
        var actions = mode switch
        {
            "Normal" => new[] { "Player.Presentation.Open" },
            "Minimum" => ["SCR16.C02"],
            "BoundedVisualization" => ["SCR17.C01", "SCR17.C02"],
            "FullVisualization" => ["SCR18.C01"],
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
        Assert.Equal(actions, observed.ModeActions);
        if (mode is "Minimum" or "FullVisualization")
        {
            Assert.Equal($"Player.{mode}.Volume", observed.VolumeId);
            VerifyTarget(Assert.IsType<TargetBounds>(observed.Volume), 48, 16);
        }
        else
        {
            Assert.Null(observed.VolumeId);
            Assert.Null(observed.Volume);
        }
    }

    /// <summary>Requires the enclosing presentation and its controls to fit their existing window geometry.</summary>
    /// <remarks>2026-11-28: Check each mode action, compact artwork and plot for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    internal static void VerifyPlayerModeGeometry(PlayerModeGeometry geometry, string mode)
    {
        Assert.Equal(mode == "BoundedVisualization" ? 2 : 1, geometry.Actions.Length);
        Assert.All(geometry.Actions, action => VerifyTarget(action, 32, 24));
        if (mode == "Minimum")
        {
            Assert.Equal(650, geometry.WindowWidth);
            Assert.Equal(223, geometry.WindowHeight);
            VerifyTarget(Assert.IsType<TargetBounds>(geometry.CompactArtwork), 54, 54);
        }
        else
        {
            Assert.Null(geometry.CompactArtwork);
            if (mode == "Normal")
            {
                Assert.Equal(1080, geometry.WindowWidth);
                Assert.Equal(690, geometry.WindowHeight);
            }
            else if (mode == "BoundedVisualization")
            {
                Assert.Equal(900, geometry.WindowWidth);
                Assert.Equal(610, geometry.WindowHeight);
            }
        }
        if (mode is "BoundedVisualization" or "FullVisualization")
            VerifyTarget(Assert.IsType<TargetBounds>(geometry.Plot), 160, 90);
        else
            Assert.Null(geometry.Plot);
    }

    /// <summary>Rejects a target whose visible rectangle is smaller than its laid-out hit area.</summary>
    /// <remarks>2026-11-28: Keep geometry checks identical in the mock and production-bound tests for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    private static void VerifyTarget(TargetBounds target, double minimumWidth, double minimumHeight)
    {
        Assert.True(target.Width >= minimumWidth, $"Width {target.Width} is below {minimumWidth}.");
        Assert.True(target.Height >= minimumHeight, $"Height {target.Height} is below {minimumHeight}.");
        Assert.Equal(target.Width, target.VisibleWidth, 1);
        Assert.Equal(target.Height, target.VisibleHeight, 1);
    }

    /// <summary>Checks all native transport layouts use common spacing and retain their existing controls.</summary>
    /// <remarks>2026-11-27: Verify the player modes for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    /// <remarks>2026-12-29: Require the full-screen Now Playing transport for FR-PLAYQUEUE-001#ac-fullscreen-queue.</remarks>
    internal static void VerifyPlayerLayout(PlayerLayout[] observed)
    {
        Assert.Equal(["Normal", "Minimum", "BoundedVisualization", "FullVisualization", "FullNowPlaying"], observed.Select(mode => mode.Mode));
        foreach (var mode in observed)
        {
            Assert.Equal(5.25, mode.Minimal);
            Assert.Equal(7, mode.Normal);
            Assert.Equal(8.75, mode.Spacious);
            Assert.True(mode.SmallestTransport >= 45);
            Assert.True(mode.SeekVisible);
            Assert.Equal(mode.Mode is "Minimum" or "FullVisualization" or "FullNowPlaying", mode.VolumeVisible);
        }
    }

    /// <summary>Checks the independent grid layout and affordance requirements at narrow widths.</summary>
    /// <remarks>2026-11-27: Exercise a font change independently from density for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    internal static void VerifyGridLayout(GridLayout observed)
    {
        Assert.True(observed.MinimalMinimum < observed.NormalMinimum);
        Assert.True(observed.SpaciousMinimum > observed.NormalMinimum);
        Assert.True(observed.LargerFontMinimum > observed.SpaciousMinimum);
        Assert.InRange(observed.NarrowViewport, 1, observed.NarrowWindow);
        Assert.True(observed.RatingTarget >= observed.RequiredRatingTarget);
        Assert.True(observed.WrappedLines > 1);
        Assert.True(observed.Sortable);
        Assert.True(observed.Resizable);
    }

    /// <summary>Checks the same workspace on a native platform after Apply, restart and reset.</summary>
    /// <remarks>2026-11-27: Prove the visible native spacing transitions for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    internal static void VerifyNativeLayout(NativeLayout observed)
    {
        Assert.True(observed.Normal > 0);
        Assert.Equal(observed.Normal, observed.Draft);
        Assert.True(observed.Minimal < observed.Normal);
        Assert.True(observed.Spacious > observed.Normal);
        Assert.Equal(observed.Spacious, observed.Reopened);
        Assert.Equal(observed.Normal, observed.Reset);
        Assert.False(observed.ApplyEnabledAfterRestart);
        Assert.False(observed.ApplyEnabledAfterReset);
    }

    /// <summary>Checks that a rejected save leaves the proposed choice actionable and its geometry unchanged.</summary>
    /// <remarks>2026-11-27: Prove visible write-failure recovery for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    internal static void VerifySaveFeedback(SaveFeedback before, SaveFeedback rejected, SaveFeedback retried)
    {
        Assert.Equal(new("Minimal", null, true, 8), before);
        Assert.Equal(new("Minimal", "preference-write-failed", true, 8), rejected);
        Assert.Equal(new("Minimal", null, false, 6), retried);
    }

    /// <summary>Requires stable values, persistence and revision checks with local scope.</summary>
    internal static void VerifyPreference(Preference observation)
    {
        Assert.Equal("normal", observation.Missing);
        Assert.Equal("normal", observation.UnsupportedStored);
        Assert.Equal(["minimal", "normal", "spacious"], observation.AcceptedValues);
        Assert.Equal("spacious", observation.Reopened);
        Assert.Equal("spacious", observation.AfterFailure);
        Assert.Equal("normal", observation.AfterReset);
        Assert.Equal("dark", observation.Theme);
        Assert.True(observation.UnsupportedRejected);
        Assert.True(observation.StaleWriteRejected);
        Assert.True(observation.StaleResetRejected);
        Assert.True(observation.RevisionStableOnRepeat);
        Assert.True(observation.SharedWriteRejected);
        Assert.True(observation.NoHostPublication);
    }

    /// <summary>Requires acknowledged settings and measured spacing on each representative surface.</summary>
    internal static void VerifyLayout(Layout observation)
    {
        Assert.Equal(["Minimal", "Normal", "Spacious"], observation.Choices);
        Assert.Equal("minimal", observation.Draft);
        Assert.Equal("normal", observation.AcceptedWhileDrafting);
        Assert.Equal("normal", observation.AcceptedAfterFailure);
        Assert.Equal("minimal", observation.AcceptedAfterRetry);
        Assert.Equal("minimal", observation.Restart);
        Assert.Equal("normal", observation.Reset);
        Assert.Equal(["Settings", "Library", "Queue", "Sync", "Setup", "Dialog", "Player"],
            observation.Surfaces.Select(surface => surface.Name).ToArray());
        Assert.Equal([8d, 12d, 8d, 10d, 18d, 32d, 7d], observation.Surfaces.Select(surface => surface.Normal));
        foreach (var surface in observation.Surfaces)
        {
            Assert.True(surface.Normal > 0, surface.Name);
            Assert.Equal(surface.Normal * 0.75, surface.Minimal, 2);
            Assert.Equal(surface.Normal * 1.25, surface.Spacious, 2);
            Assert.Equal(surface.Spacious, surface.NewlyOpened, 2);
            Assert.Equal(surface.Spacious, surface.DarkTheme, 2);
            Assert.True(surface.SmallestTarget >= surface.RequiredTarget, surface.Name);
        }
    }

    /// <summary>Requires a single acknowledged change, reconciliation after conflict, and retry after a failed save.</summary>
    internal static void VerifyAppearanceRecovery(Recovery observed)
    {
        Assert.Equal(new("system", "minimal", "dark", null, 1, null, null), observed.WhitespaceFirst);
        Assert.Equal(new("dark", "normal", null, "minimal", null, 1, null), observed.ThemeFirst);
        Assert.Equal(new("dark", "normal", null, "minimal", null, 1, "stale-local-preferences"), observed.StaleWhitespace);
        Assert.Equal(new("dark", "minimal", null, null, null, null, null), observed.RetriedWhitespace);
        Assert.Equal(new("system", "normal", null, "minimal", null, 0, "preference-write-failed"), observed.FailedWrite);
        Assert.Equal(new("system", "minimal", null, null, null, null, null), observed.RetriedWrite);
    }
}
