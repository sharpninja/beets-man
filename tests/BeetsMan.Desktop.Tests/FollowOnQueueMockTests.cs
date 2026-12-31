using Xunit;
using Xunit.Sdk;
using BeetsMan.Testing;
using static BeetsMan.Desktop.Tests.FollowOnQueueAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Exercises the Task 6 queue contracts through independent, test-owned fixtures.</summary>
/// <remarks>2026-12-12: FR-PLAYQUEUE-001, TR-PLAYQUEUE-ARCH-001 and TEST-PLAYQUEUE-001.
/// Planned cases QueueModesPreserveOccurrenceAndChecks, DiscPlaybackSelectsAlbumMode and FullScreenQueueTogglePreservesPlayback.</remarks>
public sealed class FollowOnQueueMockTests
{
    /// <summary>Proves the Manual label, explicit action and checked-only start assertions before mounting the real controls.</summary>
    /// <remarks>2026-12-29: Establish the negative controls for FR-PLAYQUEUE-001#ac-checked-occurrence and ac-mode-order.</remarks>
    [Fact]
    public void ManualQueueShowsModeAndExplicitPlayChecked()
    {
        var owner = new FollowOnQueueFake();
        owner.OpenManual(null, new("first", "repeat"), new("second", "repeat"));
        owner.Toggle("first", false);
        owner.Toggle("second", false);
        owner.Observe();
        var exhausted = owner.Result();
        owner.Toggle("second", true);
        owner.Observe();
        var rechecked = owner.Result();
        owner.Start();
        owner.Observe();
        var started = owner.Result();
        var visible = new ManualQueueScreenAssertions.Observation("Manual queue · 2 tracks", "Play checked", true,
            exhausted.States[^1].Entries.Any(entry => entry.IsChecked), rechecked.States[^1].Entries.Any(entry => entry.IsChecked),
            rechecked.Effects.Count(effect => effect.StartsWith("play:", StringComparison.Ordinal)),
            started.Effects.Count(effect => effect.StartsWith("play:", StringComparison.Ordinal)),
            started.States[^1].Transport.ActiveEntry);
        ManualQueueScreenAssertions.Verify(visible, "second");

        Assert.ThrowsAny<XunitException>(() => ManualQueueScreenAssertions.Verify(visible with { ModeLabel = "2 tracks" }, "second"));
        Assert.ThrowsAny<XunitException>(() => ManualQueueScreenAssertions.Verify(visible with { ActionVisible = false }, "second"));
        Assert.ThrowsAny<XunitException>(() => ManualQueueScreenAssertions.Verify(visible with { EnabledBeforeRecheck = true }, "second"));
        Assert.ThrowsAny<XunitException>(() => ManualQueueScreenAssertions.Verify(visible with { StartsBeforeClick = 1 }, "second"));
        Assert.ThrowsAny<XunitException>(() => ManualQueueScreenAssertions.Verify(visible with { ActiveOccurrence = "first" }, "second"));
    }

    /// <summary>Rejects a foreign native lookup even if the wrong catalog contains the same Item and Album IDs.</summary>
    /// <remarks>2026-12-29: Prove the native Album owner witness before binding the real playback entry for TEST-PLAYQUEUE-001#ac-mock-then-bind.</remarks>
    [Fact]
    public void AlbumPlaybackRejectsChangedOwnerBeforeRecordingLookup()
    {
        (string Code, int RecordingLookups, int AudioStarts) StaleAlbumMock(bool consultsForeignOwner) =>
            ("album-playback-owner-changed", consultsForeignOwner ? 1 : 0, 0);

        var expected = StaleAlbumMock(consultsForeignOwner: false);
        NativeAlbumPlaybackAssertions.VerifyStaleOwner(expected.Code, expected.RecordingLookups, expected.AudioStarts);
        var wrong = StaleAlbumMock(consultsForeignOwner: true);
        Assert.ThrowsAny<XunitException>(() => NativeAlbumPlaybackAssertions.VerifyStaleOwner(wrong.Code, wrong.RecordingLookups, wrong.AudioStarts));
        Assert.ThrowsAny<XunitException>(() => NativeAlbumPlaybackAssertions.VerifyStaleOwner(expected.Code, 0, 1));
    }

