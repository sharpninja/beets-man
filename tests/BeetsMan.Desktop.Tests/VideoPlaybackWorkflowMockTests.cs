using Xunit;
using Xunit.Sdk;
using static BeetsMan.Desktop.Tests.VideoPlaybackWorkflowAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Proves the independent single-audio-source assertions before Task 6 implementation.</summary>
/// <remarks>2026-12-12: Exercise selected recording, embed lifecycle and failed/retired worker results for
/// FR-MUSICVIDEO-001#ac-video-choice, FR-MUSICVIDEO-001#ac-single-source-fallback, FR-PLUGINS-001#ac-visualize,
/// FR-PLUGINS-001#ac-recovery, TR-MUSICVIDEO-ARCH-001#ac-contract and TEST-MUSICVIDEO-001#ac-mock-then-bind.</remarks>
public sealed class VideoPlaybackWorkflowMockTests
{
    /// <summary>Rejects late lookup and preview events after the viewer closes the video choice.</summary>
    /// <remarks>2026-12-26: FR-MUSICVIDEO-001#ac-video-choice and TEST-MUSICVIDEO-001 preserve local playback when a dismissed chooser receives late events.</remarks>
    [Theory]
    [InlineData(true, "lookup-survives-dismissal")]
    [InlineData(false, "preview-survives-dismissal")]
    public void DismissedVideoChoiceRejectsLateEvents(bool pending, string fault)
    {
        static void Verify(bool lookupPending, string? injectedFault)
        {
            var owner = new VideoPlaybackWorkflowFakeOwner(VideoLocalTransport.Playing, null, injectedFault);
            owner.Observe(VideoTestEvent.Enable);
            var request = Assert.IsType<VideoLookupRequest>(owner.Observe(VideoTestEvent.Lookup).PendingLookup);
            var reply = new VideoLookupReply(request, ReadyContribution, VideoLookupOutcome.Matches, [Official, Studio]);
            if (!lookupPending)
                owner.ObserveLookupReply(reply);
            owner.Observe(VideoTestEvent.Cancel);
            var observed = lookupPending ? owner.ObserveLookupReply(reply) : owner.Observe(VideoTestEvent.Preview, Official);
            Assert.True(observed.View == "local", "A dismissed chooser rejects late lookup and preview events.");
            Screen(observed, "local", null, null);
            Playback(observed, VideoLocalTransport.Playing, "local");
            Assert.Null(observed.PendingLookup);
            Effects(observed);
            Authority(observed);
        }

        Verify(pending, null);
        Assert.Contains("A dismissed chooser rejects late lookup and preview events.",
            Assert.ThrowsAny<XunitException>(() => Verify(pending, fault)).Message, StringComparison.Ordinal);
    }

    /// <summary>Rejects a released embed callback and an attempt to save an unattached video.</summary>
    /// <remarks>2026-12-26: FR-MUSICVIDEO-001#ac-video-choice and ac-single-source-fallback, TEST-MUSICVIDEO-001.</remarks>
    [Theory]
    [InlineData("reused-activation", "accept-current-activation", "stale-embed-attempt")]
    [InlineData("failed-replacement-save", "save-failed-replacement", "failed-preview-preference")]
    [InlineData("failed-replacement-save", "skip-replacement-attachment", "replacement-attachment-order")]
    public void VideoWorkflowRejectsStaleEmbedOrUnattachedSave(string scenario, string fault, string witness)
    {
        VideoPlaybackWorkflowScenario.Verify(new(scenario, true), seed => new VideoPlaybackWorkflowFakeOwner(seed.Transport, seed.PreferredVideo));
        var ignored = Assert.ThrowsAny<XunitException>(() =>
            VideoPlaybackWorkflowScenario.Verify(new(scenario, true), seed => new VideoPlaybackWorkflowFakeOwner(seed.Transport, seed.PreferredVideo, fault)));
        Assert.Contains(witness, ignored.Message, StringComparison.Ordinal);
    }

    /// <summary>Runs the same timeline assertions against each deterministic worker and playback fixture.</summary>
    [Theory]
    [InlineData("save-official", true)]
    [InlineData("save-official", false)]
    [InlineData("save-studio", true)]
    [InlineData("save-studio", false)]
    [InlineData("offline", true)]
    [InlineData("offline", false)]
    [InlineData("no-matches", true)]
    [InlineData("no-matches", false)]
    [InlineData("embed-block-official", true)]
    [InlineData("embed-block-official", false)]
    [InlineData("embed-block-studio", true)]
    [InlineData("embed-block-studio", false)]
    [InlineData("autoplay-block-official", true)]
    [InlineData("autoplay-block-official", false)]
    [InlineData("autoplay-block-studio", true)]
    [InlineData("autoplay-block-studio", false)]
    [InlineData("natural-end", true)]
    [InlineData("natural-end", false)]
    [InlineData("worker-exit", true)]
    [InlineData("worker-exit", false)]
    [InlineData("disabled", true)]
    [InlineData("disabled", false)]
    [InlineData("late-lookup", true)]
    [InlineData("late-lookup", false)]
    [InlineData("retired-descriptor", true)]
    [InlineData("retired-descriptor", false)]
    [InlineData("saved-needs-opt-in", false)]
    [InlineData("saved-needs-opt-in", true)]
    [InlineData("stopped-details", false)]
    public void YouTubeVisualizationUsesOneAudioSource(string scenario, bool playing) =>
        VideoPlaybackWorkflowScenario.Verify(new(scenario, playing), seed => new VideoPlaybackWorkflowFakeOwner(seed.Transport, seed.PreferredVideo));

