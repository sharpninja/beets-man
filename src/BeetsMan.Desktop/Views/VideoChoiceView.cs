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
    private readonly TextBlock status = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly ComboBox candidates = new() { MinWidth = 240 };
    private readonly Border playerHost = new() { MinHeight = 270, IsVisible = false };
    private readonly Button preview = new() { Content = "Play video", IsEnabled = false };
    private readonly Button save = new() { Content = "Save preferred video", IsEnabled = false };
    private readonly Button clear = new() { Content = "Clear preference", IsEnabled = false };
    private CancellationTokenSource? request;
    private PluginVideoMatches? lookup;
    private VideoPreference? preference;
    private YouTubeVideoAttempt? active;
    private VideoCandidate? attached;
    private bool operationPending;

    /// <summary>Creates the candidate chooser with provider controls and the action buttons in separate rows.</summary>
    internal VideoChoiceView(DesktopVideoServices services, PlaybackViewModel player)
    {
        this.services = services;
        this.player = player;
        var close = new Button { Content = "Close" };
        candidates.ItemTemplate = new FuncDataTemplate<VideoCandidate>((candidate, _) => new TextBlock { Text = candidate?.Title });
        candidates.SelectionChanged += (_, _) => ProjectCommands();
        preview.Click += async (_, _) => await PreviewAsync();
        save.Click += async (_, _) => await SaveAsync(clearChoice: false);
        clear.Click += async (_, _) => await SaveAsync(clearChoice: true);
        close.Click += async (_, _) => await CloseAsync();
        playerHost.PropertyChanged += (_, args) =>
        {
            if (args.Property == Decorator.ChildProperty && playerHost.Child is null)
                ProjectCommands();
        };
        AutomationProperties.SetAutomationId(candidates, "Video.Candidates");
        AutomationProperties.SetAutomationId(preview, "Video.Preview");
        AutomationProperties.SetAutomationId(save, "Video.Preference.Save");
        AutomationProperties.SetAutomationId(clear, "Video.Preference.Clear");
        AutomationProperties.SetAutomationId(close, "Video.Close");
        AutomationProperties.SetAutomationId(status, "Video.Status");
        var actions = new WrapPanel { Children = { preview, save, clear, close } }.WithSpacing(itemGap: 8, lineGap: 8);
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
            await LookupAsync(result.Value, state.SessionId, occurrence, token);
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
            await LookupAsync(details, state.SessionId, occurrence, token);
    }

    /// <summary>Resets the visual chooser and issues one request token for its lifetime.</summary>
    private CancellationToken? Open()
    {
        if (Dialog.IsVisible || operationPending)
            return null;
        request = new CancellationTokenSource();
        lookup = null;
        preference = null;
        attached = null;
        candidates.ItemsSource = null;
        status.Text = "Looking up video matches…";
        Dialog.IsVisible = true;
        ProjectCommands();
        return request.Token;
    }

    /// <summary>Looks up candidates after confirming a ready trusted video provider.</summary>
    private async Task LookupAsync(NativeTrackDetailsSnapshot details, Guid session, Guid? occurrence, CancellationToken token)
    {
        var identity = details.File.Identity;
        var key = new VideoRecordingKey(identity.LibraryId, identity.LocalCatalogId, identity.StableEntityId);
        var subject = new VideoLookupSubject(session, occurrence, key, details.File.Title, details.CatalogTags.Tags.GetValueOrDefault("artist"));
        var plugins = await services.Dispatcher.QueryAsync(new GetPluginState(), new RequestContext(Guid.NewGuid(), services.Origin), token);
        if (!IsCurrentRequest())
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
        var choices = await services.Workers.LookupVideoAsync(source, subject, token);
        if (!IsCurrentRequest())
            return;
        preference = (saved as Outcome<VideoPreference>.Success)?.Value;
        if (choices is Outcome<PluginVideoMatches>.Success result && result.Value.Source == source && result.Value.Subject == subject)
        {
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
        }
        else
            status.Text = "The video extension is unavailable.";
        ProjectCommands();

        bool IsCurrentRequest() => !token.IsCancellationRequested && request?.Token == token &&
            StillCurrent(session, occurrence, identity.StableEntityId);
    }

    /// <summary>Starts only a candidate from the current admitted response.</summary>
    private async Task PreviewAsync()
    {
        if (operationPending || request is not { } current || lookup is not { } matches ||
            candidates.SelectedItem is not VideoCandidate selected || !matches.Candidates.Contains(selected) ||
            player.State is not { } state || !StillCurrent(matches.Subject.SessionId, matches.Subject.EntryId, matches.Subject.Recording.RecordingId))
            return;
        operationPending = true;
        var token = current.Token;
        ProjectCommands();
        try
        {
            if (!await ReleaseAsync())
                return;
            var attempt = new YouTubeVideoAttempt(playerHost, selected.VideoId, (id, reason) =>
                Dispatcher.UIThread.Post(async () => await FinishAsync(id, reason)));
            active = attempt;
            playerHost.IsVisible = true;
            status.Text = "Opening the embedded player…";
            var result = await services.Playback.BeginVideoAudioAsync(matches.Subject, player.State?.Revision ?? state.Revision, attempt,
                () => !current.IsCancellationRequested && services.Workers.IsCurrentVideoContribution(matches.Source), token);
            if (result is Outcome<PlaybackState>.Success started)
            {
                attached = selected;
                await player.ReceiveAsync(started.Value);
                status.Text = "Playing embedded video";
            }
            else
            {
                await ReleaseAsync();
                status.Text = result is Outcome<PlaybackState>.DependencyFailure { Code: "video-autoplay-blocked" }
                    ? "The embedded player blocked playback." : "The video could not be played.";
            }
        }
        finally
        {
            operationPending = false;
            ProjectCommands();
        }
    }

    /// <summary>Reports a terminal callback only from the active player.</summary>
    private async Task FinishAsync(Guid id, string reason)
    {
        if (active?.AttemptId != id)
            return;
        if (await ReleaseAsync())
            status.Text = reason == "video-ended" ? "Video ended." : "Video playback ended unexpectedly.";
        ProjectCommands();
    }

    /// <summary>Saves only a successfully attached candidate or clears the exact recording's preference.</summary>
    private async Task SaveAsync(bool clearChoice)
    {
        if (operationPending || request is not { } current || preference is not { } saved || lookup is not { } matches ||
            !StillCurrent(matches.Subject.SessionId, matches.Subject.EntryId, saved.Recording.RecordingId) ||
            !clearChoice && (attached is null || active is null || playerHost.Child is null))
            return;
        operationPending = true;
        ProjectCommands();
        try
        {
            var changed = await services.Preferences.SaveVideoPreferenceAsync(saved.Recording,
                clearChoice ? null : attached!.VideoId, saved.Revision, current.Token);
            if (!ReferenceEquals(request, current))
                return;
            if (changed is Outcome<VideoPreference>.Success accepted)
            {
                preference = accepted.Value;
                status.Text = clearChoice ? "Preferred video cleared." : "Preferred video saved.";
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
        if (await services.Playback.EndVideoAudioAsync(player.State!.SessionId, attempt.AttemptId, CancellationToken.None)
            is not Outcome<PlaybackState>.Success released)
        {
            status.Text = "Waiting for the embedded player to stop.";
            return false;
        }
        active = null;
        attached = null;
        playerHost.IsVisible = false;
        await player.ReceiveAsync(released.Value);
        return true;
    }

    /// <summary>Rechecks the current selection before applying an asynchronous reply.</summary>
    private bool StillCurrent(Guid session, Guid? occurrence, Guid track) => player.State is { } state && state.SessionId == session &&
        (occurrence is null ? state.Status == TransportStatus.Stopped : state.ActiveQueueEntryId == occurrence &&
            track == (state.Recording?.SelectedTrackId ?? state.ActiveTrackId));

    /// <summary>Projects candidate and preference availability while operations are active.</summary>
    private void ProjectCommands()
    {
        preview.IsEnabled = !operationPending && lookup is not null && candidates.SelectedItem is VideoCandidate;
        save.IsEnabled = !operationPending && attached is not null && Equals(attached, candidates.SelectedItem) &&
            preference is not null && playerHost.Child is not null;
        clear.IsEnabled = !operationPending && preference?.VideoId is not null;
    }
}
