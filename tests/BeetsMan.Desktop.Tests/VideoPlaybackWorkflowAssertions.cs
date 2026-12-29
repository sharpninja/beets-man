using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Validates the observable boundary of the opted-in music video workflow.</summary>
/// <remarks>2026-12-12: Define reusable pre-code observations for FR-MUSICVIDEO-001#ac-video-choice,
/// FR-MUSICVIDEO-001#ac-single-source-fallback, FR-PLUGINS-001#ac-visualize and FR-PLUGINS-001#ac-recovery,
/// TR-MUSICVIDEO-ARCH-001#ac-contract, and TEST-MUSICVIDEO-001#ac-mock-then-bind.</remarks>
internal static class VideoPlaybackWorkflowAssertions
{
    internal const string OriginalRecording = "recording-night-drive-original";
    internal const string SameTitleRecording = "recording-night-drive-encore";
    internal const string OriginalOccurrence = "queue-entry-11";
    internal const string NextRecording = "recording-grey-streets";
    internal const string NextOccurrence = "queue-entry-12";
    internal const string SameTitleOccurrence = "queue-entry-13";
    internal const string WorkerActivation = "worker-activation-71";
    internal const string RetiredActivation = "worker-activation-68";
    internal const string Official = "official-night-drive";
    internal const string Studio = "studio-night-drive";
    internal const string SameTitleVideo = "encore-night-drive";
    internal const string NextOfficial = "official-grey-streets";
    internal const string NextStudio = "studio-grey-streets";
    internal const int SettingsWideWidth = 1200;
    internal const int SettingsCompactWidth = 700;
    internal const string LocalAudioPath = "library/Night Drive.flac";
    internal const string PrivateAudioPath = "library/Private/Untouched.flac";
    internal static readonly VideoContribution ReadyContribution = new("youtube-descriptor-43", WorkerActivation, VideoContributionState.Ready);
    internal static readonly VideoContribution RetiredContribution = new("youtube-descriptor-40", RetiredActivation, VideoContributionState.Retired);
    internal static readonly VideoContribution UnavailableContribution = new("youtube-descriptor-44", "worker-activation-72", VideoContributionState.Unavailable);

    internal static readonly TimeSpan OriginalPosition = TimeSpan.FromSeconds(73);
    internal static readonly TimeSpan NextPosition = TimeSpan.FromSeconds(9);
    private static readonly VideoQueueEntry[] ExpectedQueue =
    [
        new(OriginalOccurrence, OriginalRecording), new(NextOccurrence, NextRecording), new(SameTitleOccurrence, SameTitleRecording)
    ];
    private static readonly VideoMediaFile[] ExpectedFiles =
    [
        new(LocalAudioPath, "899F006CAC2B1333F2E6F81E7CEB64540FFC28380317EDA30E92334A7BC41E7E"),
        new(PrivateAudioPath, "E86A52E113FFCA0E9A4C2F0BC03021403B8DE4FF4430D8CB929866740FF99054")
    ];

    /// <summary>Asserts exact recording continuity, local position, controls and observed audio authority.</summary>
    internal static void Playback(VideoWorkflowObservation observation, VideoLocalTransport transport, string owner,
        string recording = OriginalRecording, string entry = OriginalOccurrence, TimeSpan? position = null)
    {
        Assert.Equal(recording, observation.Recording);
        Assert.Equal(entry, observation.Occurrence);
        Assert.Equal(position ?? OriginalPosition, observation.LocalPosition);
        Assert.Equal(transport, observation.LocalTransport);
        Assert.Equal(owner, observation.AudibleOwner);
        Assert.Equal(transport == VideoLocalTransport.Playing && owner == "local", observation.PauseAvailable);
        Assert.InRange(observation.ConcurrentAudioOwners, 0, 1);
    }

    /// <summary>Asserts screen-specific state and exact optional video IDs from the two recording stores.</summary>
    internal static void Screen(VideoWorkflowObservation observation, string screen, string? selected, string? saved,
        string? reason = null, params string[] candidates)
    {
        Assert.Equal(screen, observation.View);
        Assert.Equal(selected, observation.SelectedVideo);
        Assert.Equal(saved, observation.SavedVideo);
        Assert.Equal(SameTitleVideo, observation.SameTitleSavedVideo);
        Assert.Equal(reason, observation.FailureReason);
        Assert.Equal(candidates, observation.CandidateVideos);
    }

    /// <summary>Asserts exact commands and excludes download and import from every route.</summary>
    internal static void Effects(VideoWorkflowObservation observation, params string[] expectedCommands)
    {
        Assert.Equal(expectedCommands, observation.TransportCommands);
        var owners = observation.Owners;
        Check("video-queue-owner-preserved", () =>
        {
            Assert.Equal(ExpectedQueue, owners.Queue);
            Assert.Empty(owners.QueueWrites);
        });
        Check("video-media-owner-preserved", () =>
        {
            Assert.Equal(ExpectedFiles, owners.Files);
            Assert.Empty(owners.MediaWrites);
        });
        Check("video-import-owner-untouched", () => Assert.Empty(owners.ImportRequests));
        Check("video-download-owner-untouched", () =>
        {
            if (owners.DownloadRequests.Length != 0)
                throw new XunitException($"Expected: 0 download owner calls. Actual: {owners.DownloadRequests.Length}.");
        });
    }