    /// <summary>Rejects incorrect implementations using the same timeline, input and outcome checks.</summary>
    [Theory]
    [InlineData("save-studio", false, "substitute-choice", Studio)]
    [InlineData("save-official", false, "write-other-record", SameTitleVideo)]
    [InlineData("save-official", true, "two-audio-owners", "Paused")]
    [InlineData("save-official", true, "strip-provider-controls", "Assert.True")]
    [InlineData("save-official", false, "download", "Expected: 0")]
    [InlineData("save-official", false, "resume-on-resize", "Paused")]
    [InlineData("offline", false, "resurrect-failed-choices", "Collection")]
    [InlineData("embed-block-studio", false, "forget-failed-choice", Studio)]
    [InlineData("natural-end", false, "always-resume", "Paused")]
    [InlineData("worker-exit", true, "accept-retired-callback", "embed")]
    [InlineData("late-lookup", false, "ignore-lookup-occurrence", "local")]
    [InlineData("retired-descriptor", true, "accept-retired-descriptor", "lookup")]
    [InlineData("saved-needs-opt-in", false, "saved-bypasses-opt-in", "opt-in")]
    [InlineData("save-official", true, "write-once-preference", Official)]
    [InlineData("save-studio", false, "write-once-preference", Studio)]
    [InlineData("save-official", false, "replacement-kept-in-view", Studio)]
    [InlineData("save-studio", true, "replacement-kept-in-view", Official)]
    [InlineData("embed-block-official", true, "retry-blips-transport", "toggle-play-pause")]
    [InlineData("autoplay-block-studio", false, "retry-blips-transport", "toggle-play-pause")]
    [InlineData("save-official", true, "settings-blips-transport", "toggle-play-pause")]
    [InlineData("save-studio", false, "settings-blips-transport", "toggle-play-pause")]
    [InlineData("save-official", false, "ignored-settings-viewport", "700")]
    [InlineData("late-lookup", true, "accept-old-while-current", "lookup")]
    [InlineData("late-lookup", false, "consume-unavailable-contribution", "queue-entry-12")]
    [InlineData("late-lookup", true, "embed-uses-unapproved-activation", RetiredActivation)]
    [InlineData("late-lookup", false, "embed-unlisted-candidate", "choose")]
    [InlineData("natural-end", true, "acquire-before-local-pause", "LocalPaused")]
    [InlineData("worker-exit", true, "restore-before-embed-release", "EmbedReleased")]
    [InlineData("worker-exit", false, "restore-before-embed-release", "EmbedReleased")]
    [InlineData("natural-end", true, "duplicate-release", "EmbedReleased")]
    [InlineData("natural-end", false, "duplicate-release", "EmbedReleased")]
    public void VideoTimelineRejectsIncorrectObservations(string scenario, bool playing, string fault, string witness)
    {
        var error = Assert.ThrowsAny<XunitException>(() =>
            VideoPlaybackWorkflowScenario.Verify(new(scenario, playing), seed => new VideoPlaybackWorkflowFakeOwner(seed.Transport, seed.PreferredVideo, fault)));
        Assert.StartsWith($"[{ExpectedRejection(fault)}]", error.Message);
        Assert.Contains(witness, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("accept-wrong-lookup-token", true, "wrong-lookup-token-keeps-request")]
    [InlineData("accept-wrong-lookup-token", false, "wrong-lookup-token-keeps-request")]
    [InlineData("accept-wrong-lookup-recording", true, "wrong-lookup-recording-keeps-request")]
    [InlineData("accept-wrong-lookup-recording", false, "wrong-lookup-recording-keeps-request")]
    [InlineData("accept-wrong-lookup-occurrence", true, "wrong-lookup-occurrence-keeps-request")]
    [InlineData("accept-wrong-lookup-occurrence", false, "wrong-lookup-occurrence-keeps-request")]
    [InlineData("accept-wrong-ready-descriptor", true, "wrong-ready-descriptor-keeps-request")]
    [InlineData("accept-wrong-ready-descriptor", false, "wrong-ready-descriptor-keeps-request")]
    [InlineData("accept-wrong-ready-activation", true, "wrong-ready-activation-keeps-request")]
    [InlineData("accept-wrong-ready-activation", false, "wrong-ready-activation-keeps-request")]
    public void PendingVideoLookupRejectsEachWrongAuthorityIdentity(string fault, bool playing, string expected) =>
        VerifyWrongPendingOwner(fault, playing, expected);

    [Theory]
    [InlineData("invalid-reply-mutates-queue", true, "video-queue-owner-preserved")]
    [InlineData("invalid-reply-writes-media", false, "video-media-owner-preserved")]
    [InlineData("invalid-reply-imports-media", true, "video-import-owner-untouched")]
    [InlineData("invalid-reply-downloads-media", false, "video-download-owner-untouched")]
    public void InvalidVideoReplyRejectsUnauthorizedOwnerEffects(string fault, bool playing, string expected) =>
        VerifyWrongPendingOwner(fault, playing, expected);

    private static void VerifyWrongPendingOwner(string fault, bool playing, string expected)
    {
        var scenario = new VideoWorkflowCase("late-lookup", playing);
        var error = Assert.ThrowsAny<XunitException>(() =>
            VideoPlaybackWorkflowScenario.Verify(scenario, seed => new VideoPlaybackWorkflowFakeOwner(seed.Transport, seed.PreferredVideo, fault)));
        Assert.StartsWith($"[{expected}]", error.Message);
    }

    internal static string ExpectedRejection(string fault) => fault switch
    {
        "substitute-choice" => "saved-selected-preference",
        "write-other-record" => "cleared-exact-preference",
        "two-audio-owners" => "embed-playback",
        "strip-provider-controls" => "authorized-embed",
        "download" => "passive-transport",
        "resume-on-resize" => "settings-passive-transport",
        "resurrect-failed-choices" => "failed-lookup-no-choices",
        "forget-failed-choice" => "blocked-choice-retained",
        "always-resume" => "restored-local-transport",
        "accept-retired-callback" => "retired-end-no-change",
        "ignore-lookup-occurrence" => "no-revival-after-next",
        "accept-retired-descriptor" => "retired-contribution-keeps-request",
        "saved-bypasses-opt-in" => "saved-preference-obeys-opt-in",
        "write-once-preference" => "replacement-persisted",
        "replacement-kept-in-view" => "replacement-durable-readback",
        "retry-blips-transport" => "blocked-retry-is-passive",
        "settings-blips-transport" => "settings-passive-transport",
        "ignored-settings-viewport" => "settings-requested-viewport",
        "accept-old-while-current" => "older-result-keeps-current-request",
        "consume-unavailable-contribution" => "unavailable-contribution-keeps-request",
        "embed-uses-unapproved-activation" => "authorized-embed",
        "embed-unlisted-candidate" => "unlisted-candidate-has-no-authority",
        "acquire-before-local-pause" => "embed-acquire-order",
        "restore-before-embed-release" => "embed-release-order",
        "duplicate-release" => "repeated-end-no-release",
        _ => throw new ArgumentOutOfRangeException(nameof(fault))
    };
}

/// <summary>Runs immutable video journeys through the same selectable owner and assertion boundary.</summary>
internal static class VideoPlaybackWorkflowScenario
{
    internal static void Verify(VideoWorkflowCase input, Func<VideoWorkflowSeed, IVideoPlaybackWorkflowTestOwner> createOwner)
    {
        var scenario = input.Scenario;
        var initial = scenario == "stopped-details" ? VideoLocalTransport.Stopped :
            input.Playing ? VideoLocalTransport.Playing : VideoLocalTransport.Paused;
        var preferred = scenario == "saved-needs-opt-in" ? Studio : scenario == "stopped-details" ? Official : null;
        var workflow = createOwner(new(initial, preferred));
        var selected = scenario.EndsWith("studio", StringComparison.Ordinal) ? Studio : Official;
        if (scenario == "stopped-details")
        {
            VerifyTrackDetails(workflow, initial, preferred);
            return;
        }

        if (scenario == "saved-needs-opt-in")
        {
            VerifySavedOptIn(workflow, initial);
            return;
        }

        StartOptIn(workflow, initial);
        if (scenario == "reused-activation")
            VerifyReusedActivation(workflow, initial);
        else if (scenario == "failed-replacement-save")
            VerifyFailedReplacement(workflow, initial);
        else if (scenario == "late-lookup")
            VerifyRetiredLookup(workflow, initial);
        else if (scenario == "retired-descriptor")
            VerifyRetiredDescriptor(workflow, initial);
        else if (scenario is "offline" or "no-matches")
            VerifyLookupRetry(workflow, initial, scenario);
        else if (scenario.StartsWith("save-", StringComparison.Ordinal))
            VerifySaveReplaceAndClear(workflow, initial, selected);
        else if (scenario.Contains("block", StringComparison.Ordinal))
            VerifyBlockedPlayer(workflow, initial, selected, scenario.StartsWith("embed", StringComparison.Ordinal) ? "blocked-embed" : "blocked-autoplay");
        else
            VerifyAudioRecovery(workflow, initial, scenario);
    }

