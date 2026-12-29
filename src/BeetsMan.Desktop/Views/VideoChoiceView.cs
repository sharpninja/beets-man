using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Threading;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Extensions;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;

namespace BeetsMan.Desktop.Views;

/// <summary>Lets the operator choose and preview video matches for one exact native recording.</summary>
/// <remarks>2026-12-29: Preserve the authorized occurrence, candidate choice and preferences for FR-MUSICVIDEO-001.</remarks>
internal sealed class VideoChoiceView
{
    private readonly DesktopVideoServices services;
    private readonly PlaybackViewModel player;
    private readonly Func<Border, string, Action<Guid, string>, ISuspendableEmbeddedVideoAudio> createAttempt;
    private readonly TextBlock status = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly ComboBox candidates = new() { MinWidth = 240 };
    private readonly Grid playerHost = new() { MinHeight = 270, IsVisible = false };
    private readonly Button reopen = new() { Content = "Open saved video" };
    private readonly Button search = new() { Content = "Choose a different video" };
    private readonly Button preview = new() { Content = "Play video", IsEnabled = false };
    private readonly Button save = new() { Content = "Save preferred video", IsEnabled = false };
    private readonly Button clear = new() { Content = "Clear preference", IsEnabled = false };
    private readonly Button close = new() { Content = "Close" };
    private CancellationTokenSource? request;
    private (VideoContributionReference Source, VideoLookupSubject Subject)? scope;
    private PluginVideoMatches? lookup;
    private VideoPreference? preference;
    private ISuspendableEmbeddedVideoAudio? active;
    private Border? activePanel;
    private Guid? openingAttempt;
    private string? openingFailure;
    private VideoCandidate? attached;
    private bool operationPending;
    private bool searchPending;

    /// <summary>Creates the candidate chooser with provider controls and the action buttons in separate rows.</summary>
    /// <remarks>2026-12-29: Preserve the existing browser attachment boundary for TEST-MUSICVIDEO-001#ac-mock-then-bind.</remarks>
    internal VideoChoiceView(DesktopVideoServices services, PlaybackViewModel player,
        Func<Border, string, Action<Guid, string>, ISuspendableEmbeddedVideoAudio>? createAttempt = null)
    {
        this.services = services;
        this.player = player;
        this.createAttempt = createAttempt ?? ((host, id, finish) => new YouTubeVideoAttempt(host, id, services.BrowserProfileDirectory, finish));
        candidates.ItemTemplate = new FuncDataTemplate<VideoCandidate>((candidate, _) => new TextBlock { Text = candidate?.Title });
        candidates.SelectionChanged += (_, _) => ProjectCommands();
        preview.Click += async (_, _) =>
        {
            if (lookup is { } matches && candidates.SelectedItem is VideoCandidate selected && matches.Candidates.Contains(selected))
                await PreviewAsync(selected);
        };
        reopen.Click += async (_, _) =>
        {
            if (preference is { VideoId: { } id } saved)
                await PreviewAsync(new(id, saved.Title ?? id));
        };
        search.Click += async (_, _) => await SearchAsync();
        save.Click += async (_, _) => await SaveAsync(clearChoice: false);
        clear.Click += async (_, _) => await SaveAsync(clearChoice: true);
        close.Click += async (_, _) => await CloseAsync();
        AutomationProperties.SetAutomationId(candidates, "Video.Candidates");
        AutomationProperties.SetAutomationId(preview, "Video.Preview");
        AutomationProperties.SetAutomationId(reopen, "Video.Preferred.Open");
        AutomationProperties.SetAutomationId(search, "Video.Search");
        AutomationProperties.SetAutomationId(save, "Video.Preference.Save");
        AutomationProperties.SetAutomationId(clear, "Video.Preference.Clear");
        AutomationProperties.SetAutomationId(close, "Video.Close");
        AutomationProperties.SetAutomationId(status, "Video.Status");
        var actions = new WrapPanel { Children = { reopen, search, preview, save, clear, close } }.WithSpacing(itemGap: 8, lineGap: 8);
        var content = new StackPanel { Children = { candidates, status, playerHost, actions } }.WithSpacing(gap: 12);
        Dialog = WorkspaceDialog.Frame(content, 680, centered: true);
        Dialog.IsVisible = false;
        AutomationProperties.SetAutomationId(Dialog, "Video.Choice");
        Dialog.KeyDown += async (_, args) =>
        {
            if (args.Key == Key.Escape)
            {
                args.Handled = true;
                await CloseAsync();
            }
        };
    }