    /// <summary>Checks source order, distinct repeats and durable scoped restart.</summary>
    [Theory]
    [InlineData("mode-order")]
    [InlineData("manual-return-eligible")]
    [InlineData("manual-return-exhausted")]
    [InlineData("eligibility")]
    [InlineData("manual-restart")]
    [InlineData("legacy-unique")]
    [InlineData("legacy-ambiguous")]
    [InlineData("album-isolation")]
    [InlineData("album-repeat-independence")]
    [InlineData("playlist-reload")]
    public void QueueModesPreserveOccurrenceAndChecks(string scenario)
    {
        var (expected, observed) = FollowOnQueueScenario.Run(scenario, () => new FollowOnQueueFake());
        Verify(expected, observed);
    }

    /// <summary>Discriminates physical disc playback from catalog playback and validates layout-scoped recovery.</summary>
    [Theory]
    [InlineData("disc-from-playlist")]
    [InlineData("disc-from-manual")]
    [InlineData("disc-restart")]
    [InlineData("disc-all-unchecked-reopen")]
    [InlineData("disc-unavailable")]
    public void DiscPlaybackSelectsAlbumMode(string scenario)
    {
        var (expected, observed) = FollowOnQueueScenario.Run(scenario, () => new FollowOnQueueFake());
        Verify(expected, observed);
    }

    /// <summary>Observes the same live, uninterrupted queue in both full-screen surfaces.</summary>
    [Theory]
    [InlineData("screen-album")]
    [InlineData("screen-playlist")]
    [InlineData("screen-manual")]
    [InlineData("screen-disc")]
    public void FullScreenQueueTogglePreservesPlayback(string scenario)
    {
        var (expected, observed) = FollowOnQueueScenario.Run(scenario, () => new FollowOnQueueFake());
        Verify(expected, observed);
    }