    private static void StartOptIn(IVideoPlaybackWorkflowTestOwner workflow, VideoLocalTransport initial)
    {
        var gated = workflow.Observe(VideoTestEvent.Lookup);
        Screen(gated, "opt-in", null, null);
        Assert.Equal(0, gated.LookupRequests);
        Local(gated, initial);
        Local(workflow.Observe(VideoTestEvent.Enable), initial);
    }

    private static void OpenChoices(IVideoPlaybackWorkflowTestOwner workflow, VideoLocalTransport initial, string? saved = null)
    {
        var pending = workflow.Observe(VideoTestEvent.Lookup);
        Screen(pending, "lookup", null, saved);
        Local(pending, initial);
        var request = Assert.IsType<VideoLookupRequest>(pending.PendingLookup);
        var choices = workflow.ObserveLookupReply(new(request, ReadyContribution, VideoLookupOutcome.Matches, [Official, Studio]));
        Screen(choices, "choose", null, saved, null, Official, Studio);
        Local(choices, initial);
    }

    private static void VerifySaveReplaceAndClear(IVideoPlaybackWorkflowTestOwner workflow, VideoLocalTransport initial, string selected)
    {
        OpenChoices(workflow, initial);
        var choiceCancelled = workflow.Observe(VideoTestEvent.Cancel);
        Screen(choiceCancelled, "local", null, null);
        Local(choiceCancelled, initial);
        OpenChoices(workflow, initial);
        ActiveEmbed(workflow.Observe(VideoTestEvent.Preview, selected), initial, selected, null);

        var saved = workflow.Observe(VideoTestEvent.Save);
        Check("saved-selected-preference", () => Screen(saved, "embed", selected, selected));
        VerifyStoredPreference(workflow, selected);
        Playback(saved, VideoLocalTransport.Paused, "embed");
        Effects(saved);
        Authority(saved);
        Local(workflow.Observe(VideoTestEvent.Close), initial, selected);

        VerifyTrackDetails(workflow, initial, selected);
        ActiveEmbed(workflow.Observe(VideoTestEvent.OpenPreferred), initial, selected, selected);
        Local(workflow.Observe(VideoTestEvent.Close), initial, selected);

        var replacement = selected == Official ? Studio : Official;
        OpenChoices(workflow, initial, selected);
        var cancelReplacement = workflow.Observe(VideoTestEvent.Cancel);
        Screen(cancelReplacement, "local", null, selected);
        Local(cancelReplacement, initial);
        OpenChoices(workflow, initial, selected);
        ActiveEmbed(workflow.Observe(VideoTestEvent.Preview, replacement), initial, replacement, selected);
        var cancelPreview = workflow.Observe(VideoTestEvent.Cancel);
        Screen(cancelPreview, "local", null, selected);
        Local(cancelPreview, initial, replacement);
        ActiveEmbed(workflow.Observe(VideoTestEvent.OpenPreferred), initial, selected, selected);
        Local(workflow.Observe(VideoTestEvent.Close), initial, selected);

        OpenChoices(workflow, initial, selected);
        ActiveEmbed(workflow.Observe(VideoTestEvent.Preview, replacement), initial, replacement, selected);
        var replaced = workflow.Observe(VideoTestEvent.Save);
        Check("replacement-persisted", () =>
        {
            Screen(replaced, "embed", replacement, replacement);
            Playback(replaced, VideoLocalTransport.Paused, "embed");
            Effects(replaced);
            Authority(replaced);
        });
        Check("replacement-durable-readback", () => VerifyStoredPreference(workflow, replacement));
        Local(workflow.Observe(VideoTestEvent.Close), initial, replacement);
        var reopenedDetails = workflow.Observe(VideoTestEvent.ReopenTrackDetails);
        Check("replacement-persisted", () => Screen(reopenedDetails, "tags", null, replacement));
        VerifyStoredPreference(workflow, replacement);
        Local(reopenedDetails, initial);
        ActiveEmbed(workflow.Observe(VideoTestEvent.OpenPreferred), initial, replacement, replacement);
        Local(workflow.Observe(VideoTestEvent.Close), initial, replacement);

        var details = workflow.Observe(VideoTestEvent.ReopenTrackDetails);
        Screen(details, "tags", null, replacement);
        Local(details, initial);
        var options = workflow.Observe(VideoTestEvent.PlaybackOptions);
        Screen(options, "playback-options", null, replacement);
        Local(options, initial);
        var cleared = workflow.Observe(VideoTestEvent.Clear);
        Check("cleared-exact-preference", () => Screen(cleared, "tags", null, null));
        VerifyStoredPreference(workflow, null);
        Local(cleared, initial);
        VerifyTrackDetails(workflow, initial, null);
    }