    /// <summary>Gets the surface shared between Now Playing and Track Details.</summary>
    internal Border Dialog { get; }

    /// <summary>Reports an accepted save or clear for the exact recording shown in Track Details.</summary>
    internal event Action<VideoPreference>? PreferenceChanged;

    /// <summary>Reads the exact audible recording from its native catalog before contacting the enabled worker.</summary>
    internal async Task OpenFromPlaybackAsync()
    {
        if (player.State is not { ActiveQueueEntryId: { } occurrence } state ||
            (state.Recording?.SelectedTrackId ?? state.ActiveTrackId) is not { } track)
            return;
        var currentRequest = Open();
        if (currentRequest is not { } token)
            return;
        var outcome = await services.Dispatcher.QueryAsync(new GetNativeTrackDetails(track, state.Queue.DirectCatalog?.LocalCatalogId),
            new RequestContext(Guid.NewGuid(), services.Origin) { DirectCatalog = state.Queue.DirectCatalog }, token);
        if (token.IsCancellationRequested || request?.Token != token || !StillCurrent(state.SessionId, occurrence, track))
            return;
        if (outcome is Outcome<NativeTrackDetailsSnapshot>.Success result && result.Value.File.Identity.StableEntityId == track)
            await LoadAsync(result.Value, state.SessionId, occurrence, token);
        else
            status.Text = "The current recording is unavailable.";
    }

    /// <summary>Opens video choice for the selected recording when local playback is stopped.</summary>
    internal async Task OpenFromDetailsAsync(NativeTrackDetailsSnapshot details)
    {
        if (player.State is not { } state)
            return;
        var recording = details.File.Identity.StableEntityId;
        var occurrence = state.Status == TransportStatus.Stopped ? null : state.ActiveQueueEntryId;
        if (StillCurrent(state.SessionId, occurrence, recording) && Open() is { } token)
            await LoadAsync(details, state.SessionId, occurrence, token);
    }

    /// <summary>Reads the saved choice without a provider search when the extension is enabled.</summary>
    /// <remarks>2026-12-29: Show durable preferences from both Track Details entry points for FR-MUSICVIDEO-001#ac-video-choice.</remarks>
    internal async Task<VideoPreference?> ReadPreferenceAsync(NativeTrackDetailsSnapshot details)
    {
        var extensions = await services.Dispatcher.QueryAsync(new GetPluginState(), new RequestContext(Guid.NewGuid(), services.Origin),
            CancellationToken.None);
        return extensions is Outcome<PluginState>.Success state && state.Value.Plugins.Any(item =>
            item.Enabled && item.Trust == PluginTrust.Local && item.Compatible &&
            (item.VerifiedPackage?.Contributions ?? item.Contributions).Any(value => value.Kind == PluginContributionKind.Video)) &&
            await services.Preferences.ReadVideoPreferenceAsync(RecordingOf(details), CancellationToken.None) is Outcome<VideoPreference>.Success saved
            ? saved.Value : null;
    }

    /// <summary>Identifies one native recording for local preference access.</summary>
    internal static VideoRecordingKey RecordingOf(NativeTrackDetailsSnapshot details)
    {
        var identity = details.File.Identity;
        return new(identity.LibraryId, identity.LocalCatalogId, identity.StableEntityId);
    }

    /// <summary>Resets the visual chooser and issues one request token for its lifetime.</summary>
    private CancellationToken? Open()
    {
        if (Dialog.IsVisible || operationPending)
            return null;
        request = new CancellationTokenSource();
        scope = null;
        searchPending = false;
        lookup = null;
        preference = null;
        attached = null;
        candidates.ItemsSource = null;
        status.Text = "Reading video preferences…";
        close.Content = "Close";
        Dialog.IsVisible = true;
        ProjectCommands();
        return request.Token;
    }

