using System.Collections.Immutable;
using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Presentation;

namespace BeetsMan.Desktop.Views;

/// <summary>Displays the two independent decks and their shared output from SCR14.</summary>
/// <remarks>2026-11-26: Bind FR-PLAYER-001#ac-transport, ac-mix and ac-fade to STB04 and STB14.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed class MixerView : StackPanel
{
    private readonly PlaybackViewModel model;
    private readonly SettingsViewModel? settings;
    private readonly Func<Guid, CatalogRow?> findTrack;
    private readonly Func<IEnumerable<Guid>> knownTracks;
    private readonly DeckControls deckA;
    private readonly DeckControls deckB;
    private readonly PlaybackValueSlider fader;
    private readonly ToggleSwitch autoFade = new() { OnContent = "Auto-fade", OffContent = "Auto-fade" };
    private readonly TextBlock fadeStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock duration = new();
    private readonly TextBlock failure = new() { TextWrapping = TextWrapping.Wrap };
    private Cursor? wait;
    private TrackChoice[] choices = [];
    private ImmutableArray<QueueEntry> previousQueue;

    /// <summary>Creates mixer controls over the same playback owner and master EQ used by Now Playing.</summary>
    internal MixerView(PlaybackViewModel model, SettingsViewModel? settings, Func<Guid, CatalogRow?> findTrack,
        Func<IEnumerable<Guid>> knownTracks, Button equalizer)
    {
        this.model = model;
        this.settings = settings;
        this.findTrack = findTrack;
        this.knownTracks = knownTracks;
        this.WithSpacing(gap: 16);
        AutomationProperties.SetAutomationId(this, "Player.Mixer");
        deckA = new(model, DeckId.A);
        deckB = new(model, DeckId.B);
        var decks = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), Children = { deckA.Root, deckB.Root } }.WithSpacing(columnGap: 12);
        Grid.SetColumn(deckB.Root, 1);
        fader = new PlaybackValueSlider(value => model.MoveCrossfaderCommand.CanExecute(value / 100)
            ? model.MoveCrossfaderCommand.ExecuteAsync(value / 100) : Task.CompletedTask, live: true)
        { Minimum = 0, Maximum = 100, SmallChange = 1, LargeChange = 10, MinWidth = 130 };
        AutomationProperties.SetAutomationId(fader, "Player.Mixer.Crossfader");
        AutomationProperties.SetName(fader, "Crossfader, Deck A to Deck B");
        fader.Connect();
        AutomationProperties.SetAutomationId(autoFade, "SCR14.C02");
        AutomationProperties.SetName(autoFade, "Automatic crossfade");
        AutomationProperties.SetAutomationId(fadeStatus, "Player.Mixer.FadeStatus");
        AutomationProperties.SetAutomationId(duration, "Player.Mixer.FadeDuration");
        autoFade.Click += async (_, _) => await ToggleAutoFadeAsync();
        var left = new TextBlock { Text = "A", VerticalAlignment = VerticalAlignment.Center };
        var right = new TextBlock { Text = "B", VerticalAlignment = VerticalAlignment.Center };
        var blend = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Children = { left, fader, right } }.WithSpacing(columnGap: 10);
        Grid.SetColumn(fader, 1);
        Grid.SetColumn(right, 2);
        var durationRow = new StackPanel { Orientation = Orientation.Horizontal, Children = { new TextBlock { Text = "Auto-fade duration" }, duration } }.WithSpacing(gap: 6);
        var output = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children =
            { new StackPanel { Children = { new TextBlock { Text = "Crossfader", FontWeight = FontWeight.SemiBold }, blend, durationRow } }.WithSpacing(gap: 8),
                new StackPanel { Children = { new StackPanel { Orientation = Orientation.Horizontal, Children = { autoFade, equalizer } }.WithSpacing(gap: 6), fadeStatus } }.WithSpacing(gap: 5) } }.WithSpacing(columnGap: 14);
        Grid.SetColumn(output.Children[1], 1);
        Children.Add(new TextBlock { Text = "Mixer", FontSize = 30, FontWeight = FontWeight.SemiBold });
        Children.Add(decks);
        Children.Add(output);
        Children.Add(failure);
        AttachedToVisualTree += (_, _) =>
        {
            model.PropertyChanged += PlaybackChanged;
            if (settings is not null)
                settings.PropertyChanged += PreferenceChanged;
            Project();
            ProjectDuration();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            model.PropertyChanged -= PlaybackChanged;
            if (settings is not null)
                settings.PropertyChanged -= PreferenceChanged;
            SetWaiting(false);
        };
    }

    /// <summary>Refreshes registered playback defaults when opening the mixer.</summary>
    internal async Task OpenAsync()
    {
        Project();
        ProjectDuration();
        if (settings?.RefreshPreferenceCommand.CanExecute(PlaybackPreferences.AutomaticFadeDuration) == true)
            await settings.RefreshPreferenceCommand.ExecuteAsync(PlaybackPreferences.AutomaticFadeDuration);
    }

    /// <summary>Projects titles and available cue choices, retaining the selected stable track identity.</summary>
    internal void RefreshMetadata()
    {
        var queueTracks = model.State is { Queue.Entries.IsDefaultOrEmpty: false } state
            ? state.Queue.Entries.Select(entry => entry.TrackId) : [];
        var available = queueTracks.Concat(knownTracks()).Distinct()
            .Select(id => new TrackChoice(id, findTrack(id)?.Title ?? "Track")).ToArray();
        if (!choices.SequenceEqual(available))
        {
            choices = available;
            deckA.UpdateChoices(choices);
            deckB.UpdateChoices(choices);
        }
        ProjectTrackMetadata();
    }

    private void Project()
    {
        var state = model.State;
        var output = state?.Output;
        var supported = state is not null && (state.Capabilities & PlaybackCapabilities.Mixer) != 0;
        var canCue = supported && (state!.Capabilities & PlaybackCapabilities.Transport) != 0;
        deckA.Project(FindDeck(state, DeckId.A), canCue);
        deckB.Project(FindDeck(state, DeckId.B), canCue);
        var queue = state?.Queue.Entries ?? default;
        if (queue != previousQueue)
        {
            previousQueue = queue;
            RefreshMetadata();
        }
        else
            ProjectTrackMetadata();
        var position = output?.CrossfaderPosition ?? 0;
        fader.Project(position * 100, model.MoveCrossfaderCommand.CanExecute(position));
        autoFade.IsChecked = output?.AutoFadeEnabled == true;
        autoFade.IsEnabled = model.ToggleAutoFadeCommand.CanExecute(autoFade.IsChecked != true);
        fadeStatus.Text = !supported ? "Mixer unavailable for this engine" : output switch
        {
            { FadeErrorCode: { } code } => FadeError(state!, code),
            { FadeActive: true } => "Auto-fade active",
            { AutoFadeEnabled: true } => "Auto-fade on",
            _ => "Auto-fade off"
        };
        failure.Text = model.Failure is { } problem ? problem.Issues.FirstOrDefault()?.Code ?? problem.Code : null;
        SetWaiting(IsEffectivelyVisible && model.IsWriting && !model.IsAdjustingAudio);
    }

    private static string FadeError(PlaybackState state, string code)
    {
        var output = state.Output!;
        if (code is "playback-fade-incoming-unavailable" or "playback-fade-incoming-failed")
            return $"Deck {(output.CrossfaderPosition == 0 ? DeckId.B : DeckId.A)} · {code}";
        return code;
    }

    private static DeckState? FindDeck(PlaybackState? state, DeckId deck) => state is { Decks.IsDefaultOrEmpty: false }
        ? state.Decks.FirstOrDefault(item => item.DeckId == deck) : null;

    private void ProjectTrackMetadata()
    {
        deckA.UpdateTrack(findTrack);
        deckB.UpdateTrack(findTrack);
    }

    private void PlaybackChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(PlaybackViewModel.State) or nameof(PresentationViewModel.IsWriting) or nameof(PresentationViewModel.Failure))
            Project();
    }

    private void PreferenceChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(SettingsViewModel.Preference))
            ProjectDuration();
    }

    private void ProjectDuration()
    {
        if (settings?.Preference is { Key: PlaybackPreferences.AutomaticFadeDuration, Value: PreferenceValue.Duration time })
            duration.Text = time.Value.TotalSeconds.ToString("0.##", CultureInfo.CurrentCulture) + " s";
        else if (string.IsNullOrEmpty(duration.Text))
            duration.Text = "Unavailable";
    }

    private async Task ToggleAutoFadeAsync()
    {
        var enabled = model.State?.Output?.AutoFadeEnabled != true;
        Project();
        if (model.ToggleAutoFadeCommand.CanExecute(enabled))
            await model.ToggleAutoFadeCommand.ExecuteAsync(enabled);
        Project();
    }

    private void SetWaiting(bool waiting)
    {
        if (waiting)
        {
            wait ??= new Cursor(StandardCursorType.Wait);
            Cursor = wait;
        }
        else if (wait is { } cursor)
        {
            ClearValue(CursorProperty);
            cursor.Dispose();
            wait = null;
        }
    }

    /// <summary>Tracks each deck's own target, acknowledged transport, clock and gain.</summary>
    private sealed class DeckControls
    {
        private const string CueIcon = "M 1,1 H 12 V 3 H 1 Z M 1,6 H 9 V 8 H 1 Z M 1,11 H 5 V 13 H 1 Z M 11,8 L 16,12 L 11,16 Z";
        private const string StartIcon = "M 1,1 H 3 V 15 H 1 Z M 15,1 L 4,8 L 15,15 Z";
        private readonly PlaybackViewModel model;
        private readonly DeckId id;
        private readonly TextBlock title = new() { FontSize = 23, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
        private readonly TextBlock artist = new() { TextWrapping = TextWrapping.Wrap };
        private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
        private readonly TextBlock clock = new();
        private readonly ProgressBar timeline = new() { Height = 12, IsHitTestVisible = false };
        private readonly ComboBox choice = new() { PlaceholderText = "Choose a track", HorizontalAlignment = HorizontalAlignment.Stretch };
        private readonly Button playPause;
        private readonly Button seekStart;
        private readonly Button cue;
        private readonly PlaybackValueSlider gain;
        private DeckState? current;

        internal DeckControls(PlaybackViewModel model, DeckId id)
        {
            this.model = model;
            this.id = id;
            var prefix = $"Player.Mixer.Deck.{id}";
            AutomationProperties.SetAutomationId(title, prefix + ".Title");
            AutomationProperties.SetAutomationId(status, prefix + ".Status");
            AutomationProperties.SetAutomationId(clock, prefix + ".Clock");
            AutomationProperties.SetAutomationId(choice, prefix + ".Track");
            AutomationProperties.SetName(choice, $"Track to cue on Deck {id}");
            playPause = LibraryView.IconButton($"Play Deck {id}", prefix + ".Transport", PlaybackBar.PlayIcon, model.ToggleDeckCommand);
            playPause.CommandParameter = id;
            seekStart = LibraryView.IconButton($"Seek Deck {id} to start", prefix + ".SeekStart", StartIcon, model.CommitSeekCommand);
            cue = LibraryView.IconButton($"Cue a track on Deck {id}", id == DeckId.B ? "SCR14.C01" : prefix + ".Cue", CueIcon, model.CueDeckCommand);
            choice.SelectionChanged += (_, _) => ProjectCue();
            gain = new PlaybackValueSlider(value =>
            {
                var edit = new DeckGainInput(id, value / 100);
                return model.SetDeckGainCommand.CanExecute(edit) ? model.SetDeckGainCommand.ExecuteAsync(edit) : Task.CompletedTask;
            }) { Minimum = 0, Maximum = 100, SmallChange = 1, LargeChange = 10 };
            AutomationProperties.SetAutomationId(gain, prefix + ".Gain");
            AutomationProperties.SetName(gain, $"Deck {id} gain");
            gain.Connect();
            var heading = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Children =
                { new TextBlock { Text = $"Deck {id}", FontWeight = FontWeight.SemiBold }, status } }.WithSpacing(columnGap: 10);
            status.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetColumn(status, 1);
            var cueRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { choice, cue } }.WithSpacing(columnGap: 6);
            Grid.SetColumn(cue, 1);
            var controls = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,*"), Children =
                { playPause, seekStart, new TextBlock { Text = "Gain", VerticalAlignment = VerticalAlignment.Center }, gain } }.WithSpacing(columnGap: 5);
            Grid.SetColumn(seekStart, 1);
            Grid.SetColumn(controls.Children[2], 2);
            Grid.SetColumn(gain, 3);
            Root = new Border { BorderThickness = new Thickness(1), BorderBrush = Brushes.Gray,
                CornerRadius = new CornerRadius(7), Child = new StackPanel { Children = { heading, title, artist, timeline, clock, controls, cueRow } }.WithSpacing(gap: 10) }.WithSpacing(padding: new Thickness(14));
        }

        internal Border Root { get; }

        internal void Project(DeckState? state, bool canCue)
        {
            current = state;
            status.Text = state switch
            {
                { ErrorCode: { } error } => error,
                { TrackId: null } or null => "Empty",
                { Ready: true, Status: TransportStatus.Stopped } => "Cued",
                _ => state.Status.ToString()
            };
            var playing = state?.Status == TransportStatus.Playing;
            var label = $"{(playing ? "Pause" : "Play")} Deck {id}";
            if (AutomationProperties.GetName(playPause) != label)
            {
                ((PathIcon)playPause.Content!).Data = Geometry.Parse(playing ? PlaybackBar.PauseIcon : PlaybackBar.PlayIcon);
                AutomationProperties.SetName(playPause, label);
                ToolTip.SetTip(playPause, label);
            }
            seekStart.CommandParameter = canCue && state is { Ready: true, TrackId: { } track }
                ? new SeekGesture(track, TimeSpan.Zero, id) : null;
            var elapsed = state?.Position.TotalSeconds ?? 0;
            var length = state?.Duration?.TotalSeconds ?? 0;
            timeline.IsVisible = length > 0;
            timeline.Maximum = length > 0 ? length : 1;
            timeline.Value = Math.Clamp(elapsed, 0, timeline.Maximum);
            clock.Text = $"{PlaybackBar.TimeLabel(elapsed)} / {(length > 0 ? PlaybackBar.TimeLabel(length) : "--:--")}";
            choice.IsEnabled = canCue && !model.IsWriting;
            ProjectCue();
            var level = state?.Gain ?? 1;
            gain.Project(level * 100, model.SetDeckGainCommand.CanExecute(new DeckGainInput(id, level)));
        }

        internal void UpdateChoices(TrackChoice[] options)
        {
            var previous = (choice.SelectedItem as TrackChoice)?.Id;
            choice.ItemsSource = options;
            choice.SelectedItem = options.FirstOrDefault(item => item.Id == previous);
        }

        internal void UpdateTrack(Func<Guid, CatalogRow?> findTrack)
        {
            var item = current?.TrackId is { } track ? findTrack(track) : null;
            title.Text = item?.Title ?? (current?.TrackId is null ? "No track cued" : "Track");
            artist.Text = item?.Artist;
        }

        private void ProjectCue()
        {
            var input = choice.SelectedItem is TrackChoice track ? new DeckCue(id, track.Id) : null;
            cue.CommandParameter = input;
            cue.IsEnabled = choice.IsEnabled && input is not null && model.CueDeckCommand.CanExecute(input);
        }
    }

    private sealed record TrackChoice(Guid Id, string Title)
    {
        public override string ToString() => Title;
    }
}