    /// <summary>Rejects deliberately wrong observations with the same assertions used for expected behavior.</summary>
    /// <remarks>2026-12-24: FR-PLAYQUEUE-001#ac-fullscreen-queue and TEST-PLAYQUEUE-001 reject a visualizer queue that fails to reopen for every source.</remarks>
    [Theory]
    [InlineData("mode-order", "order", "occurrence order")]
    [InlineData("manual-return-eligible", "retain-stale-album-transport", "playback occurrence")]
    [InlineData("manual-return-exhausted", "retain-stale-album-transport", "playback occurrence")]
    [InlineData("manual-restart", "collapse-repeat-checks", "occurrence check states")]
    [InlineData("manual-restart", "erase-album", "album contexts")]
    [InlineData("legacy-unique", "invent-album", "album contexts")]
    [InlineData("manual-restart", "other-catalog", "native catalog binding")]
    [InlineData("manual-restart", "other-library", "native catalog binding")]
    [InlineData("manual-restart", "lookup-before-bind", "Ordered external effects")]
    [InlineData("legacy-ambiguous", "discard-ambiguous", "unresolved checkpoint")]
    [InlineData("legacy-unique", "unchecked-default", "occurrence check states")]
    [InlineData("eligibility", "do-not-stop", "playback occurrence")]
    [InlineData("playlist-reload", "retain-previous-load", "occurrence check states")]
    [InlineData("album-isolation", "leak-other-album-check", "occurrence check states")]
    [InlineData("disc-from-playlist", "keep-playlist-mode", "mode and source")]
    [InlineData("disc-from-playlist", "write-playlist-on-disc-switch", "zero saved-playlist writes")]
    [InlineData("disc-from-manual", "catalog-substitute", "optical track")]
    [InlineData("disc-restart", "drive-scoped", "occurrence check states")]
    [InlineData("disc-restart", "lose-disc-source-choices-on-reopen", "occurrence check states")]
    [InlineData("disc-all-unchecked-reopen", "discard-all-unchecked-disc-choices", "occurrence check states")]
    [InlineData("disc-all-unchecked-reopen", "resume-on-recheck", "playback occurrence")]
    [InlineData("disc-unavailable", "attempt-transport", "Ordered external effects")]
    [InlineData("screen-playlist", "stale-surface", "occurrence check states")]
    [InlineData("screen-manual", "separate-session", "same live queue session")]
    [InlineData("screen-album", "exit-fullscreen", "selected surface full-screen")]
    [InlineData("screen-disc", "attempt-transport", "Ordered external effects")]
    [InlineData("mode-order", "reverse-saved-playlist", "exact saved identities and order")]
    [InlineData("mode-order", "rewrite-saved-playlist", "zero saved-playlist writes")]
    [InlineData("eligibility", "resume-on-recheck", "playback occurrence")]
    [InlineData("eligibility", "transport-on-recheck", "zero transport commands before explicit Play checked")]
    [InlineData("manual-restart", "lookup-wrong-library", "Ordered external effects")]
    [InlineData("manual-restart", "discard-wrong-library-checkpoint", "exact original checkpoint retained")]
    [InlineData("album-isolation", "share-same-library-album-checks", "occurrence check states")]
    [InlineData("album-isolation", "lose-persisted-album-checks", "occurrence check states")]
    [InlineData("album-repeat-independence", "merge-album-occurrence-checks", "occurrence check states")]
    [InlineData("album-repeat-independence", "alias-persisted-album-members", "queue readback 1: occurrence check states")]
    [InlineData("screen-album", "couple-visibility", "independent queue visibility")]
    [InlineData("screen-manual", "hide-play-control", "applicable Play or Pause control")]
    [InlineData("screen-playlist", "hide-pause-control", "applicable Play or Pause control")]
    [InlineData("eligibility", "stop-before-final-uncheck", "after-unchecking-playing-occurrence: Playback must continue until the final checked occurrence")]
    [InlineData("album-isolation", "partition-native-album-by-catalog", "queue readback 4: occurrence check states")]
    [InlineData("album-isolation", "persist-native-choice-by-occurrence", "queue readback 6: occurrence check states")]
    [InlineData("album-isolation", "omit-native-album-library", "queue readback 1: occurrence check states")]
    [InlineData("screen-album", "stale-now-playing", "occurrence check states")]
    [InlineData("screen-manual", "disable-play-control", "applicable Play or Pause control and enable it")]
    [InlineData("screen-disc", "disable-pause-control", "applicable Play or Pause control and enable it")]
    [InlineData("eligibility", "play-on-initial-uncheck", "initial-uncheck-before-start: Unchecking before Start must leave the audio stopped")]
    [InlineData("eligibility", "play-on-active-recheck", "playing-recheck-before-start: Rechecking during playback must retain the active occurrence")]
    [InlineData("screen-playlist", "same-value-queue-decoy", "same live queue session and instance binding")]
    [InlineData("screen-disc", "visualizer-exits-fullscreen", "selected surface full-screen")]
    [InlineData("disc-restart", "discard-optical-on-native-restore", "exact original checkpoint retained")]
    [InlineData("screen-album", "visualizer-stays-hidden-after-hide", "independent queue visibility")]
    [InlineData("screen-playlist", "visualizer-stays-hidden-after-hide", "independent queue visibility")]
    [InlineData("screen-manual", "visualizer-stays-hidden-after-hide", "independent queue visibility")]
    [InlineData("screen-disc", "visualizer-stays-hidden-after-hide", "independent queue visibility")]
    public void RejectsWrongQueueBehaviors(string scenario, string defect, string reason)
    {
        var (expected, observed) = FollowOnQueueScenario.Run(scenario, () => new FollowOnQueueFake());
        Verify(expected, observed);
        var (faultExpected, wrongOwner) = FollowOnQueueScenario.Run(scenario, () => new FollowOnQueueFake(defect));
        VerifyIsolatedEffect(defect, faultExpected, wrongOwner);
        var rejected = Assert.ThrowsAny<XunitException>(() => Verify(faultExpected, wrongOwner));
        Assert.Contains(reason, rejected.Message, StringComparison.Ordinal);
    }