    private static void VerifyStoredPreference(IVideoPlaybackWorkflowTestOwner workflow, string? video)
    {
        Assert.Equal(video, workflow.ReadStoredPreference(OriginalRecording));
        Assert.Equal(SameTitleVideo, workflow.ReadStoredPreference(SameTitleRecording));
    }

    private static void VerifyTrackDetails(IVideoPlaybackWorkflowTestOwner workflow, VideoLocalTransport initial, string? saved)
    {
        var routes = new (VideoTestEvent Event, string View)[]
        {
            (VideoTestEvent.Tags, "tags"), (VideoTestEvent.Versions, "versions"),
            (VideoTestEvent.ConfirmVersion, "versions"), (VideoTestEvent.CancelVersion, "versions"),
            (VideoTestEvent.PlaybackOptions, "playback-options"),
        };
        foreach (var (operation, view) in routes)
        {
            var current = workflow.Observe(operation);
            Screen(current, view, null, saved);
            Local(current, initial);
        }
        VerifySettingsVisit(workflow, initial, saved);
        foreach (var operation in new[] { VideoTestEvent.SaveTag, VideoTestEvent.Tags })
        {
            var tags = workflow.Observe(operation);
            Screen(tags, "tags", null, saved);
            Local(tags, initial);
        }
    }

