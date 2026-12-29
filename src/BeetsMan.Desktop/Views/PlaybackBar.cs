using System.ComponentModel;
using System.Windows.Input;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;

namespace BeetsMan.Desktop.Views;

/// <summary>Shows shared playback transport and commits progress changes for the selected track.</summary>
/// <remarks>2026-11-26: Bind the shared STB04 bar to FR-PLAYER-001#ac-transport through the existing Toolkit commands.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed class PlaybackBar : UserControl
{
    internal const string PlayIcon = "M 3,1 L 13,7 L 3,13 Z";
    internal const string PauseIcon = "M 3,1 H 6 V 13 H 3 Z M 9,1 H 12 V 13 H 9 Z";
    internal const string PreviousIcon = "M 2,1 H 4 V 13 H 2 Z M 13,1 L 5,7 L 13,13 Z";
    internal const string NextIcon = "M 10,1 H 12 V 13 H 10 Z M 1,1 L 9,7 L 1,13 Z";
    private readonly PlaybackViewModel model;
    private readonly Func<Guid, CatalogRow?> findTrack;
    private readonly TextBlock title = new() { FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock artist = new() { TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock elapsed = new() { MinWidth = 33, TextAlignment = TextAlignment.Right };
    private readonly TextBlock total = new() { MinWidth = 33 };
    private readonly Slider seek = new() { Minimum = 0, Maximum = 1, SmallChange = 1, LargeChange = 10, MinWidth = 80 };
    private readonly Button playPause;
    private readonly Button previous;
    private readonly Button next;
    private readonly Grid layout = new Grid().WithSpacing(columnGap: 16, rowGap: 8);
    private readonly Grid seekPanel = new Grid() { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") }.WithSpacing(columnGap: 8);
    private readonly StackPanel metadata;
    private readonly StackPanel transport;
    private readonly StackPanel volumePanel;
    private readonly PlaybackValueSlider volume;
    private PresentationMode? presentationMode;
    private bool projecting;
    private Guid? gestureTrack;
    private IPointer? dragPointer;
    private double beginValue;

    /// <summary>Creates the transport once for the active workspace's playback session.</summary>
    internal PlaybackBar(PlaybackViewModel model, Func<Guid, CatalogRow?> findTrack)
    {
        this.model = model;
        this.findTrack = findTrack;
        playPause = Action("Play", "Player.PlayPause", PlayIcon, model.PlayPauseCommand);
        previous = Action("Previous", "Player.Previous", PreviousIcon, model.PreviousCommand);
        next = Action("Next", "Player.Next", NextIcon, model.NextCommand);
        metadata = new StackPanel
        {
            Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Children = { title, artist }
        }.WithSpacing(gap: 12);
        transport = new StackPanel { Orientation = Orientation.Horizontal, Children = { previous, playPause, next } }.WithSpacing(gap: 8);
        volume = new PlaybackValueSlider(value => model.SetVolumeCommand.CanExecute(value / 100)
            ? model.SetVolumeCommand.ExecuteAsync(value / 100) : Task.CompletedTask, live: true)
        { Minimum = 0, Maximum = 100, SmallChange = 1, LargeChange = 10, MinWidth = 80 };
        volume.Connect();
        AutomationProperties.SetAutomationId(volume, "Player.Minimum.Volume");
        AutomationProperties.SetName(volume, "Output volume");
        volumePanel = new StackPanel { Orientation = Orientation.Horizontal, Children =
            { new TextBlock { Text = "Volume", VerticalAlignment = VerticalAlignment.Center }, volume } }.WithSpacing(gap: 7);
        Place(seekPanel, elapsed, 0);
        Place(seekPanel, seek, 1);
        Place(seekPanel, total, 2);
        Place(layout, metadata, 0);
        Place(layout, transport, 1);
        Place(layout, seekPanel, 2);
        Place(layout, volumePanel, 2);
        ApplyPresentation(PresentationMode.Normal);
        var surface = new Border
        {
            Background = Brushes.White, BorderBrush = Brushes.LightGray, BorderThickness = new Thickness(0, 1, 0, 0),
            Child = layout
        }.WithSpacing(padding: new Thickness(16, 7));
        surface.ActualThemeVariantChanged += (_, _) => surface.Background = surface.ActualThemeVariant == ThemeVariant.Dark
            ? new SolidColorBrush(Color.FromRgb(39, 41, 42)) : Brushes.White;
        Content = surface;
        AutomationProperties.SetAutomationId(seek, "Player.Seek");
        AutomationProperties.SetName(seek, "Track position");
        AutomationProperties.SetAutomationId(elapsed, "Player.Elapsed");
        AutomationProperties.SetAutomationId(total, "Player.Duration");
        seek.ValueChanged += (_, _) =>
        {
            if (projecting)
                return;
            elapsed.Text = TimeLabel(seek.Value);
            if (gestureTrack is null && model.State?.ActiveTrackId is { } id)
                _ = CommitAsync(id);
        };
        seek.AddHandler(PointerPressedEvent, Capture, RoutingStrategies.Tunnel, handledEventsToo: true);
        seek.AddHandler(PointerReleasedEvent, Release, RoutingStrategies.Tunnel, handledEventsToo: true);
        seek.AddHandler(PointerCaptureLostEvent, CaptureLost, handledEventsToo: true);
        AttachedToVisualTree += (_, _) =>
        {
            model.PropertyChanged += ModelChanged;
            model.CommitSeekCommand.CanExecuteChanged += SeekAvailabilityChanged;
            model.SetVolumeCommand.CanExecuteChanged += VolumeAvailabilityChanged;
            Refresh();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            model.PropertyChanged -= ModelChanged;
            model.CommitSeekCommand.CanExecuteChanged -= SeekAvailabilityChanged;
            model.SetVolumeCommand.CanExecuteChanged -= VolumeAvailabilityChanged;
            gestureTrack = null;
            dragPointer = null;
        };
        Refresh();
    }

    /// <summary>Begins an interactive seek using the track that is active at the start of the gesture.</summary>
    internal void BeginSeek()
    {
        if (gestureTrack is null && seek.IsEnabled && model.State?.ActiveTrackId is { } id)
        {
            gestureTrack = id;
            beginValue = seek.Value;
        }
    }

    /// <summary>Commits one new position if the original track is still active.</summary>
    internal async Task EndSeekAsync()
    {
        var original = gestureTrack;
        gestureTrack = null;
        dragPointer = null;
        if (original is { } id && model.State?.ActiveTrackId == id && seek.Value != beginValue)
            await CommitAsync(id);
        Refresh();
    }

    /// <summary>Projects late catalog labels independently of the player's timeline.</summary>
    internal void RefreshMetadata()
    {
        var id = model.State?.ActiveTrackId;
        var row = id is { } track ? findTrack(track) : null;
        title.Text = row?.Title ?? (id is null ? "No track selected" : "Track");
        artist.Text = row?.Artist;
    }

    /// <summary>Rearranges the same live controls for the acknowledged transport presentation.</summary>
    /// <remarks>2026-11-26: Preserve track and gesture identity across SCR16 through SCR18 for FR-PLAYER-001#ac-modes.</remarks>
    /// <remarks>2026-11-27: Show the existing live master volume in SCR18 for FR-PLAYER-001#ac-transport and FR-PLAYER-001#ac-modes.</remarks>
    /// <remarks>2026-12-29: Keep the shared Play/Pause control in full-screen Now Playing for FR-PLAYQUEUE-001#ac-fullscreen-queue.</remarks>
    internal void ApplyPresentation(PresentationMode mode)
    {
        if (presentationMode == mode)
            return;
        gestureTrack = null;
        dragPointer = null;
        presentationMode = mode;
        var compact = mode == PresentationMode.Minimum;
        var normal = mode == PresentationMode.Normal;
        var full = mode is PresentationMode.FullVisualization or PresentationMode.FullNowPlaying;
        metadata.IsVisible = normal;
        volumePanel.IsVisible = compact || full;
        previous.IsVisible = next.IsVisible = !full;
        layout.ColumnDefinitions = new(normal ? "*,Auto,1.4*" : full ? "0,Auto,*,Auto" : "0,Auto,*");
        layout.RowDefinitions = new(compact ? "Auto,Auto" : "Auto");
        Grid.SetColumn(seekPanel, compact ? 0 : 2);
        Grid.SetColumnSpan(seekPanel, compact ? 3 : 1);
        Grid.SetRow(transport, compact ? 1 : 0);
        Grid.SetColumn(volumePanel, full ? 3 : 2);
        Grid.SetRow(volumePanel, compact ? 1 : 0);
        AutomationProperties.SetAutomationId(volume, mode == PresentationMode.FullNowPlaying ? "Player.FullNowPlaying.Volume" :
            full ? "Player.FullVisualization.Volume" : "Player.Minimum.Volume");
        AutomationProperties.SetAutomationId(playPause, mode switch
        {
            PresentationMode.Minimum => "SCR16.C01",
            PresentationMode.FullVisualization => "SCR18.C02",
            PresentationMode.FullNowPlaying => "Player.FullNowPlaying.PlayPause",
            _ => "Player.PlayPause"
        });
        Refresh();
    }

    private void Capture(object? sender, PointerPressedEventArgs args)
    {
        if (dragPointer is null && args.GetCurrentPoint(seek).Properties.IsLeftButtonPressed)
        {
            BeginSeek();
            if (gestureTrack is not null)
                dragPointer = args.Pointer;
        }
    }

    private async void Release(object? sender, PointerReleasedEventArgs args)
    {
        if (dragPointer == args.Pointer)
            await EndSeekAsync();
    }

    private void CaptureLost(object? sender, PointerCaptureLostEventArgs args)
    {
        if (dragPointer != args.Pointer || args.Pointer.Captured is Visual captured &&
            (captured == seek || seek.IsVisualAncestorOf(captured)))
            return;
        gestureTrack = null;
        dragPointer = null;
        Refresh();
    }

    private Task CommitAsync(Guid track)
    {
        var input = new SeekGesture(track, TimeSpan.FromSeconds(seek.Value));
        return model.CommitSeekCommand.CanExecute(input) ? model.CommitSeekCommand.ExecuteAsync(input) : Task.CompletedTask;
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(PlaybackViewModel.State))
            Refresh();
    }

    private void SeekAvailabilityChanged(object? sender, EventArgs args) => UpdateAvailability();

    private void VolumeAvailabilityChanged(object? sender, EventArgs args) => ProjectVolume();

    private void UpdateAvailability() => seek.IsEnabled = model.State is { ActiveTrackId: { } id, Duration: { } duration } &&
        duration > TimeSpan.Zero && model.CommitSeekCommand.CanExecute(new(id, TimeSpan.Zero));

    private void Refresh()
    {
        var state = model.State;
        RefreshMetadata();
        var playing = state?.Status == TransportStatus.Playing;
        var action = playing ? "Pause" : "Play";
        if (AutomationProperties.GetName(playPause) != action)
        {
            playPause.Content = Icon(playing ? PauseIcon : PlayIcon);
            AutomationProperties.SetName(playPause, action);
            ToolTip.SetTip(playPause, action);
        }
        UpdateAvailability();
        ProjectVolume();

        var length = Math.Max(0, state?.Duration?.TotalSeconds ?? 0);
        projecting = true;
        try
        {
            seek.Maximum = length > 0 ? length : 1;
            if (gestureTrack is null || gestureTrack != state?.ActiveTrackId)
                seek.Value = Math.Clamp(state?.Position.TotalSeconds ?? 0, 0, seek.Maximum);
            elapsed.Text = TimeLabel(seek.Value);
            total.Text = length > 0 ? TimeLabel(length) : "--:--";
        }
        finally { projecting = false; }
    }

    /// <summary>Projects the shared gain wherever this bar exposes the volume slider.</summary>
    /// <remarks>2026-11-27: Apply the same capability to Minimum and Full Visualization for FR-PLAYER-001#ac-transport.</remarks>
    private void ProjectVolume()
    {
        var value = model.State?.Output?.Gain ?? 1;
        volume.Project(value * 100, volumePanel.IsVisible && model.SetVolumeCommand.CanExecute(value));
    }

    /// <summary>Formats the elapsed and total clocks in the shared player and independent mixer decks.</summary>
    /// <remarks>2026-11-26: Use the same elapsed time format for SCR14 and FR-PLAYER-001#ac-transport.</remarks>
    internal static string TimeLabel(double seconds)
    {
        var time = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return time.TotalHours >= 1 ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}" :
            $"{time.Minutes}:{time.Seconds:00}";
    }

    private static Button Action(string name, string id, string path, ICommand command)
    {
        var control = new Button { Content = Icon(path), Command = command, MinWidth = 45 };
        AutomationProperties.SetName(control, name);
        AutomationProperties.SetAutomationId(control, id);
        ToolTip.SetTip(control, name);
        return control;
    }

    private static PathIcon Icon(string path) => new() { Data = Geometry.Parse(path), Width = 15, Height = 15 };

    private static void Place(Grid grid, Control control, int column)
    {
        Grid.SetColumn(control, column);
        control.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(control);
    }
}