    /// <summary>Admits the ready provider and reads the exact preference before deciding whether to search.</summary>
    /// <remarks>2026-12-29: Keep saved playback independent of fresh provider search for FR-MUSICVIDEO-001#ac-video-choice.</remarks>
    private async Task LoadAsync(NativeTrackDetailsSnapshot details, Guid session, Guid? occurrence, CancellationToken token)
    {
        var key = RecordingOf(details);
        var subject = new VideoLookupSubject(session, occurrence, key, details.File.Title, details.CatalogTags.Tags.GetValueOrDefault("artist"));
        var plugins = await services.Dispatcher.QueryAsync(new GetPluginState(), new RequestContext(Guid.NewGuid(), services.Origin), token);
        if (!IsCurrentRequest(subject, token))
            return;
        var source = (plugins as Outcome<PluginState>.Success)?.Value.Plugins
            .Where(item => item.Enabled && item.Trust == PluginTrust.Local && item.Worker == PluginWorkerStatus.Ready && item.ActivationId.HasValue)
            .SelectMany(item => item.Contributions.Where(contribution => contribution.Kind == PluginContributionKind.Video)
                .Select(contribution => new VideoContributionReference(item.PluginId, item.Version, contribution.ContributionId, item.ActivationId!.Value)))
            .FirstOrDefault();
        if (source is null)
        {
            status.Text = "Enable a trusted video extension in Settings.";
            return;
        }

        var saved = await services.Preferences.ReadVideoPreferenceAsync(key, token);
        if (!IsCurrentRequest(subject, token))
            return;
        preference = (saved as Outcome<VideoPreference>.Success)?.Value;
        scope = (source, subject);
        if (preference is { VideoId: { } id } current)
        {
            status.Text = $"Preferred video: {current.Title ?? id}";
            ProjectCommands();
        }
        else
            await SearchAsync();
    }

    /// <summary>Refreshes matches on request while preserving the accepted saved choice.</summary>
    /// <remarks>2026-12-29: Dismiss an obsolete chooser without applying its earlier lookup for FR-MUSICVIDEO-001#ac-video-choice.</remarks>
    private async Task SearchAsync()
    {
        if (operationPending || searchPending || request is not { } current || scope is not { } admitted)
            return;
        var token = current.Token;
        if (!IsCurrentRequest(admitted.Subject, token))
            return;
        searchPending = true;
        lookup = null;
        candidates.ItemsSource = null;
        status.Text = "Looking up video matches…";
        close.Content = "Close";
        ProjectCommands();
        try
        {
            // Closing the chooser retires its result without interrupting the shared worker's bounded exchange.
            var choices = await services.Workers.LookupVideoAsync(admitted.Source, admitted.Subject, CancellationToken.None);
            if (!IsCurrentRequest(admitted.Subject, token))
            {
                if (ReferenceEquals(request, current) && !token.IsCancellationRequested)
                    await CloseAsync();
                return;
            }
            if (choices is not Outcome<PluginVideoMatches>.Success result || result.Value.Source != admitted.Source ||
                result.Value.Subject != admitted.Subject)
            {
                status.Text = "The video extension is unavailable.";
                return;
            }
            lookup = result.Value;
            candidates.ItemsSource = lookup.Candidates;
            candidates.SelectedItem = lookup.Candidates.FirstOrDefault(candidate => candidate.VideoId == preference?.VideoId);
            status.Text = lookup.Status switch
            {
                VideoLookupStatus.Offline => "The video provider is offline.",
                VideoLookupStatus.Unconfigured => "Set BEETSMAN_YOUTUBE_API_KEY before starting Beets Man.",
                VideoLookupStatus.NoMatches => "No matching videos were found.",
                _ => "Choose a video to play."
            };
            if (lookup.Status is VideoLookupStatus.NoMatches or VideoLookupStatus.Offline)
                close.Content = "Done";
        }
        finally
        {
            if (ReferenceEquals(request, current))
            {
                searchPending = false;
                ProjectCommands();
            }
        }
    }