    internal static void Authority(VideoWorkflowObservation observation, params VideoAuthorityTransition[] expected) =>
        Assert.Equal(expected, observation.AuthorityEvents);

    internal static void Check(string reason, Action verify)
    {
        try { verify(); }
        catch (XunitException error) { throw new XunitException($"[{reason}] {error.Message}", error); }
    }

    /// <summary>Asserts that authorized playback uses the supported branded player and its native controls.</summary>
    internal static void Embed(VideoWorkflowObservation observation, string video, VideoContribution contribution)
    {
        Assert.Equal(video, observation.EmbeddedVideo);
        Assert.True(observation.ProviderControls);
        Assert.True(observation.ProviderBranding);
        Assert.Equal(contribution, observation.EmbeddedContribution);
    }
}

/// <summary>Local transport values used by the reusable video observations.</summary>
internal enum VideoLocalTransport { Stopped, Paused, Playing }
internal enum VideoContributionState { Ready, Retired, Unavailable }
internal enum VideoLookupOutcome { Matches, Offline, NoMatches }
internal enum VideoAuthorityKind { LocalPaused, EmbedAcquired, EmbedReleased, LocalRestored }

internal sealed record VideoWorkflowSeed(VideoLocalTransport Transport, string? PreferredVideo);
internal sealed record VideoWorkflowCase(string Scenario, bool Playing);
internal sealed record VideoLookupRequest(int Id, string Recording, string Occurrence);
internal sealed record VideoContribution(string DescriptorId, string ActivationId, VideoContributionState State);
internal sealed record VideoEmbedIdentity(string ActivationId, int Attempt);
internal sealed record VideoLookupReply(VideoLookupRequest Request, VideoContribution Contribution, VideoLookupOutcome Outcome, string[] Candidates);
internal sealed record VideoSettingsViewport(int Width, string Layout);
internal sealed record VideoQueueEntry(string Occurrence, string Recording);
internal sealed record VideoMediaFile(string Path, string Sha256);
internal sealed record VideoMediaRequest(string Video, string? Path);
internal sealed record VideoOwnerObservation(VideoQueueEntry[] Queue, VideoQueueEntry[] QueueWrites, VideoMediaFile[] Files,
    string[] MediaWrites, VideoMediaRequest[] ImportRequests, VideoMediaRequest[] DownloadRequests);
internal sealed record VideoAuthorityTransition(VideoAuthorityKind Kind, int AudibleOwners, VideoLocalTransport? LocalTransport = null,
    string? Video = null, VideoContribution? Contribution = null);

/// <summary>The observed playback, persistence and external effects after one workflow event.</summary>
internal sealed record VideoWorkflowObservation(string Recording, string Occurrence, TimeSpan LocalPosition,
    VideoLocalTransport LocalTransport, string AudibleOwner, bool PauseAvailable, int ConcurrentAudioOwners, string View,
    string? SelectedVideo, string? SavedVideo, string? SameTitleSavedVideo, string? FailureReason, string[] CandidateVideos,
    string? EmbeddedVideo, bool ProviderControls, bool ProviderBranding, int LookupRequests, string[] TransportCommands,
    VideoOwnerObservation Owners, VideoLookupRequest? PendingLookup,
    VideoContribution? EmbeddedContribution, VideoSettingsViewport? Settings, VideoAuthorityTransition[] AuthorityEvents,
    VideoEmbedIdentity? EmbedIdentity);

/// <summary>Commands and callback observations common to the fake and the future production adapter.</summary>
internal enum VideoTestEvent
{
    Enable, Lookup, Next, Preview, Save, OpenPreferred, ReturnChoices, Cancel, Close, Clear,
    Tags, PlaybackOptions, Versions, ConfirmVersion, CancelVersion, SaveTag, Disable,
    OpenLoudnessSettings, CloseLoudnessSettings, ReopenTrackDetails,
}

/// <summary>Passes operator input, network results and lifecycle notifications through the same observation seam.</summary>
internal interface IVideoPlaybackWorkflowTestOwner
{
    VideoWorkflowObservation Observe(VideoTestEvent operation, string? payload = null);
    VideoWorkflowObservation ObserveLookupReply(VideoLookupReply reply);
    VideoWorkflowObservation ObserveEmbedEnded(VideoEmbedIdentity identity, bool workerExited = false);
    VideoWorkflowObservation ResizeSettings(int width);
    string? ReadStoredPreference(string recording);
}
