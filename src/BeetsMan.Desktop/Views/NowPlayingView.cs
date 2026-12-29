using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;

namespace BeetsMan.Desktop.Views;

/// <summary>Displays the active track and the normal playback controls in SCR12.</summary>
/// <remarks>2026-11-26: Use the Library's playback owner for Now Playing, gain and queue policies under FR-PLAYER-001#ac-transport.</remarks>
/// <remarks>2026-11-26: Host the approved SCR26 panels under Now Playing for FR-PLUGINS-001#ac-visualize.</remarks>
/// <remarks>2026-11-27: Show the active CLI profile and transport state in STB05-6 for FR-CLI-001#ac-switch.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed class NowPlayingView : UserControl
{
    private const string RepeatIcon = "M 2,6 H 4 V 4 H 11 V 6 L 15,3 L 11,0 V 2 H 4 C 3,2 2,3 2,4 Z M 13,8 H 11 V 10 H 4 V 8 L 0,11 L 4,14 V 12 H 11 C 12,12 13,11 13,10 Z";
    private const string RepeatOneIcon = "M 2,6 H 4 V 4 H 11 V 6 L 15,3 L 11,0 V 2 H 4 C 3,2 2,3 2,4 Z M 13,8 H 11 V 10 H 4 V 8 L 0,11 L 4,14 V 12 H 11 C 12,12 13,11 13,10 Z M 7,5 H 9 V 9 H 7 Z";
    private readonly PlaybackViewModel model;
    private readonly Func<Guid, CatalogRow?> findTrack;
    private readonly CliPlaybackViewModel? cliPlayback;
    private readonly TextBlock title = new() { FontSize = 36, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock details = new() { FontSize = 18, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock status = new();
    private readonly TextBlock playbackEqualizer = new() { IsVisible = false, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock playbackLeveling = new() { IsVisible = false, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock nextName = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock volumeCaption = new() { MinWidth = 48 };
    private readonly TextBlock failure = new() { TextWrapping = TextWrapping.Wrap };
    private readonly VisualizationSurface waveform = new(compact: true) { Height = 92, IsVisible = false };
    private readonly PlaybackValueSlider volume;
    private readonly Button play;
    private readonly Button? trackDetailsButton;
    private readonly Button? videoButton;
    private readonly Func<bool>? canOpenTrackDetails;
    private readonly ComboBox recordingMode = new() { IsVisible = false, MinWidth = 130 };
    private readonly TextBlock recordingFeedback = new() { IsVisible = false, TextWrapping = TextWrapping.Wrap };
    private readonly Button playFallback = new() { Content = "Play fallback", IsVisible = false };
    private readonly Button cancelFallback = new() { Content = "Cancel", IsVisible = false };
    private bool projectingRecording;
    private readonly ToggleButton shuffle;
    private readonly ToggleButton repeat;
    private readonly StackPanel upcoming;
    private readonly EqualizerControls equalizer;
    private readonly MixerView mixer;
    private readonly ExtensionPanelsView? extensionPanels;

    /// <summary>Creates the expanded view over the playback model used by the shared seek bar.</summary>
    /// <remarks>2026-11-27: Display the captured SCR12 waveform alongside the transport for FR-PLAYER-001#ac-transport.</remarks>
    /// <remarks>2026-11-27: Subscribe to the SCR19 profile catalog for the active engine label under FR-CLI-001#ac-switch.</remarks>
    /// <remarks>2026-12-29: Keep waveform interest and windowed navigation scoped to the visible presentation for FR-PLAYQUEUE-001#ac-fullscreen-queue.</remarks>
    internal NowPlayingView(PlaybackViewModel model, ShellViewModel shell, Func<Guid, CatalogRow?> findTrack,
        SettingsViewModel? settings = null, Func<IEnumerable<Guid>>? knownTracks = null, ExtensionsViewModel? extensions = null,
        CliPlaybackViewModel? cliPlayback = null, Func<Guid, Task>? openTrackDetails = null, Func<bool>? canOpenTrackDetails = null,
        Func<Task>? openVideo = null)
    {
        this.model = model;
        this.findTrack = findTrack;
        this.cliPlayback = cliPlayback;
        this.canOpenTrackDetails = canOpenTrackDetails;
        equalizer = new EqualizerControls(model);
        mixer = new MixerView(model, settings, findTrack, knownTracks ?? (() => []), equalizer.CreateOpenButton("Player.Mixer.Equalizer"))
            { IsVisible = false };
        AutomationProperties.SetAutomationId(this, "NowPlaying.Workspace");
        AutomationProperties.SetAutomationId(title, "Player.NowPlaying.Title");
        AutomationProperties.SetAutomationId(status, "Player.NowPlaying.Status");
        AutomationProperties.SetAutomationId(playbackEqualizer, "Player.NowPlaying.ActiveEqualizer");
        AutomationProperties.SetAutomationId(playbackLeveling, "Player.NowPlaying.Leveling");
        AutomationProperties.SetAutomationId(nextName, "Player.NowPlaying.UpNext");
        AutomationProperties.SetAutomationId(waveform, "Player.NowPlaying.Waveform");
        AutomationProperties.SetName(waveform, "Playback waveform");
        var back = new Button { Content = "Library", Command = shell.NavigateCommand, CommandParameter = new WorkspaceRoute(Workspace.Library) };
        back.IsVisible = shell.State?.Mode != PresentationMode.FullNowPlaying;
        AutomationProperties.SetAutomationId(back, "NowPlaying.Back");
        play = LibraryView.IconButton("Play", "SCR12.C01", PlaybackBar.PlayIcon, model.PlayPauseCommand);
        var previous = LibraryView.IconButton("Previous", "Player.NowPlaying.Previous", PlaybackBar.PreviousIcon, model.PreviousCommand);
        var next = LibraryView.IconButton("Next track", "SCR12.C02", PlaybackBar.NextIcon, model.NextCommand);
        shuffle = PolicyButton("Player.NowPlaying.Shuffle", "M 0,2 H 4 L 10,10 H 12 V 8 L 16,11 L 12,14 V 12 H 9 L 3,4 H 0 Z M 0,10 H 3 L 5,7 L 6,9 L 4,12 H 0 Z M 8,5 L 9,2 H 12 V 0 L 16,3 L 12,6 V 4 H 10 L 9,6 Z");
        repeat = PolicyButton("Player.NowPlaying.Repeat", RepeatIcon);
        shuffle.Click += async (_, _) => await SetShuffleAsync();
        repeat.Click += async (_, _) => await SetRepeatAsync();
        volume = new PlaybackValueSlider(value => model.SetVolumeCommand.CanExecute(value / 100)
            ? model.SetVolumeCommand.ExecuteAsync(value / 100) : Task.CompletedTask, live: true)
        { Minimum = 0, Maximum = 100, SmallChange = 1, LargeChange = 10, MinWidth = 120 };
        AutomationProperties.SetAutomationId(volume, "Player.NowPlaying.Volume");
        AutomationProperties.SetName(volume, "Output volume");
        volume.Connect();
        volume.ValueChanged += (_, _) => ShowVolume();

        var artwork = new Border { MinHeight = 240, Background = new SolidColorBrush(Color.FromRgb(35, 89, 67)),
            CornerRadius = new CornerRadius(10), Child = new PathIcon
            {
                Width = 66, Height = 66, Foreground = Brushes.White,
                Data = Geometry.Parse("M 6,2 L 15,0 V 11 C 15,14 10,15 10,12 C 10,10 12,9 13,9 V 4 L 8,5 V 13 C 8,16 3,17 3,14 C 3,12 5,11 6,11 Z")
            } };
        var policy = new WrapPanel { Children = { previous, play, next, shuffle, repeat, recordingMode } }.WithSpacing(itemGap: 8, lineGap: 6);
        AutomationProperties.SetAutomationId(recordingMode, "Player.NowPlaying.RecordingMode");
        AutomationProperties.SetName(recordingMode, "Recording mode");
        recordingMode.ItemsSource = Enum.GetValues<RecordingSelectionMode>();
        recordingMode.SelectionChanged += async (_, _) =>
        {
            if (!projectingRecording && recordingMode.SelectedItem is RecordingSelectionMode mode && model.SetRecordingModeCommand.CanExecute(mode))
                await model.SetRecordingModeCommand.ExecuteAsync(mode);
        };
        AutomationProperties.SetAutomationId(playFallback, "Player.NowPlaying.RecordingFallback.Play");
        AutomationProperties.SetAutomationId(cancelFallback, "Player.NowPlaying.RecordingFallback.Cancel");
        playFallback.Command = model.DecideRecordingFallbackCommand;
        playFallback.CommandParameter = true;
        cancelFallback.Command = model.DecideRecordingFallbackCommand;
        cancelFallback.CommandParameter = false;
        var recordingActions = new WrapPanel { Children = { playFallback, cancelFallback } }.WithSpacing(itemGap: 8, lineGap: 6);
        var volumeRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), MaxWidth = 440,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Children = { new TextBlock { Text = "Output volume", VerticalAlignment = VerticalAlignment.Center }, volume, volumeCaption } }.WithSpacing(columnGap: 12);
        Grid.SetColumn(volume, 1);
        Grid.SetColumn(volumeCaption, 2);
        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center,
            Children = { status, title, details, playbackEqualizer, playbackLeveling, waveform, policy, volumeRow, failure, recordingFeedback, recordingActions } }.WithSpacing(gap: 15);
        var hero = new Grid { ColumnDefinitions = new ColumnDefinitions("1*,1.7*"), Children = { artwork, info } }.WithSpacing(columnGap: 26);
        Grid.SetColumn(info, 1);
        upcoming = new StackPanel { Children = { new TextBlock { Text = "Up next", FontWeight = FontWeight.SemiBold }, nextName } }.WithSpacing(gap: 3);
        var openMixer = LibraryView.IconButton("Mixer", "Player.NowPlaying.Mixer", "M 2,1 H 3 V 15 H 2 Z M 7,1 H 8 V 15 H 7 Z M 12,1 H 13 V 15 H 12 Z M 0,4 H 5 V 7 H 0 Z M 5,9 H 10 V 12 H 5 Z M 10,3 H 15 V 6 H 10 Z", null);
        var closeMixer = LibraryView.IconButton("Now Playing", "Player.Mixer.NowPlaying", PlaybackBar.PlayIcon, null);
        closeMixer.IsVisible = false;
        var header = new WrapPanel { Orientation = Orientation.Horizontal, Children =
            { back, openMixer, closeMixer, equalizer.OpenButton, PlayerPresentationsView.CreateChooserButton(shell) } }.WithSpacing(itemGap: 8, lineGap: 6);
        if (openTrackDetails is not null)
        {
            trackDetailsButton = new() { Content = "Track Details", IsEnabled = false };
            AutomationProperties.SetAutomationId(trackDetailsButton, "Player.NowPlaying.TrackDetails");
            trackDetailsButton.Click += async (_, _) =>
            {
                // 2026-12-27: Open the audible recording in any admitted catalog for FR-PLAYBACKPROFILE-001#ac-track-details.
                if (canOpenTrackDetails?.Invoke() != false && model.State is { ActiveTrackId: { } track } state)
                    await openTrackDetails(state.Recording?.SelectedTrackId ?? track);
            };
            header.Children.Add(trackDetailsButton);
        }
        if (openVideo is not null)
        {
            videoButton = new Button { Content = "Music video", IsEnabled = false };
            AutomationProperties.SetAutomationId(videoButton, "Player.NowPlaying.Video");
            videoButton.Click += async (_, _) => await openVideo();
            header.Children.Add(videoButton);
        }
        var dashboard = new StackPanel { Children = { hero, upcoming } }.WithSpacing(gap: 18);
        var body = new StackPanel { Children = { header, dashboard, mixer } }.WithSpacing(gap: 18, margin: new Thickness(22));
        if (extensions is not null)
        {
            extensionPanels = new(extensions, findTrack);
            var openExtensions = new Button { Content = "Extensions" };
            AutomationProperties.SetAutomationId(openExtensions, "Player.NowPlaying.Extensions");
            header.Children.Add(openExtensions);
            body.Children.Add(extensionPanels);
            openExtensions.Click += (_, _) =>
            {
                dashboard.IsVisible = mixer.IsVisible = equalizer.OpenButton.IsVisible = false;
                openMixer.IsVisible = closeMixer.IsVisible = true;
                extensionPanels.SetActive(true);
            };
            PropertyChanged += (_, args) =>
            {
                if (args.Property == IsVisibleProperty && !IsVisible && extensionPanels.IsVisible)
                    ShowMixer(false);
            };
        }
        var layout = new Grid { Children = { new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } } };
        Content = WorkspaceDialog.Attach(layout, equalizer.Dialog);
        openMixer.Click += async (_, _) =>
        {
            ShowMixer(true);
            await mixer.OpenAsync();
        };
        closeMixer.Click += (_, _) => ShowMixer(false);
        var waveformAttached = false;
        PropertyChanged += (_, args) =>
        {
            if (args.Property == IsVisibleProperty)
                UpdateWaveformInterest();
        };
        dashboard.PropertyChanged += (_, args) =>
        {
            if (args.Property == IsVisibleProperty)
                UpdateWaveformInterest();
        };

        void ShowMixer(bool show)
        {
            extensionPanels?.SetActive(false);
            mixer.IsVisible = show;
            dashboard.IsVisible = !show;
            equalizer.OpenButton.IsVisible = !show;
            openMixer.IsVisible = !show;
            closeMixer.IsVisible = show;
            (show ? closeMixer : openMixer).Focus();
        }

        AttachedToVisualTree += (_, _) =>
        {
            waveformAttached = true;
            back.IsVisible = shell.State?.Mode != PresentationMode.FullNowPlaying;
            shell.PropertyChanged += ShellChanged;
            model.PropertyChanged += PlayerChanged;
            if (cliPlayback is not null)
                cliPlayback.PropertyChanged += CliCatalogChanged;
            model.SetVolumeCommand.CanExecuteChanged += AvailabilityChanged;
            UpdateWaveformInterest();
            ProjectWaveform();
            Project();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            waveformAttached = false;
            shell.PropertyChanged -= ShellChanged;
            UpdateWaveformInterest();
            model.PropertyChanged -= PlayerChanged;
            if (cliPlayback is not null)
                cliPlayback.PropertyChanged -= CliCatalogChanged;
            model.SetVolumeCommand.CanExecuteChanged -= AvailabilityChanged;
        };
        Project();

        void ShellChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(ShellViewModel.State))
            {
                back.IsVisible = shell.State?.Mode != PresentationMode.FullNowPlaying;
                UpdateWaveformInterest();
            }
        }

        void UpdateWaveformInterest() => model.SetNowPlayingWaveformVisible(waveformAttached && IsVisible && dashboard.IsVisible &&
            shell.State is ({ Mode: PresentationMode.Normal, Route.Workspace: Workspace.NowPlaying } or { Mode: PresentationMode.FullNowPlaying }));
    }

    /// <summary>Refreshes the visible now-playing and next-track labels after a catalog read.</summary>
    internal void RefreshMetadata()
    {
        ProjectMetadata();
        mixer.RefreshMetadata();
        extensionPanels?.RefreshMetadata();
    }

    private void ProjectMetadata()
    {
        if (trackDetailsButton is not null)
            trackDetailsButton.IsEnabled = model.State?.ActiveTrackId is not null && canOpenTrackDetails?.Invoke() != false;
        if (videoButton is not null)
            videoButton.IsEnabled = model.State is { ActiveQueueEntryId: not null, Queue.OpticalAlbum: null };
        var state = model.State;
        var id = state?.Recording?.SelectedTrackId ?? state?.ActiveTrackId;
        var track = id.HasValue ? findTrack(id.Value) : null;
        title.Text = track?.Title ?? (id.HasValue ? "Track" : "No track selected");
        details.Text = string.Join(" · ", new[] { track?.Artist, track?.Album }.Where(value => !string.IsNullOrWhiteSpace(value)));
        var applied = state?.AppliedEqualizer;
        playbackEqualizer.IsVisible = state?.ActiveTrackId is not null && applied is not null;
        playbackEqualizer.Text = applied switch
        {
            { Bypassed: true } => "Equalizer bypassed",
            { ProfileName: { } profile, Source: var source } => $"{profile} · {EqualizerSourceName(source)}",
            not null => "Player default equalizer",
            _ => null
        };
        ProjectLeveling(state);
        var next = state is null ? null : KnownNext(state);
        upcoming.IsVisible = next.HasValue;
        nextName.Text = next.HasValue ? findTrack(next.Value)?.Title ?? "Track" : string.Empty;
    }

    /// <summary>Shows the audible deck's target and actual leveling correction.</summary>
    /// <remarks>2026-12-27: Disclose a reduced correction when headroom limits FR-PLAYBACKPROFILE-001#ac-loudness.</remarks>
    private void ProjectLeveling(PlaybackState? state)
    {
        if (state is not { Decks.IsDefaultOrEmpty: false, AppliedLeveling: { } applied } ||
            !state.Decks.Any(deck => deck.DeckId == applied.Deck && deck.TrackId == applied.TrackId &&
                deck.Status is TransportStatus.Playing or TransportStatus.Paused))
        {
            playbackLeveling.IsVisible = false;
            playbackLeveling.Text = null;
            return;
        }
        var target = string.Create(CultureInfo.CurrentCulture, $"Deck {applied.Deck} leveling target {applied.TargetLufs:0.#} LUFS");
        playbackLeveling.Text = applied.HeadroomLimited
            ? string.Create(CultureInfo.CurrentCulture, $"{target} · {applied.RequestedGainDb:+0.#;-0.#;0} dB requested · {applied.AppliedGainDb:+0.#;-0.#;0} dB applied (headroom limited)")
            : string.Create(CultureInfo.CurrentCulture, $"{target} · {applied.AppliedGainDb:+0.#;-0.#;0} dB applied");
        playbackLeveling.IsVisible = true;
    }

    /// <summary>Displays the source reported for the profile the mixer actually applied.</summary>
    /// <remarks>2026-12-27: Disclose the active selection for FR-PLAYBACKPROFILE-001#ac-eq-profiles.</remarks>
    private static string EqualizerSourceName(PlaybackProfileSource source) => source switch
    {
        PlaybackProfileSource.Track => "Track equalizer",
        PlaybackProfileSource.Album => "Album equalizer",
        PlaybackProfileSource.Genre => "Genre equalizer",
        _ => "Player default equalizer"
    };

    private static Guid? KnownNext(PlaybackState state)
    {
        var sequence = state.Queue.Entries;
        if (sequence.IsDefaultOrEmpty)
            return null;
        if (state.Queue.Repeat == RepeatMode.One && state.ActiveTrackId is { } current)
            return current;
        if (state.Queue.Shuffle)
            return null;
        if (state.ActiveQueueEntryId is not { } entryId)
            return sequence[0].TrackId;
        for (var index = 0; index < sequence.Length; index++)
        {
            if (sequence[index].EntryId != entryId)
                continue;
            if (index + 1 < sequence.Length)
                return sequence[index + 1].TrackId;
            return state.Queue.Repeat == RepeatMode.All ? sequence[0].TrackId : null;
        }
        return null;
    }

    private async Task SetShuffleAsync()
    {
        var next = model.State?.Queue.Shuffle != true;
        Project();
        if (model.SetShuffleCommand.CanExecute(next))
            await model.SetShuffleCommand.ExecuteAsync(next);
        Project();
    }

    private async Task SetRepeatAsync()
    {
        var next = model.State?.Queue.Repeat switch { RepeatMode.All => RepeatMode.One, RepeatMode.One => RepeatMode.Off, _ => RepeatMode.All };
        Project();
        if (model.SetRepeatCommand.CanExecute(next))
            await model.SetRepeatCommand.ExecuteAsync(next);
        Project();
    }

    private void Project()
    {
        var state = model.State;
        ProjectMetadata();
        var playing = state?.Status == TransportStatus.Playing;
        Caption(play, playing ? "Pause" : "Play", playing ? PlaybackBar.PauseIcon : PlaybackBar.PlayIcon);
        ProjectStatus(state);
        ProjectRecording(state?.Recording);
        shuffle.IsChecked = state?.Queue.Shuffle == true;
        shuffle.IsEnabled = state?.Queue.IsAlbum != true && model.SetShuffleCommand.CanExecute(state?.Queue.Shuffle != true);
        NameControl(shuffle, shuffle.IsChecked == true ? "Shuffle on" : "Shuffle off");
        repeat.IsChecked = state?.Queue.Repeat is RepeatMode.All or RepeatMode.One;
        repeat.IsEnabled = model.SetRepeatCommand.CanExecute(state?.Queue.Repeat ?? RepeatMode.Off);
        Caption(repeat, state?.Queue.Repeat switch { RepeatMode.One => "Repeat one", RepeatMode.All => "Repeat all", _ => "Repeat off" },
            state?.Queue.Repeat == RepeatMode.One ? RepeatOneIcon : RepeatIcon);
        var problem = model.Failure;
        failure.Text = problem is null ? string.Empty : problem.Issues.FirstOrDefault()?.Code ?? problem.Code ?? "The player command failed.";
        ProjectVolume();
        equalizer.Project();
    }

    /// <summary>Projects the current recording mode and the exact available fallback action.</summary>
    /// <remarks>2026-12-27: Expose user-selected fallback for FR-TRACKVERSION-001#ac-album-precedence and ac-verified-modes.</remarks>
    /// <remarks>2026-12-28: Keep the unavailable result visible when Back retires the offer for FR-TRACKVERSION-001#ac-album-precedence.</remarks>
    private void ProjectRecording(RecordingPlaybackState? state)
    {
        recordingMode.IsVisible = state is not null;
        projectingRecording = true;
        recordingMode.SelectedItem = state?.Mode ?? RecordingSelectionMode.Automatic;
        projectingRecording = false;
        playFallback.IsVisible = cancelFallback.IsVisible = state?.OfferId.HasValue == true;
        var feedback = state?.Reason switch
        {
            "mode-unavailable" => "No available recording matches this mode.",
            "album-file-unavailable" => "The album recording is unavailable.",
            "explicit-version-unavailable" => "The requested version is unavailable.",
            "preferred-file-unavailable" => "The preferred file is unavailable. Playing the available recording.",
            "recording-unavailable" or "album-context-unavailable" => "This recording is unavailable.",
            _ => string.Empty
        };
        if (state is { OfferId: not null, ProposedTrackId: { } id })
            feedback += $" Play {findTrack(id)?.Title ?? "the available recording"}?";
        recordingFeedback.Text = feedback;
        recordingFeedback.IsVisible = recordingFeedback.Text.Length > 0;
    }

    /// <summary>Shows the current CLI profile when known and preserves deck status for built-in playback.</summary>
    /// <remarks>2026-11-27: Resolve the profile by the accepted playback state's identity for FR-CLI-001#ac-switch.</remarks>
    private void ProjectStatus(PlaybackState? state)
    {
        if (state is { StrategyId: PlaybackStrategyIds.Cli })
        {
            var profile = cliPlayback?.Catalog?.Profiles.FirstOrDefault(item => item.ProfileId == state.StrategyProfileId);
            status.Text = $"{profile?.DisplayName ?? "CLI playback"} · {state.Status}";
            return;
        }

        var deck = state is { Decks.IsDefaultOrEmpty: false, ActiveTrackId: Guid active }
            ? state.Decks.FirstOrDefault(item => item.TrackId == active && item.Status == state.Status) : null;
        status.Text = state is null ? string.Empty : deck is null ? state.Status.ToString() : $"Deck {deck.DeckId} · {state.Status}";
    }

    /// <summary>Refreshes the visible engine name when the accepted profile catalog changes.</summary>
    /// <remarks>2026-11-27: Reproject FR-CLI-001#ac-switch without reloading or restarting the active engine.</remarks>
    private void CliCatalogChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(CliPlaybackViewModel.Catalog))
            ProjectStatus(model.State);
    }

    private void ProjectVolume()
    {
        var gain = model.State?.Output?.Gain ?? 1;
        volume.Project(gain * 100, model.SetVolumeCommand.CanExecute(gain));
        ShowVolume();
    }

    private void ShowVolume()
    {
        var supported = model.State is { } state && (state.Capabilities & PlaybackCapabilities.Volume) != 0;
        volumeCaption.Text = supported ? volume.Value.ToString("0", CultureInfo.CurrentCulture) + "%" : "Unavailable";
    }

    private void PlayerChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(PlaybackViewModel.State) or nameof(PresentationViewModel.IsWriting) or nameof(PresentationViewModel.Failure))
            Project();
        else if (args.PropertyName == nameof(PlaybackViewModel.NowPlayingWaveform))
            ProjectWaveform();
    }

    /// <summary>Shows the real waveform only while the current output supplies samples.</summary>
    /// <remarks>2026-11-27: Do not draw placeholder samples in SCR12 under FR-PLUGINS-001#ac-visualize.</remarks>
    private void ProjectWaveform()
    {
        waveform.Project(model.NowPlayingWaveform);
        waveform.IsVisible = !waveform.Levels.IsDefaultOrEmpty;
    }

    private void AvailabilityChanged(object? sender, EventArgs args) => ProjectVolume();

    private static ToggleButton PolicyButton(string id, string glyph)
    {
        var button = new ToggleButton { Content = Glyph(glyph) };
        AutomationProperties.SetAutomationId(button, id);
        return button;
    }

    private static void Caption(Button button, string caption, string glyph)
    {
        if (AutomationProperties.GetName(button) != caption)
            button.Content = Glyph(glyph);
        NameControl(button, caption);
    }

    private static PathIcon Glyph(string path) => new() { Data = Geometry.Parse(path), Width = 15, Height = 15 };

    private static void NameControl(Control control, string name)
    {
        AutomationProperties.SetName(control, name);
        ToolTip.SetTip(control, name);
    }
}