    /// <summary>Starts either the persisted exact match or a candidate admitted by the current lookup.</summary>
    /// <remarks>2026-12-29: Keep the local deck paused and the prior player recoverable during replacement.</remarks>
    /// <remarks>2026-12-29: Show the observed embed or autoplay denial for FR-MUSICVIDEO-001#ac-video-choice.</remarks>
    private async Task PreviewAsync(VideoCandidate selected)
    {
        if (operationPending || searchPending || request is not { } current || scope is not { } admitted ||
            player.State is not { } state || !IsCurrentRequest(admitted.Subject, current.Token))
            return;
        operationPending = true;
        var token = current.Token;
        ProjectCommands();
        try
        {
            var prior = active;
            var priorPanel = activePanel;
            var nextPanel = new Border();
            nextPanel.PropertyChanged += (_, args) =>
            {
                if (args.Property == Decorator.ChildProperty && nextPanel.Child is null)
                    ProjectCommands();
            };
            var attempt = createAttempt(nextPanel, selected.VideoId, (id, reason) =>
                Dispatcher.UIThread.Post(async () => await FinishAsync(id, reason)));
            openingAttempt = attempt.AttemptId;
            openingFailure = null;
            if (prior is null)
            {
                active = attempt;
                activePanel = nextPanel;
            }
            playerHost.Children.Add(nextPanel);
            playerHost.IsVisible = true;
            status.Text = "Opening the embedded player…";
            close.Content = "Close";
            var result = prior is null
                ? await services.Playback.BeginVideoAudioAsync(admitted.Subject, state.Revision, attempt, IsCurrent, token)
                : await services.Playback.ReplaceVideoAudioAsync(admitted.Subject, state.Revision, prior.AttemptId, attempt, IsCurrent, token);
            if (result is Outcome<PlaybackState>.Success started)
            {
                if (priorPanel is not null)
                    playerHost.Children.Remove(priorPanel);
                active = attempt;
                activePanel = nextPanel;
                attached = selected;
                await player.ReceiveAsync(started.Value);
                status.Text = "Playing embedded video";
            }
            else
            {
                if (nextPanel.Child is null)
                    playerHost.Children.Remove(nextPanel);
                if ((priorPanel?.Child is null && !await ReleaseAsync()) || nextPanel.Child is not null)
                    status.Text = "Waiting for the embedded player to stop.";
                else
                {
                    var code = (result as Outcome<PlaybackState>.DependencyFailure)?.Code;
                    status.Text = EmbeddedFailureLabel(code, "The video could not be played.");
                    if (code is "video-embed-blocked" or "video-autoplay-blocked")
                        close.Content = "Done";
                }
            }

            bool IsCurrent() => !token.IsCancellationRequested && services.Workers.IsCurrentVideoContribution(admitted.Source);
        }
        finally
        {
            var finished = openingAttempt;
            var reason = openingFailure;
            openingAttempt = null;
            openingFailure = null;
            operationPending = false;
            if (finished is { } id && reason is not null)
                await FinishAsync(id, reason);
            ProjectCommands();
        }
    }

    /// <summary>Reports a terminal callback only from the active player.</summary>
    /// <remarks>2026-12-29: Show the active attempt's observed reason for FR-MUSICVIDEO-001#ac-video-choice.</remarks>
    private async Task FinishAsync(Guid id, string reason)
    {
        if (openingAttempt == id)
        {
            openingFailure = reason;
            return;
        }
        if (active?.AttemptId != id)
            return;
        if (await ReleaseAsync())
            status.Text = reason == "video-ended" ? "Video ended." : EmbeddedFailureLabel(reason, "Video playback ended unexpectedly.");
        ProjectCommands();
    }

    /// <summary>Reports known provider and browser playback denials using the reason from the active attempt.</summary>
    /// <remarks>2026-12-29: Distinguish provider embedding restrictions from autoplay denial for FR-MUSICVIDEO-001#ac-video-choice.</remarks>
    internal static string EmbeddedFailureLabel(string? code, string fallback) => code switch
    {
        "video-embed-blocked" => "This video does not allow embedded playback.",
        "video-autoplay-blocked" => "The embedded player blocked automatic playback.",
        _ => fallback
    };

