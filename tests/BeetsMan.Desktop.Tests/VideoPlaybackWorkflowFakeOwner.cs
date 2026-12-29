using System.Security.Cryptography;
using static BeetsMan.Desktop.Tests.VideoPlaybackWorkflowAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Exposes independent fake worker, saved preferences, embed state and playback observations to the pre-code oracle.</summary>
/// <remarks>2026-12-12: Model selection, scoped callbacks and audio handoff for FR-MUSICVIDEO-001#ac-video-choice,
/// FR-MUSICVIDEO-001#ac-single-source-fallback, FR-PLUGINS-001#ac-visualize and FR-PLUGINS-001#ac-recovery,
/// TR-MUSICVIDEO-ARCH-001#ac-contract, and TEST-MUSICVIDEO-001#ac-mock-then-bind.</remarks>
internal sealed class VideoPlaybackWorkflowFakeOwner(VideoLocalTransport initialTransport, string? preferred = null, string? fault = null)
    : IVideoPlaybackWorkflowTestOwner
{
    private readonly Dictionary<string, string?> preferences = new(StringComparer.Ordinal)
    {
        [OriginalRecording] = preferred,
        [SameTitleRecording] = SameTitleVideo,
    };

    private readonly List<string> transportCommands = [];
    private readonly AudioAuthority observedAudio = new(initialTransport);
    private readonly QueueOwner queueOwner = new();
    private readonly MediaOwner mediaOwner = new();
    private VideoLocalTransport transport = initialTransport;
    private VideoLocalTransport? priorTransport;
    private string recording = OriginalRecording;
    private string occurrence = OriginalOccurrence;
    private TimeSpan localPosition = OriginalPosition;
    private VideoLookupRequest? pendingLookup;
    private VideoContribution? chosenContribution;
    private string[] authorizedCandidates = [];
    private int lookupRequests;
    private int failedPreviews;
    private bool enabled;
    private string view = "local";
    private string? selected;
    private string? unsavedPreferenceOverlay;
    private string? failure;
    private string[] candidates = [];
    private string? video;
    private VideoContribution? embeddedContribution;
    private VideoEmbedIdentity? embedIdentity;
    private VideoEmbedIdentity? releasedIdentity;
    private int nextEmbedAttempt;
    private string? lastReleasedVideo;
    private VideoContribution? lastReleasedContribution;
    private VideoSettingsViewport? settings;

    /// <summary>Applies one event and snapshots test-owned ports after the event is observed.</summary>
    public VideoWorkflowObservation Observe(VideoTestEvent operation, string? payload = null)
    {
        BeginObservation();
        switch (operation)
        {
            case VideoTestEvent.Enable:
                enabled = true;
                if (fault == "download")
                    mediaOwner.RequestDownload(Official);
                break;
            case VideoTestEvent.Lookup:
                BeginLookup();
                break;
            case VideoTestEvent.Next:
                Release();
                if (fault != "ignore-lookup-occurrence")
                    pendingLookup = null;
                chosenContribution = null;
                authorizedCandidates = [];
                var next = queueOwner.NextAfter(occurrence);
                recording = next.Recording;
                occurrence = next.Occurrence;
                localPosition = NextPosition;
                ResetView("local");
                transportCommands.Add("next");
                break;
            case VideoTestEvent.Preview:
                Preview(payload);
                break;
            case VideoTestEvent.OpenPreferred:
                if ((enabled || fault == "saved-bypasses-opt-in") && ReadSaved() is { } saved)
                {
                    chosenContribution = ReadyContribution;
                    authorizedCandidates = [saved];
                    Preview(saved);
                }
                else
                    BeginLookup();
                break;
            case VideoTestEvent.ReturnChoices:
                if (view == "embed-failed")
                {
                    view = "choose";
                    failure = null;
                    if (fault == "forget-failed-choice")
                        selected = Official;
                }
                break;
            case VideoTestEvent.Save:
                SaveCurrentVideo();
                break;
            case VideoTestEvent.Cancel:
            case VideoTestEvent.Close:
                if (fault != "lookup-survives-dismissal")
                    pendingLookup = null;
                if (fault != "preview-survives-dismissal")
                {
                    chosenContribution = null;
                    authorizedCandidates = [];
                }
                Release();
                ResetView("local");
                break;
            case VideoTestEvent.Clear:
                preferences[recording] = null;
                if (fault == "write-other-record")
                    preferences[SameTitleRecording] = null;
                ResetView("tags");
                break;
            case VideoTestEvent.Tags:
            case VideoTestEvent.SaveTag:
            case VideoTestEvent.ReopenTrackDetails:
                ResetView("tags");
                break;
            case VideoTestEvent.PlaybackOptions:
                ResetView("playback-options");
                break;
            case VideoTestEvent.OpenLoudnessSettings:
                ResetView("loudness-settings");
                settings = new(SettingsWideWidth, "wide");
                if (fault == "settings-blips-transport")
                    transportCommands.Add("toggle-play-pause");
                break;
            case VideoTestEvent.CloseLoudnessSettings:
                ResetView("playback-options");
                break;
            case VideoTestEvent.Versions:
            case VideoTestEvent.ConfirmVersion:
            case VideoTestEvent.CancelVersion:
                ResetView("versions");
                break;
            case VideoTestEvent.Disable:
                enabled = false;
                pendingLookup = null;
                chosenContribution = null;
                authorizedCandidates = [];
                Recover("disabled");
                break;
        }
        return Inspect();
    }

    public VideoWorkflowObservation ResizeSettings(int width)
    {
        BeginObservation();
        if (view == "loudness-settings")
        {
            if (fault != "ignored-settings-viewport")
                settings = new(width, width < 900 ? "compact" : "wide");
            if (fault == "resume-on-resize")
                RestoreTransport(VideoLocalTransport.Playing);
        }
        return Inspect();
    }

    public VideoWorkflowObservation ObserveLookupReply(VideoLookupReply reply)
    {
        BeginObservation();
        CompleteLookup(reply);
        return Inspect();
    }

    /// <summary>Accepts end notifications from the current embed attempt and worker activation.</summary>
    /// <remarks>2026-12-26: FR-MUSICVIDEO-001#ac-single-source-fallback and TEST-MUSICVIDEO-001 reject late notifications under a reused activation.</remarks>
    public VideoWorkflowObservation ObserveEmbedEnded(VideoEmbedIdentity identity, bool workerExited = false)
    {
        BeginObservation();
        if (identity == embedIdentity || fault == "accept-retired-callback" ||
            (fault == "accept-current-activation" && identity.ActivationId == embedIdentity?.ActivationId))
            Recover(workerExited ? "worker-exited" : null);
        else if (fault == "duplicate-release" && identity == releasedIdentity &&
            lastReleasedContribution is { } released && lastReleasedVideo is not null)
            observedAudio.Release(lastReleasedVideo, released);
        return Inspect();
    }

    public string? ReadStoredPreference(string recording) => preferences.GetValueOrDefault(recording);

    private void SaveCurrentVideo()
    {
        if (selected is null || video is null || (fault != "save-failed-replacement" && (view != "embed" || selected != video || embedIdentity is null || !observedAudio.Owns(selected, embeddedContribution, embedIdentity))))
            return;
        if (ReadSaved() is not null && fault == "replacement-kept-in-view")
            unsavedPreferenceOverlay = selected;
        else if (ReadSaved() is null || fault != "write-once-preference")
            preferences[recording] = fault == "substitute-choice" ? Official : selected;
    }

    private void BeginObservation()
    {
        transportCommands.Clear();
        observedAudio.BeginObservation();
    }

    private VideoWorkflowObservation Inspect() =>
        new(recording, occurrence, localPosition, transport, observedAudio.AudibleOwner, observedAudio.AudibleOwner == "local", observedAudio.OwnerCount,
            view, selected, unsavedPreferenceOverlay ?? ReadSaved(), ReadStoredPreference(SameTitleRecording), failure, candidates, video,
            video is not null && fault != "strip-provider-controls", video is not null,
            lookupRequests, [.. transportCommands], new(queueOwner.InspectQueue(), queueOwner.InspectWrites(), mediaOwner.InspectFiles(),
                mediaOwner.InspectWrites(), mediaOwner.InspectImports(), mediaOwner.InspectDownloads()),
            pendingLookup, embeddedContribution, settings, observedAudio.Observe(), embedIdentity);

    private string? ReadSaved() => ReadStoredPreference(recording);

    private void BeginLookup()
    {
        if (!enabled)
        {
            ResetView("opt-in");
            return;
        }

        ResetView("lookup");
        chosenContribution = null;
        authorizedCandidates = [];
        pendingLookup = new(++lookupRequests, recording, occurrence);
    }

    private void CompleteLookup(VideoLookupReply reply)
    {
        if (pendingLookup is null)
            return;

        var sameRecording = reply.Request.Recording == pendingLookup.Recording && reply.Request.Recording == recording;
        var sameOccurrence = reply.Request.Occurrence == pendingLookup.Occurrence && reply.Request.Occurrence == occurrence;
        var sameToken = reply.Request.Id == pendingLookup.Id;
        if (!sameToken && sameRecording && sameOccurrence && reply.Contribution == ReadyContribution)
            ApplyWrongOwnerEffect(reply);
        var matches = (sameToken || fault == "accept-wrong-lookup-token") &&
            (sameRecording || fault == "accept-wrong-lookup-recording") &&
            (sameOccurrence || fault == "accept-wrong-lookup-occurrence");
        if (!matches && fault is not ("ignore-lookup-occurrence" or "accept-old-while-current"))
            return;

        if (reply.Contribution.State == VideoContributionState.Unavailable && fault == "consume-unavailable-contribution")
        {
            pendingLookup = null;
            return;
        }
        var contribution = reply.Contribution;
        var readyMatch = contribution.State == VideoContributionState.Ready &&
            (contribution.DescriptorId == ReadyContribution.DescriptorId || fault == "accept-wrong-ready-descriptor") &&
            (contribution.ActivationId == ReadyContribution.ActivationId || fault == "accept-wrong-ready-activation");
        if (!readyMatch &&
            !(fault == "accept-retired-descriptor" && reply.Contribution.State == VideoContributionState.Retired))
            return;

        pendingLookup = null;
        if (reply.Outcome is VideoLookupOutcome.Offline or VideoLookupOutcome.NoMatches)
        {
            ResetView("lookup-failed");
            failure = reply.Outcome == VideoLookupOutcome.Offline ? "offline" : "no-matches";
            if (fault == "resurrect-failed-choices")
                candidates = [Official, Studio];
            return;
        }

        ResetView("choose");
        candidates = reply.Candidates;
        authorizedCandidates = reply.Candidates;
        chosenContribution = reply.Contribution;
    }

    private void ApplyWrongOwnerEffect(VideoLookupReply reply)
    {
        switch (fault)
        {
            case "invalid-reply-mutates-queue":
                queueOwner.Replace(new(reply.Request.Occurrence, SameTitleRecording));
                break;
            case "invalid-reply-writes-media":
                mediaOwner.Write(PrivateAudioPath, "accidentally replaced private audio"u8.ToArray());
                break;
            case "invalid-reply-imports-media":
                mediaOwner.RequestImport(reply.Candidates[0], LocalAudioPath);
                break;
            case "invalid-reply-downloads-media":
                mediaOwner.RequestDownload(reply.Candidates[0]);
                break;
        }
    }

    private void Preview(string? payload)
    {
        if (payload is null || chosenContribution is null)
            return;

        var inputs = payload.Split('|', 2);
        if (!authorizedCandidates.Contains(inputs[0], StringComparer.Ordinal) && fault != "embed-unlisted-candidate")
            return;
        selected = inputs[0];
        if (inputs.Length > 1)
        {
            if (++failedPreviews == 2 && fault == "retry-blips-transport")
                transportCommands.Add("toggle-play-pause");
            view = "embed-failed";
            candidates = authorizedCandidates;
            failure = inputs[1];
            return;
        }

        var contribution = fault == "embed-uses-unapproved-activation" ? RetiredContribution : chosenContribution;
        var nextIdentity = new VideoEmbedIdentity(contribution.ActivationId, ++nextEmbedAttempt);
        if (video is null)
        {
            priorTransport = transport;
            if (fault == "acquire-before-local-pause")
                observedAudio.Acquire(selected, contribution, nextIdentity);
            if (transport == VideoLocalTransport.Playing && fault != "two-audio-owners")
            {
                transport = VideoLocalTransport.Paused;
                transportCommands.Add("pause-local");
                observedAudio.PauseLocal();
            }
            if (fault != "acquire-before-local-pause")
                observedAudio.Acquire(selected, contribution, nextIdentity);
        }
        else if (fault != "skip-replacement-attachment")
        {
            DetachEmbed();
            observedAudio.Acquire(selected, contribution, nextIdentity);
        }

        video = selected;
        embeddedContribution = contribution;
        embedIdentity = nextIdentity;
        view = "embed";
        failure = null;
        candidates = [];
    }

    private void Recover(string? reason)
    {
        Release();
        ResetView("local");
        failure = reason;
    }

    private void Release()
    {
        if (video is null)
            return;

        var restore = fault == "always-resume" ? VideoLocalTransport.Playing : priorTransport!.Value;
        if (fault == "restore-before-embed-release")
            RestoreTransport(restore);
        DetachEmbed();
        if (fault != "restore-before-embed-release")
            RestoreTransport(restore);
        priorTransport = null;
    }

    /// <summary>Releases the exact attachment without altering the prior local transport.</summary>
    /// <remarks>2026-12-26: FR-MUSICVIDEO-001#ac-single-source-fallback and TEST-MUSICVIDEO-001 exercise replacement without resuming local playback.</remarks>
    private void DetachEmbed()
    {
        var ended = video!;
        var contribution = embeddedContribution!;
        observedAudio.Release(ended, contribution);
        lastReleasedVideo = ended;
        lastReleasedContribution = contribution;
        releasedIdentity = embedIdentity;
        video = null;
        embeddedContribution = null;
        embedIdentity = null;
    }

    private void RestoreTransport(VideoLocalTransport restored)
    {
        transport = restored;
        if (restored == VideoLocalTransport.Playing)
            transportCommands.Add("resume-local");
        observedAudio.RestoreLocal(restored);
    }

    private void ResetView(string name)
    {
        view = name;
        selected = null;
        unsavedPreferenceOverlay = null;
        failure = null;
        candidates = [];
        settings = null;
    }

    private sealed class QueueOwner
    {
        private readonly List<VideoQueueEntry> entries =
            [new(OriginalOccurrence, OriginalRecording), new(NextOccurrence, NextRecording), new(SameTitleOccurrence, SameTitleRecording)];
        private readonly List<VideoQueueEntry> writes = [];

        internal VideoQueueEntry[] InspectQueue() => [.. entries];
        internal VideoQueueEntry[] InspectWrites() => [.. writes];
        internal VideoQueueEntry NextAfter(string occurrence) => entries[entries.FindIndex(entry => entry.Occurrence == occurrence) + 1];

        internal void Replace(VideoQueueEntry entry)
        {
            writes.Add(entry);
            var index = entries.FindIndex(row => row.Occurrence == entry.Occurrence);
            entries[index] = entry;
        }
    }

    private sealed class MediaOwner
    {
        private readonly Dictionary<string, byte[]> files = new(StringComparer.Ordinal)
        {
            [LocalAudioPath] = "retained source audio bytes"u8.ToArray(),
            [PrivateAudioPath] = "private untouched audio bytes"u8.ToArray(),
        };
        private readonly List<string> writes = [];
        private readonly List<VideoMediaRequest> imports = [];
        private readonly List<VideoMediaRequest> downloads = [];

        internal VideoMediaFile[] InspectFiles() => files.OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry => new VideoMediaFile(entry.Key, Convert.ToHexString(SHA256.HashData(entry.Value)))).ToArray();
        internal string[] InspectWrites() => [.. writes];
        internal VideoMediaRequest[] InspectImports() => [.. imports];
        internal VideoMediaRequest[] InspectDownloads() => [.. downloads];

        internal void Write(string path, byte[] content)
        {
            writes.Add(path);
            files[path] = content;
        }

        internal void RequestImport(string video, string path) => imports.Add(new(video, path));
        internal void RequestDownload(string video) => downloads.Add(new(video, null));
    }

    /// <summary>Observes actual player port calls in call order, including interim overlap between sources.</summary>
    private sealed class AudioAuthority(VideoLocalTransport initial)
    {
        private readonly List<VideoAuthorityTransition> transitions = [];
        private bool localAudible = initial == VideoLocalTransport.Playing;
        private (string Id, VideoContribution Contribution, VideoEmbedIdentity Identity)? attachment;

        internal int OwnerCount => (localAudible ? 1 : 0) + (attachment.HasValue ? 1 : 0);
        internal string AudibleOwner => attachment.HasValue ? "embed" : localAudible ? "local" : "none";
        internal bool Owns(string id, VideoContribution? contribution, VideoEmbedIdentity identity) =>
            attachment is { } current && current.Id == id && current.Contribution == contribution && current.Identity == identity;
        internal void BeginObservation() => transitions.Clear();
        internal VideoAuthorityTransition[] Observe() => [.. transitions];

        internal void PauseLocal()
        {
            localAudible = false;
            transitions.Add(new(VideoAuthorityKind.LocalPaused, OwnerCount, VideoLocalTransport.Paused));
        }

        internal void Acquire(string id, VideoContribution contribution, VideoEmbedIdentity identity)
        {
            attachment = (id, contribution, identity);
            transitions.Add(new(VideoAuthorityKind.EmbedAcquired, OwnerCount, Video: id, Contribution: contribution));
        }

        internal void Release(string id, VideoContribution contribution)
        {
            attachment = null;
            transitions.Add(new(VideoAuthorityKind.EmbedReleased, OwnerCount, Video: id, Contribution: contribution));
        }

        internal void RestoreLocal(VideoLocalTransport restored)
        {
            localAudible = restored == VideoLocalTransport.Playing;
            transitions.Add(new(VideoAuthorityKind.LocalRestored, OwnerCount, restored));
        }
    }
}