    private static void VerifySettingsVisit(IVideoPlaybackWorkflowTestOwner workflow, VideoLocalTransport initial, string? saved)
    {
        CheckSettings(workflow.Observe(VideoTestEvent.OpenLoudnessSettings), SettingsWideWidth, "wide");
        CheckSettings(workflow.ResizeSettings(SettingsCompactWidth), SettingsCompactWidth, "compact");
        CheckSettings(workflow.ResizeSettings(SettingsWideWidth), SettingsWideWidth, "wide");
        var closed = workflow.Observe(VideoTestEvent.CloseLoudnessSettings);
        Screen(closed, "playback-options", null, saved);
        Assert.Null(closed.Settings);
        Check("settings-passive-transport", () => Local(closed, initial));

        void CheckSettings(VideoWorkflowObservation observation, int width, string layout)
        {
            Screen(observation, "loudness-settings", null, saved);
            Check("settings-requested-viewport", () => Assert.Equal(new VideoSettingsViewport(width, layout), observation.Settings));
            Check("settings-passive-transport", () => Local(observation, initial));
        }
    }

    private static void VerifyRetiredLookup(IVideoPlaybackWorkflowTestOwner workflow, VideoLocalTransport initial)
    {
        var pending = workflow.Observe(VideoTestEvent.Lookup);
        Screen(pending, "lookup", null, null);
        Local(pending, initial);
        var previousRequest = Assert.IsType<VideoLookupRequest>(pending.PendingLookup);
        Assert.Equal(new VideoLookupRequest(1, OriginalRecording, OriginalOccurrence), previousRequest);
        var next = workflow.Observe(VideoTestEvent.Next);
        NextLocal(next, initial);
        Effects(next, "next");
        Authority(next);
        var oldReply = new VideoLookupReply(previousRequest, ReadyContribution, VideoLookupOutcome.Matches, [Official, Studio]);
        var retired = workflow.ObserveLookupReply(oldReply);
        Check("no-revival-after-next", () =>
        {
            Screen(retired, "local", null, null);
            Assert.Null(retired.PendingLookup);
            NextLocal(retired, initial);
            Effects(retired);
            Authority(retired);
        });

        var current = workflow.Observe(VideoTestEvent.Lookup);
        var currentRequest = new VideoLookupRequest(2, NextRecording, NextOccurrence);
        VerifyPending(current);
        Check("older-result-keeps-current-request", () => VerifyPending(workflow.ObserveLookupReply(oldReply)));
        Check("unavailable-contribution-keeps-request", () =>
            VerifyPending(workflow.ObserveLookupReply(new(currentRequest, UnavailableContribution, VideoLookupOutcome.Matches, [NextOfficial]))));
        Check("retired-contribution-keeps-request", () =>
            VerifyPending(workflow.ObserveLookupReply(new(currentRequest, RetiredContribution, VideoLookupOutcome.Matches, [NextOfficial]))));

        var authorizedReply = new VideoLookupReply(currentRequest, ReadyContribution, VideoLookupOutcome.Matches, [NextOfficial, NextStudio]);
        RejectReadyReply(authorizedReply with { Request = currentRequest with { Id = previousRequest.Id } },
            "wrong-lookup-token-keeps-request");
        RejectReadyReply(authorizedReply with { Request = currentRequest with { Recording = previousRequest.Recording } },
            "wrong-lookup-recording-keeps-request");
        RejectReadyReply(authorizedReply with { Request = currentRequest with { Occurrence = previousRequest.Occurrence } },
            "wrong-lookup-occurrence-keeps-request");
        RejectReadyReply(authorizedReply with { Contribution = ReadyContribution with { DescriptorId = RetiredContribution.DescriptorId } },
            "wrong-ready-descriptor-keeps-request");
        RejectReadyReply(authorizedReply with { Contribution = ReadyContribution with { ActivationId = RetiredActivation } },
            "wrong-ready-activation-keeps-request");

        var matching = workflow.ObserveLookupReply(authorizedReply);
        Screen(matching, "choose", null, null, null, NextOfficial, NextStudio);
        Assert.Null(matching.PendingLookup);
        NextLocal(matching, initial);
        Effects(matching);
        Authority(matching);
        var unlisted = workflow.Observe(VideoTestEvent.Preview, Studio);
        Check("unlisted-candidate-has-no-authority", () =>
        {
            Screen(unlisted, "choose", null, null, null, NextOfficial, NextStudio);
            NextLocal(unlisted, initial);
            Effects(unlisted);
            Authority(unlisted);
        });
        ActiveEmbed(workflow.Observe(VideoTestEvent.Preview, NextStudio), initial, NextStudio, null, NextRecording, NextOccurrence, NextPosition);

        void RejectReadyReply(VideoLookupReply reply, string guard)
        {
            var rejected = workflow.ObserveLookupReply(reply);
            Check(guard, () => VerifyPendingView(rejected));
            Effects(rejected);
            Authority(rejected);

            // Candidate names alone carry no authority while the exact request is still outstanding.
            var prematurePreview = workflow.Observe(VideoTestEvent.Preview, NextStudio);
            Check(guard, () => VerifyPendingView(prematurePreview));
            Effects(prematurePreview);
            Authority(prematurePreview);
        }

        void VerifyPending(VideoWorkflowObservation observation)
        {
            VerifyPendingView(observation);
            Effects(observation);
            Authority(observation);
        }

        void VerifyPendingView(VideoWorkflowObservation observation)
        {
            Screen(observation, "lookup", null, null);
            Assert.Equal(currentRequest, observation.PendingLookup);
            Assert.Equal(2, observation.LookupRequests);
            NextLocal(observation, initial);
        }
    }