    /// <summary>Saves only a successfully attached candidate or clears the exact recording's preference.</summary>
    private async Task SaveAsync(bool clearChoice)
    {
        if (operationPending || searchPending || request is not { } current || preference is not { } saved || scope is not { } admitted ||
            !IsCurrentRequest(admitted.Subject, current.Token) ||
            !clearChoice && (attached is null || active is null || activePanel?.Child is null || !Equals(attached, candidates.SelectedItem)))
            return;
        operationPending = true;
        ProjectCommands();
        try
        {
            var changed = await services.Preferences.SaveVideoPreferenceAsync(saved.Recording,
                clearChoice ? null : attached!.VideoId, saved.Revision, current.Token, clearChoice ? null : attached!.Title);
            if (!ReferenceEquals(request, current))
                return;
            if (changed is Outcome<VideoPreference>.Success accepted)
            {
                preference = accepted.Value;
                PreferenceChanged?.Invoke(accepted.Value);
                status.Text = clearChoice ? "Preferred video cleared." : "Preferred video saved. Video audio is playing.";
            }
            else
                status.Text = "The video preference could not be saved.";
        }
        finally
        {
            operationPending = false;
            ProjectCommands();
        }
    }

    /// <summary>Retires pending results before closing the native player.</summary>
    private async Task CloseAsync()
    {
        request?.Cancel();
        if (!await ReleaseAsync())
            return;
        request?.Dispose();
        request = null;
        Dialog.IsVisible = false;
    }

    /// <summary>Requests the exact native release and reapplies the acknowledged local snapshot.</summary>
    private async Task<bool> ReleaseAsync()
    {
        if (active is not { } attempt)
            return true;
        if (await services.Playback.EndVideoAudioAsync(scope!.Value.Subject.SessionId, attempt.AttemptId, CancellationToken.None)
            is not Outcome<PlaybackState>.Success released)
        {
            status.Text = "Waiting for the embedded player to stop.";
            return false;
        }
        if (!ReferenceEquals(active, attempt))
            return true;
        active = null;
        activePanel = null;
        attached = null;
        playerHost.Children.Clear();
        playerHost.IsVisible = false;
        await player.ReceiveAsync(released.Value);
        return true;
    }

    /// <summary>Rechecks the current selection before applying an asynchronous reply.</summary>
    private bool StillCurrent(Guid session, Guid? occurrence, Guid track) => player.State is { } state && state.SessionId == session &&
        (occurrence is null ? state.Status == TransportStatus.Stopped : state.ActiveQueueEntryId == occurrence &&
            track == (state.Recording?.SelectedTrackId ?? state.ActiveTrackId));

    /// <summary>Retires UI results from closed choosers and superseded occurrences.</summary>
    private bool IsCurrentRequest(VideoLookupSubject subject, CancellationToken token) =>
        !token.IsCancellationRequested && request?.Token == token &&
        StillCurrent(subject.SessionId, subject.EntryId, subject.Recording.RecordingId);

    /// <summary>Projects candidate and preference availability while operations are active.</summary>
    private void ProjectCommands()
    {
        var ready = !operationPending && !searchPending && scope is not null &&
            !playerHost.Children.OfType<Border>().Any(panel => panel != activePanel && panel.Child is not null);
        reopen.IsVisible = preference?.VideoId is not null;
        reopen.IsEnabled = ready && reopen.IsVisible;
        search.IsVisible = scope is not null;
        search.Content = preference?.VideoId is null ? "Search for videos" : "Choose a different video";
        search.IsEnabled = ready;
        candidates.IsVisible = lookup is { Candidates.IsEmpty: false };
        preview.IsVisible = candidates.IsVisible;
        preview.IsEnabled = ready && candidates.SelectedItem is VideoCandidate;
        save.IsEnabled = ready && attached is not null && Equals(attached, candidates.SelectedItem) &&
            preference is not null && activePanel?.Child is not null;
        clear.IsEnabled = ready && preference?.VideoId is not null;
    }
}
