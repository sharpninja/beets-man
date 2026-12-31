using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Proves the whitespace acceptance assertions with fixtures independent of the settings code.</summary>
/// <remarks>2026-11-27: Establish the mock gate for TEST-SETTINGS-001#ac-ui-whitespace-contract and TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
public sealed class WhitespaceMockTests
{
    /// <summary>Rejects notification switches that shrink or clip their original target.</summary>
    /// <remarks>2026-12-03: Mock-gate the historical dimensions for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    [Theory]
    [InlineData("SyncCompleted", 152)]
    [InlineData("PeerNeedsAttention", 182)]
    [InlineData("PlaybackErrors", 150)]
    public void NotificationToggleRetainsHistoricalTarget(string flag, int width)
    {
        var baseline = new WhitespaceAssertions.TargetBounds(width, 32, width, 32);
        WhitespaceAssertions.VerifyNotificationTarget(flag, baseline, width, 22);
        foreach (var invalid in new[]
        {
            baseline with { Width = 71, VisibleWidth = 71 },
            baseline with { VisibleWidth = width - 1 },
            baseline with { Height = 31, VisibleHeight = 31 }
        })
        {
            Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => WhitespaceAssertions.VerifyNotificationTarget(flag, invalid, width, 22));
        }
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => WhitespaceAssertions.VerifyNotificationTarget(flag, baseline, 71, 0));
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => WhitespaceAssertions.VerifyNotificationTarget(flag, baseline, width, 21));
    }

    /// <summary>Rejects narrow reset dialogs with missing focus, clipped controls or broken theme and dismissal.</summary>
    /// <remarks>2026-11-28: Supply light and dark observations in both compositions for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    [Theory]
    [InlineData("standalone", "Light")]
    [InlineData("standalone", "Dark")]
    [InlineData("connected", "Light")]
    [InlineData("connected", "Dark")]
    public void NarrowResetDialogIsUsable(string composition, string theme)
    {
        var action = new WhitespaceAssertions.TargetBounds(32, 27, 32, 27);
        var correct = new WhitespaceAssertions.ResetDialog(composition, theme, composition == "standalone" ? 850 : 760,
            composition == "standalone" ? 580 : 540, 40, action, action with { Focused = true }, true);
        WhitespaceAssertions.VerifyResetDialog(correct, composition, theme);
        WhitespaceAssertions.ResetDialog[] wrong =
        [
            correct with { Composition = "" }, correct with { Theme = "" },
            correct with { ViewportWidth = 900 }, correct with { ViewportHeight = 700 }, correct with { Padding = 32 },
            correct with { Confirm = action with { VisibleHeight = 20 } },
            correct with { Cancel = correct.Cancel with { VisibleWidth = 22 } },
            correct with { Cancel = action }, correct with { Dismissed = false }
        ];
        Assert.All(wrong, observed => Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            WhitespaceAssertions.VerifyResetDialog(observed, composition, theme)));
    }

    /// <summary>Rejects targets that lose height, clip or move out of the native window during a spacing change.</summary>
    /// <remarks>2026-11-28: Verify native target geometry independently for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    [Fact]
    public void NativeSettingsAndResetTargetsRemainUsable()
    {
        var picker = new WhitespaceAssertions.TargetBounds(190, 32, 190, 32);
        var action = new WhitespaceAssertions.TargetBounds(32, 27, 32, 27);
        string[] states = ["Normal", "Draft", "Minimal", "Spacious", "Reopened", "Reset"];
        var correct = states.Select(state => new WhitespaceAssertions.AppearanceTargets(state, picker, action)).ToArray();
        WhitespaceAssertions.VerifyAppearanceTargets(correct);
        WhitespaceAssertions.VerifyNativeResetTargets(action, action with { Focused = true });
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => WhitespaceAssertions.VerifyAppearanceTargets(correct[..^1]));
        foreach (var wrong in new[] { action with { Height = 0 }, action with { VisibleWidth = 31 }, action with { VisibleHeight = 0 } })
        {
            Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
                WhitespaceAssertions.VerifyAppearanceTargets([.. correct[..^1], correct[^1] with { Apply = wrong }]));
            Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => WhitespaceAssertions.VerifyNativeResetTargets(wrong, action with { Focused = true }));
        }
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            WhitespaceAssertions.VerifyAppearanceTargets([.. correct[..^1], correct[^1] with { Picker = picker with { Width = 189 } }]));
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => WhitespaceAssertions.VerifyNativeResetTargets(action, action));
    }

    /// <summary>Rejects lost fit, resize, sort, wrapping, overflow and any clipped rating star in the narrow layout.</summary>
    /// <remarks>2026-11-28: Set independent inputs and negative controls for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    [Fact]
    public void NarrowLargeFontGridRetainsGesturesAndRatingTargets()
    {
        var star = new WhitespaceAssertions.TargetBounds(15, 22, 15, 22);
        var correct = new WhitespaceAssertions.NarrowGrid(690, 760, 20, 14, 75, 215, 214, 140, 140, 1, 0, 3,
            [star, star, star, star, star]);
        WhitespaceAssertions.VerifyNarrowGrid(correct);
        WhitespaceAssertions.NarrowGrid[] wrong =
        [
            correct with { ViewportWidth = 800 }, correct with { FontSize = 14 }, correct with { HorizontalOverflow = 0 },
            correct with { FitWidth = 140 }, correct with { DragWidth = 215 }, correct with { SortRequests = 0 },
            correct with { Activations = 1 }, correct with { WrappedLines = 1 },
            correct with { RatingStars = correct.RatingStars[..^1] },
            correct with { RatingStars = [.. correct.RatingStars[..^1], star with { VisibleWidth = 14 }] }
        ];
        Assert.All(wrong, observed => Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => WhitespaceAssertions.VerifyNarrowGrid(observed)));
    }

    /// <summary>Rejects each missing presentation target and unexpected volume in an individual mode and spacing.</summary>
    /// <remarks>2026-11-28: Independently mock all mode and density combinations for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    [Fact]
    public void VisiblePlayerModesRetainTheirActionsAtEveryDensity()
    {
        var play = new WhitespaceAssertions.TargetBounds(45, 28, 45, 28);
        var seek = new WhitespaceAssertions.TargetBounds(100, 22, 100, 22);
        var action = new WhitespaceAssertions.TargetBounds(32, 28, 32, 28);
        var artwork = new WhitespaceAssertions.TargetBounds(54, 54, 54, 54);
        var plot = new WhitespaceAssertions.TargetBounds(680, 280, 680, 280);
        foreach (var (mode, volume, actions, full) in new (string, string?, string[], bool)[]
        {
            ("Normal", null, ["Player.Presentation.Open"], false),
            ("Minimum", "Player.Minimum.Volume", ["SCR16.C02"], false),
            ("BoundedVisualization", null, ["SCR17.C01", "SCR17.C02"], false),
            ("FullVisualization", "Player.FullVisualization.Volume", ["SCR18.C01"], true)
        })
        foreach (var (density, gap) in new[] { ("minimal", 5.25), ("normal", 7), ("spacious", 8.75) })
        {
            var correct = new WhitespaceAssertions.VisiblePlayerMode(mode, density, gap, play, seek, volume,
                volume is null ? null : seek, actions, full);
            WhitespaceAssertions.VerifyVisiblePlayerMode(correct, mode, density);
            WhitespaceAssertions.VisiblePlayerMode[] wrong =
            [
                correct with { TransportGap = gap + 1 }, correct with { FullWindow = !full },
                correct with { Play = play with { Height = 0 } }, correct with { Seek = seek with { VisibleWidth = 0 } },
                correct with { ModeActions = actions[..^1] },
                correct with { VolumeId = volume is null ? "Player.Minimum.Volume" : null },
                correct with { Volume = volume is null ? seek : seek with { VisibleHeight = 0 } }
            ];
            Assert.All(wrong, observed => Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
                WhitespaceAssertions.VerifyVisiblePlayerMode(observed, mode, density)));

            var geometry = mode switch
            {
                "Normal" => new WhitespaceAssertions.PlayerModeGeometry(1080, 690, [action], null, null),
                "Minimum" => new WhitespaceAssertions.PlayerModeGeometry(650, 223, [action], artwork, null),
                "BoundedVisualization" => new WhitespaceAssertions.PlayerModeGeometry(900, 610, [action, action], null, plot),
                _ => new WhitespaceAssertions.PlayerModeGeometry(900, 610, [action], null, plot)
            };
            WhitespaceAssertions.VerifyPlayerModeGeometry(geometry, mode);
            Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
                WhitespaceAssertions.VerifyPlayerModeGeometry(geometry with { Actions = [action with { VisibleHeight = 16 }] }, mode));
            if (geometry.CompactArtwork is not null)
                Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => WhitespaceAssertions.VerifyPlayerModeGeometry(geometry with { CompactArtwork = null }, mode));
            if (geometry.Plot is not null)
                Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
                    WhitespaceAssertions.VerifyPlayerModeGeometry(geometry with { Plot = plot with { VisibleWidth = 100 } }, mode));
            if (!full)
                Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => WhitespaceAssertions.VerifyPlayerModeGeometry(geometry with { WindowWidth = 640 }, mode));
        }
    }

    /// <summary>Rejects an early workspace mount, hidden feedback, and lost density upon retry.</summary>
    /// <remarks>2026-11-28: Provide mock inputs for the startup UI in TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    [Fact]
    public void UnreadableAppearanceUsesStartupRecoveryUntilRetrySucceeds()
    {
        var correct = new WhitespaceAssertions.StartupReadRecovery(false, "desktop-appearance-unavailable", true, true, 18, true, "spacious", 15);
        WhitespaceAssertions.VerifyStartupReadRecovery(correct);
        WhitespaceAssertions.StartupReadRecovery[] wrong =
        [
            correct with { WorkspaceExposedBeforeRetry = true }, correct with { Failure = null },
            correct with { VisibleFeedback = false }, correct with { RetryEnabled = false },
            correct with { BeforeRetryGap = 22.5 }, correct with { WorkspaceMountedAfterRetry = false },
            correct with { RecoveredValue = "normal" }, correct with { RecoveredGap = 12 }
        ];
        Assert.All(wrong, value => Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => WhitespaceAssertions.VerifyStartupReadRecovery(value)));
    }

    /// <summary>Rejects a theme save that applies another writer's whitespace or loses the pending draft.</summary>
    /// <remarks>2026-11-28: Stage the rejected whitespace, independent theme save and explicit retry for TEST-SETTINGS-001#ac-ui-whitespace-contract.</remarks>
    [Fact]
    public void ApplyThemeKeepsLayoutWhileWhitespaceRetryIsPending()
    {
        var rejected = new WhitespaceAssertions.AppearanceEdit("system", "normal", "dark", "minimal", 1, 1, "stale-local-preferences");
        var themeSaved = new WhitespaceAssertions.AppearanceEdit("dark", "normal", null, "minimal", null, 2, null);
        var retried = new WhitespaceAssertions.AppearanceEdit("dark", "minimal", null, null, null, null, null);
        WhitespaceAssertions.VerifyThemeDuringWhitespaceRetry(rejected, themeSaved, retried);
        var wrong = new (WhitespaceAssertions.AppearanceEdit Rejected, WhitespaceAssertions.AppearanceEdit SavedTheme, WhitespaceAssertions.AppearanceEdit Retried)[]
        {
            (rejected with { Whitespace = "spacious" }, themeSaved, retried),
            (rejected, themeSaved with { Whitespace = "spacious" }, retried),
            (rejected, themeSaved with { Theme = "system" }, retried),
            (rejected, themeSaved with { WhitespaceDraft = null }, retried),
            (rejected, themeSaved with { WhitespaceDraftRevision = 1 }, retried),
            (rejected, themeSaved, retried with { Whitespace = "normal" })
        };
        Assert.All(wrong, value => Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            WhitespaceAssertions.VerifyThemeDuringWhitespaceRetry(value.Rejected, value.SavedTheme, value.Retried)));
    }

    /// <summary>Rejects incorrect player spacing, a missing mode, and a disappeared seek or volume control.</summary>
    /// <remarks>2026-11-27: Mock player chrome evidence for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    /// <remarks>2026-12-29: Reject a missing or mis-sized full-screen Now Playing transport for FR-PLAYQUEUE-001#ac-fullscreen-queue.</remarks>
    [Fact]
    public void TransportSpacingPreservesAllPlayerModes()
    {
        WhitespaceAssertions.PlayerLayout[] correct =
        [
            new("Normal", 5.25, 7, 8.75, 45, true, false),
            new("Minimum", 5.25, 7, 8.75, 45, true, true),
            new("BoundedVisualization", 5.25, 7, 8.75, 45, true, false),
            new("FullVisualization", 5.25, 7, 8.75, 45, true, true),
            new("FullNowPlaying", 5.25, 7, 8.75, 45, true, true)
        ];
        WhitespaceAssertions.VerifyPlayerLayout(correct);
        var full = correct[^1];
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => WhitespaceAssertions.VerifyPlayerLayout(correct[..^1]));
        CheckWrong(full with { Normal = 8 });
        CheckWrong(full with { SmallestTransport = 44 });
        CheckWrong(full with { SeekVisible = false });
        CheckWrong(full with { VolumeVisible = false });

        void CheckWrong(WhitespaceAssertions.PlayerLayout wrong) =>
            Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => WhitespaceAssertions.VerifyPlayerLayout([.. correct[..^1], wrong]));
    }

    /// <summary>Rejects shrunk ratings, unbounded grids, removed gestures and unchanged font-relative minimums.</summary>
    /// <remarks>2026-11-27: Mock the measured production grid contract for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    [Fact]
    public void GridMinimumAndWrappingFollowWhitespaceAndFont()
    {
        var correct = new WhitespaceAssertions.GridLayout(104, 98, 110, 143, 700, 740, 24, 24, 3, true, true);
        WhitespaceAssertions.VerifyGridLayout(correct);
        WhitespaceAssertions.GridLayout[] wrong =
        [
            correct with { MinimalMinimum = 104 }, correct with { SpaciousMinimum = 104 },
            correct with { LargerFontMinimum = 110 }, correct with { NarrowViewport = 950 },
            correct with { RatingTarget = 23 }, correct with { WrappedLines = 1 },
            correct with { Sortable = false }, correct with { Resizable = false }
        ];
        Assert.All(wrong, observed => Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => WhitespaceAssertions.VerifyGridLayout(observed)));
    }

    /// <summary>Rejects early visual changes, lost persisted spacing and a reset that leaves an active draft.</summary>
    /// <remarks>2026-11-27: Mock the native layout inputs for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    /// <remarks>2026-12-30: Check the reopened Settings pane within the same native process for TEST-SETTINGS-002#ac-headless-layout-matrix.</remarks>
    [Fact]
    public void NativeWhitespaceRestoresAndResets()
    {
        var correct = new WhitespaceAssertions.NativeLayout(48, 48, 40, 56, 56, 48, false, false);
        WhitespaceAssertions.VerifyNativeLayout(correct);
        WhitespaceAssertions.NativeLayout[] wrong =
        [
            correct with { Normal = 0 }, correct with { Draft = 40 }, correct with { Minimal = 48 },
            correct with { Spacious = 44 }, correct with { Reopened = 48 }, correct with { Reset = 56 },
            correct with { ApplyEnabledAfterReopen = true }, correct with { ApplyEnabledAfterReset = true }
        ];
        Assert.All(wrong, observed => Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => WhitespaceAssertions.VerifyNativeLayout(observed)));
    }

    /// <summary>Rejects a hidden error, an unavailable retry, draft loss and premature layout changes.</summary>
    /// <remarks>2026-11-27: Mock the visible save-retry sequence for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    [Fact]
    public void DependencyFailureLeavesVisibleAndRetryableDraft()
    {
        var before = new WhitespaceAssertions.SaveFeedback("Minimal", null, true, 8);
        var rejected = before with { Error = "preference-write-failed" };
        var retried = before with { ApplyEnabled = false, Spacing = 6 };
        WhitespaceAssertions.VerifySaveFeedback(before, rejected, retried);
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => WhitespaceAssertions.VerifySaveFeedback(before, rejected with { Error = null }, retried));
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => WhitespaceAssertions.VerifySaveFeedback(before, rejected with { Draft = "Normal" }, retried));
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => WhitespaceAssertions.VerifySaveFeedback(before, rejected with { ApplyEnabled = false }, retried));
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => WhitespaceAssertions.VerifySaveFeedback(before, rejected with { Spacing = 6 }, retried));
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => WhitespaceAssertions.VerifySaveFeedback(before, rejected, retried with { Spacing = 8 }));
    }

    /// <summary>Accepts local revision-checked outcomes and rejects a missing preference contract guarantee.</summary>
    [Fact]
    public void WhitespacePreference_MatchesContract()
    {
        var correct = new WhitespaceAssertions.Preference("normal", "normal", ["minimal", "normal", "spacious"],
            "spacious", "spacious", "normal", "dark", UnsupportedRejected: true, StaleWriteRejected: true,
            StaleResetRejected: true, RevisionStableOnRepeat: true, SharedWriteRejected: true, NoHostPublication: true);
        WhitespaceAssertions.VerifyPreference(correct);
        WhitespaceAssertions.Preference[] incorrect =
        [
            correct with { Missing = "minimal" }, correct with { UnsupportedStored = "future" },
            correct with { AcceptedValues = ["minimal", "dense", "spacious"] }, correct with { Reopened = "normal" },
            correct with { AfterFailure = "minimal" }, correct with { AfterReset = "spacious" }, correct with { Theme = "system" },
            correct with { UnsupportedRejected = false }, correct with { StaleWriteRejected = false },
            correct with { StaleResetRejected = false }, correct with { RevisionStableOnRepeat = false },
            correct with { SharedWriteRejected = false }, correct with { NoHostPublication = false }
        ];
        Assert.All(incorrect, value => Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => WhitespaceAssertions.VerifyPreference(value)));
    }

    /// <summary>Accepts measured whitespace and rejects premature layout, missing surfaces and smaller targets.</summary>
    [Fact]
    public void WhitespaceLayout_MatchesContract()
    {
        WhitespaceAssertions.Surface[] measured =
        [
            new("Settings", 6, 8, 10, 10, 10, 32, 32), new("Library", 9, 12, 15, 15, 15, 24, 24),
            new("Queue", 6, 8, 10, 10, 10, 24, 24), new("Sync", 7.5, 10, 12.5, 12.5, 12.5, 32, 32),
            new("Setup", 13.5, 18, 22.5, 22.5, 22.5, 32, 32), new("Dialog", 24, 32, 40, 40, 40, 32, 32),
            new("Player", 5.25, 7, 8.75, 8.75, 8.75, 30, 30)
        ];
        var correct = new WhitespaceAssertions.Layout(["Minimal", "Normal", "Spacious"], "minimal", "normal", "normal",
            "minimal", "minimal", "normal", measured);
        WhitespaceAssertions.VerifyLayout(correct);
        WhitespaceAssertions.Layout[] incorrect =
        [
            correct with { Choices = ["Minimal", "Spacious"] }, correct with { Draft = "normal" },
            correct with { AcceptedWhileDrafting = "minimal" }, correct with { AcceptedAfterFailure = "minimal" },
            correct with { AcceptedAfterRetry = "normal" }, correct with { Restart = "normal" },
            correct with { Reset = "spacious" }, correct with { Surfaces = measured[..^1] },
            ReplaceLast(measured[^1] with { Minimal = 8.75, Spacious = 5.25 }),
            ReplaceLast(measured[^1] with { Normal = 8, Minimal = 6, Spacious = 10, NewlyOpened = 10, DarkTheme = 10 }),
            ReplaceLast(measured[^1] with { NewlyOpened = 8 }), ReplaceLast(measured[^1] with { DarkTheme = 8 }),
            ReplaceLast(measured[^1] with { SmallestTarget = 29 })
        ];
        Assert.All(incorrect, value => Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => WhitespaceAssertions.VerifyLayout(value)));

        WhitespaceAssertions.Layout ReplaceLast(WhitespaceAssertions.Surface surface) => correct with { Surfaces = [.. measured[..^1], surface] };
    }

    /// <summary>Detects stale sibling revisions, an out-of-date theme, and a failed write that promotes the draft.</summary>
    /// <remarks>2026-11-27: Prove interleaved commands and failure recovery for TEST-SETTINGS-001#ac-ui-whitespace-contract.</remarks>
    [Fact]
    public void AppearanceEditsPreserveDraftsAndReconcileAcceptedValues()
    {
        var correct = new WhitespaceAssertions.Recovery(new("system", "minimal", "dark", null, 1, null, null),
            new("dark", "normal", null, "minimal", null, 1, null),
            new("dark", "normal", null, "minimal", null, 1, "stale-local-preferences"),
            new("dark", "minimal", null, null, null, null, null),
            new("system", "normal", null, "minimal", null, 0, "preference-write-failed"),
            new("system", "minimal", null, null, null, null, null));
        WhitespaceAssertions.VerifyAppearanceRecovery(correct);
        WhitespaceAssertions.Recovery[] wrong =
        [
            correct with { WhitespaceFirst = correct.WhitespaceFirst with { ThemeDraftRevision = 0 } },
            correct with { ThemeFirst = correct.ThemeFirst with { WhitespaceDraft = null } },
            correct with { StaleWhitespace = correct.StaleWhitespace with { Theme = "system" } },
            correct with { StaleWhitespace = correct.StaleWhitespace with { Whitespace = "minimal" } },
            correct with { RetriedWhitespace = correct.RetriedWhitespace with { Failure = "stale-local-preferences" } },
            correct with { FailedWrite = correct.FailedWrite with { WhitespaceDraft = null } },
            correct with { FailedWrite = correct.FailedWrite with { Whitespace = "minimal" } },
            correct with { RetriedWrite = correct.RetriedWrite with { Whitespace = "normal" } }
        ];
        Assert.All(wrong, observation => Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => WhitespaceAssertions.VerifyAppearanceRecovery(observation)));
    }
}