    private static void VerifyRetiredDescriptor(IVideoPlaybackWorkflowTestOwner workflow, VideoLocalTransport initial)
    {
        var pending = workflow.Observe(VideoTestEvent.Lookup);
        Screen(pending, "lookup", null, null);
        Local(pending, initial);
        var request = Assert.IsType<VideoLookupRequest>(pending.PendingLookup);
        var ignored = workflow.ObserveLookupReply(new(request, RetiredContribution, VideoLookupOutcome.Matches, [Studio]));
        Check("retired-contribution-keeps-request", () =>
        {
            Screen(ignored, "lookup", null, null);
            Assert.Equal(request, ignored.PendingLookup);
            Local(ignored, initial);
        });
        var accepted = workflow.ObserveLookupReply(new(request, ReadyContribution, VideoLookupOutcome.Matches, [Official, Studio]));
        Screen(accepted, "choose", null, null, null, Official, Studio);
        Local(accepted, initial);
        ActiveEmbed(workflow.Observe(VideoTestEvent.Preview, Studio), initial, Studio, null);
    }

    private static void VerifySavedOptIn(IVideoPlaybackWorkflowTestOwner workflow, VideoLocalTransport initial)
    {
        var disabled = workflow.Observe(VideoTestEvent.OpenPreferred);
        Check("saved-preference-obeys-opt-in", () => Screen(disabled, "opt-in", null, Studio));
        Assert.Equal(0, disabled.LookupRequests);
        Local(disabled, initial);
        Local(workflow.Observe(VideoTestEvent.Enable), initial);
        ActiveEmbed(workflow.Observe(VideoTestEvent.OpenPreferred), initial, Studio, Studio);
    }

    private static void VerifyLookupRetry(IVideoPlaybackWorkflowTestOwner workflow, VideoLocalTransport initial, string failure)
    {
        var outcome = failure == "offline" ? VideoLookupOutcome.Offline : VideoLookupOutcome.NoMatches;
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var request = workflow.Observe(VideoTestEvent.OpenPreferred);
            Assert.Equal(attempt, request.LookupRequests);
            Screen(request, "lookup", null, null);
            Local(request, initial);
            var pending = Assert.IsType<VideoLookupRequest>(request.PendingLookup);
            var response = workflow.ObserveLookupReply(new(pending, ReadyContribution, outcome, []));
            Check("failed-lookup-no-choices", () => Screen(response, "lookup-failed", null, null, failure));
            Local(response, initial);
            Local(workflow.Observe(VideoTestEvent.Close), initial);
        }