    /// <summary>Refuses native albums whose repeated members cannot be identified independently.</summary>
    /// <remarks>2026-12-26: FR-PLAYQUEUE-001#ac-checked-occurrence and ac-check-persistence require distinct durable member identity.</remarks>
    [Theory]
    [InlineData(null, null)]
    [InlineData("member-a", null)]
    [InlineData("member-a", "member-a")]
    public void RejectsAmbiguousMembershipBeforeOpeningAlbum(string? firstMember, string? secondMember)
    {
        var owner = new FollowOnQueueFake();
        var scope = new Scope("home-library", "home-catalog");
        owner.AddAlbum(scope, "duplicate-album",
            new(new Entry("a", "same-track", AlbumMember: firstMember), 1, 1),
            new(new Entry("b", "same-track", AlbumMember: secondMember), 1, 2));
        var failure = Assert.Throws<InvalidOperationException>(() => owner.OpenAlbum(scope, "duplicate-album"));
        Assert.Contains("distinct durable membership identities", failure.Message, StringComparison.Ordinal);
        Assert.Empty(owner.Result().Effects);
    }

    private static void VerifyIsolatedEffect(string defect, Observations expected, Observations actual)
    {
        if (defect is "stop-before-final-uncheck" or "play-on-initial-uncheck" or "play-on-active-recheck")
        {
            Assert.Equal(expected.Effects, actual.Effects);
            var final = actual.TransportReads![^1];
            var wanted = expected.TransportReads![^1];
            Assert.Equal(wanted.Commands, final.Commands);
            Assert.Equal(wanted.Audio, final.Audio);
            Assert.Equal(wanted.QueueTransport, final.QueueTransport);
            Assert.Equal(wanted.EligibleOccurrences, final.EligibleOccurrences);
        }
        if (defect == "visualizer-stays-hidden-after-hide")
        {
            var changed = expected.Frames.Zip(actual.Frames).Where(pair => pair.First.IsVisible != pair.Second.IsVisible).ToArray();
            Assert.Equal(2, changed.Length);
            Assert.All(changed, pair =>
            {
                Assert.Equal(Surface.Visualizer, pair.Second.Surface);
                Assert.True(pair.First.IsVisible);
                Assert.False(pair.Second.IsVisible);
            });
            var corrected = actual.Frames.Zip(expected.Frames).Select(pair => pair.First with { IsVisible = pair.Second.IsVisible }).ToArray();
            Verify(expected, actual with { Frames = corrected });
        }
        if (defect == "same-value-queue-decoy")
        {
            Assert.Contains(actual.Frames, frame => frame.Surface == Surface.Visualizer && !ReferenceEquals(frame.QueueInstance, actual.LiveQueueInstance));
            // Restrict this comparison to value observations to show that the real binding is the only difference.
            var valueOnly = actual.Frames.Select(frame => frame with { QueueInstance = actual.LiveQueueInstance }).ToArray();
            Verify(expected, actual with { Frames = valueOnly });
        }
        var correctSurface = defect switch
        {
            "stale-surface" or "hide-play-control" or "disable-pause-control" or "separate-session"
                or "same-value-queue-decoy" or "visualizer-exits-fullscreen" => Surface.NowPlaying,
            "stale-now-playing" or "hide-pause-control" or "disable-play-control" or "exit-fullscreen" => Surface.Visualizer,
            _ => (Surface?)null
        };
        if (correctSurface is { } surface)
        {
            Verify(expected with { Frames = expected.Frames.Where(frame => frame.Surface == surface).ToArray() },
                actual with { Frames = actual.Frames.Where(frame => frame.Surface == surface).ToArray() });
        }
    }
}