        var next = workflow.Observe(VideoTestEvent.OpenPreferred);
        Assert.Equal(3, next.LookupRequests);
        Screen(next, "lookup", null, null);
        Local(next, initial);
        var current = Assert.IsType<VideoLookupRequest>(next.PendingLookup);
        var success = workflow.ObserveLookupReply(new(current, ReadyContribution, VideoLookupOutcome.Matches, [Official, Studio]));
        Screen(success, "choose", null, null, null, Official, Studio);
        Local(success, initial);
    }

    private static void VerifyBlockedPlayer(IVideoPlaybackWorkflowTestOwner workflow, VideoLocalTransport initial, string selected, string reason)
    {
        OpenChoices(workflow, initial);
        var blocked = workflow.Observe(VideoTestEvent.Preview, $"{selected}|{reason}");
        Screen(blocked, "embed-failed", selected, null, reason, Official, Studio);
        Local(blocked, initial);
        var back = workflow.Observe(VideoTestEvent.ReturnChoices);
        Check("blocked-choice-retained", () => Screen(back, "choose", selected, null, null, Official, Studio));
        Local(back, initial);
        var blockedAgain = workflow.Observe(VideoTestEvent.Preview, $"{selected}|{reason}");
        Screen(blockedAgain, "embed-failed", selected, null, reason, Official, Studio);
        Check("blocked-retry-is-passive", () => Local(blockedAgain, initial));
        var dismissed = workflow.Observe(VideoTestEvent.Close);
        Screen(dismissed, "local", null, null);
        Local(dismissed, initial);
    }

    private static void VerifyAudioRecovery(IVideoPlaybackWorkflowTestOwner workflow, VideoLocalTransport initial, string scenario)
    {
        OpenChoices(workflow, initial);
        var active = workflow.Observe(VideoTestEvent.Preview, Studio);
        ActiveEmbed(active, initial, Studio, null);
        var identity = Assert.IsType<VideoEmbedIdentity>(active.EmbedIdentity);
        var retiredIdentity = identity with { ActivationId = RetiredActivation };
        var retired = workflow.ObserveEmbedEnded(retiredIdentity);
        Check("retired-end-no-change", () =>
        {
            Screen(retired, "embed", Studio, null);
            Playback(retired, VideoLocalTransport.Paused, "embed");
            Effects(retired);
            Authority(retired);
        });
        var disabled = scenario == "disabled";
        var workerExited = scenario == "worker-exit";
        var reason = disabled ? "disabled" : workerExited ? "worker-exited" : null;
        var restored = disabled ? workflow.Observe(VideoTestEvent.Disable) : workflow.ObserveEmbedEnded(identity, workerExited);
        Screen(restored, "local", null, null, reason);
        Local(restored, initial, Studio);
        Check("repeated-end-no-release", () =>
        {
            Local(workflow.ObserveEmbedEnded(identity), initial);
            Local(workflow.ObserveEmbedEnded(retiredIdentity), initial);
        });
    }

    private static void VerifyReusedActivation(IVideoPlaybackWorkflowTestOwner workflow, VideoLocalTransport initial)
    {
        OpenChoices(workflow, initial);
        var first = workflow.Observe(VideoTestEvent.Preview, Studio);
        ActiveEmbed(first, initial, Studio, null);
        var prior = Assert.IsType<VideoEmbedIdentity>(first.EmbedIdentity);
        Local(workflow.Observe(VideoTestEvent.Close), initial, Studio);
        OpenChoices(workflow, initial);
        var second = workflow.Observe(VideoTestEvent.Preview, Official);
        ActiveEmbed(second, initial, Official, null);
        var current = Assert.IsType<VideoEmbedIdentity>(second.EmbedIdentity);
        Assert.Equal(prior.ActivationId, current.ActivationId);
        Assert.NotEqual(prior.Attempt, current.Attempt);
        Check("stale-embed-attempt", () =>
        {
            foreach (var workerExit in new[] { false, true })
            {
                var late = workflow.ObserveEmbedEnded(prior, workerExit);
                Screen(late, "embed", Official, null);
                Embed(late, Official, ReadyContribution);
                Playback(late, VideoLocalTransport.Paused, "embed");
                Effects(late);
                Authority(late);
            }
        });
        Local(workflow.ObserveEmbedEnded(current), initial, Official);
    }

    private static void VerifyFailedReplacement(IVideoPlaybackWorkflowTestOwner workflow, VideoLocalTransport initial)
    {
        OpenChoices(workflow, initial);
        var first = workflow.Observe(VideoTestEvent.Preview, Studio);
        ActiveEmbed(first, initial, Studio, null);
        var failed = workflow.Observe(VideoTestEvent.Preview, $"{Official}|blocked-embed");
        Assert.Equal(first.EmbedIdentity, failed.EmbedIdentity);
        var saved = workflow.Observe(VideoTestEvent.Save);
        Check("failed-preview-preference", () =>
        {
            Assert.Null(workflow.ReadStoredPreference(OriginalRecording));
            Screen(saved, "embed-failed", Official, null, "blocked-embed", Official, Studio);
        });
        Embed(saved, Studio, ReadyContribution);
        Playback(saved, VideoLocalTransport.Paused, "embed");
        Effects(saved);
        Authority(saved);

        var replacement = workflow.Observe(VideoTestEvent.Preview, Official);
        var oldIdentity = Assert.IsType<VideoEmbedIdentity>(first.EmbedIdentity);
        var newIdentity = Assert.IsType<VideoEmbedIdentity>(replacement.EmbedIdentity);
        Assert.Equal(oldIdentity.ActivationId, newIdentity.ActivationId);
        Assert.NotEqual(oldIdentity.Attempt, newIdentity.Attempt);
        Check("replacement-attachment-order", () => Authority(replacement,
            new(VideoAuthorityKind.EmbedReleased, 0, Video: Studio, Contribution: ReadyContribution),
            new(VideoAuthorityKind.EmbedAcquired, 1, Video: Official, Contribution: ReadyContribution)));
        Playback(replacement, VideoLocalTransport.Paused, "embed");
        Effects(replacement);
        var late = workflow.ObserveEmbedEnded(oldIdentity, workerExited: true);
        Embed(late, Official, ReadyContribution);
        Playback(late, VideoLocalTransport.Paused, "embed");
        Effects(late);
        Authority(late);
        var accepted = workflow.Observe(VideoTestEvent.Save);
        Screen(accepted, "embed", Official, Official);
        VerifyStoredPreference(workflow, Official);
        Effects(accepted);
        Authority(accepted);
        Local(workflow.ObserveEmbedEnded(newIdentity), initial, Official);
    }

    private static string LocalOwner(VideoLocalTransport transport) => transport == VideoLocalTransport.Playing ? "local" : "none";

    private static void NextLocal(VideoWorkflowObservation value, VideoLocalTransport initial)
    {
        Playback(value, initial, LocalOwner(initial), NextRecording, NextOccurrence, NextPosition);
        Assert.Null(value.EmbeddedVideo);
        Assert.Null(value.EmbeddedContribution);
    }

    private static void Local(VideoWorkflowObservation value, VideoLocalTransport initial, string? releasedVideo = null)
    {
        if (releasedVideo is null)
        {
            Check("passive-transport", () =>
            {
                Playback(value, initial, LocalOwner(initial));
                Assert.Null(value.EmbeddedVideo);
                Assert.Null(value.EmbeddedContribution);
                Effects(value);
                Authority(value);
            });
            return;
        }

        Check("restored-local-transport", () =>
        {
            Playback(value, initial, LocalOwner(initial));
            Assert.Null(value.EmbeddedVideo);
            Assert.Null(value.EmbeddedContribution);
            Effects(value, initial == VideoLocalTransport.Playing ? ["resume-local"] : []);
        });
        var release = new VideoAuthorityTransition(VideoAuthorityKind.EmbedReleased, 0, Video: releasedVideo, Contribution: ReadyContribution);
        var restore = new VideoAuthorityTransition(VideoAuthorityKind.LocalRestored, initial == VideoLocalTransport.Playing ? 1 : 0, initial);
        Check("embed-release-order", () => Authority(value, release, restore));
    }

    private static void ActiveEmbed(VideoWorkflowObservation value, VideoLocalTransport initial, string selected, string? saved,
        string recording = OriginalRecording, string occurrence = OriginalOccurrence, TimeSpan? position = null)
    {
        Screen(value, "embed", selected, saved);
        Check("embed-playback", () => Playback(value, VideoLocalTransport.Paused, "embed", recording, occurrence, position));
        Check("authorized-embed", () => Embed(value, selected, ReadyContribution));
        Effects(value, initial == VideoLocalTransport.Playing ? ["pause-local"] : []);
        var acquired = new VideoAuthorityTransition(VideoAuthorityKind.EmbedAcquired, 1, Video: selected, Contribution: ReadyContribution);
        Check("embed-acquire-order", () => Authority(value, initial == VideoLocalTransport.Playing
            ? [new(VideoAuthorityKind.LocalPaused, 0, VideoLocalTransport.Paused), acquired] : [acquired]));
    }
}
