using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using BeetsMan.Desktop.Application.Extensions;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;

namespace BeetsMan.Desktop.Views;

/// <summary>Projects each player mode in the original window with one transport and one playback owner.</summary>
/// <remarks>2026-11-26: Bind SCR16 through SCR18 to FR-PLAYER-001#ac-modes and the transitions in STB04 and STB21.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed class PlayerPresentationsView : UserControl
{
    private const string WindowGlyph = "M 1,2 H 15 V 14 H 1 Z M 3,5 V 12 H 13 V 5 Z";
    private const string FullGlyph = "M 1,1 H 7 V 3 H 3 V 7 H 1 Z M 9,1 H 15 V 7 H 13 V 3 H 9 Z M 1,9 H 3 V 13 H 7 V 15 H 1 Z M 13,9 H 15 V 15 H 9 V 13 H 13 Z";
    private const string BackGlyph = "M 7,2 L 1,8 L 7,14 L 8,12 L 5,9 H 15 V 7 H 5 L 8,4 Z";
    private static readonly IBrush PlotAction = new ImmutableSolidColorBrush(Color.FromRgb(42, 81, 68));
    private static readonly IBrush PlotHover = new ImmutableSolidColorBrush(Color.FromRgb(57, 102, 84));
    private static readonly IBrush PlotPressed = new ImmutableSolidColorBrush(Color.FromRgb(30, 68, 55));
    private readonly ShellViewModel shell;
    private readonly PlaybackViewModel player;
    private readonly ExtensionsViewModel? extensions;
    private readonly PlaybackBar transport;
    private readonly Func<Guid, CatalogRow?> findTrack;
    private readonly Control normal;
    private readonly Border minimum;
    private readonly Grid visualization;
    private readonly Grid fullNowPlaying = new() { IsVisible = false };
    private readonly Border fullNowPlayingContent = new();
    private readonly Border? windowedNowPlayingContent;
    private readonly NowPlayingView? nowPlaying;
    private readonly Control? visualizerQueue;
    private readonly Button? visualizerQueueToggle;
    private bool showVisualizerQueue;
    private readonly Border chooser;
    private readonly VisualizationSurface plot = new();
    private readonly TextBlock minimumTitle = new() { FontWeight = FontWeight.SemiBold, FontSize = 22, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock minimumArtist = new() { TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock visualTrack = new() { Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock visualCaption = new() { FontSize = 18, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White };
    private readonly TextBlock visualStatus = new() { Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap };
    private readonly Button showFull;
    private readonly Button exitBounded;
    private readonly Button exitFull;
    private readonly Button exitMinimum;
    private readonly Button cancelChooser;
    private readonly Button? inspectVisualization;
    private readonly Border? pluginDiagnostics;
    private readonly VisualizationPickerReview? visualizationPicker;
    private readonly Dictionary<PresentationMode, Button> choices = [];
    private readonly Dictionary<PresentationMode, WindowGeometry> windowed = [];
    private Cursor? wait;
    private PresentationMode appliedMode = PresentationMode.Normal;
    private IInputElement? beforeFullFocus;

    /// <summary>Hosts the normal workspace and playback surfaces beside the same output controls.</summary>
    /// <remarks>2026-11-26: Host SCR24 above the workspace so playback can continue during FR-PLUGINS-001#ac-recovery.</remarks>
    /// <remarks>2026-12-29: Both full-screen surfaces project the same queue owner for FR-PLAYQUEUE-001#ac-fullscreen-queue.</remarks>
    internal PlayerPresentationsView(Control normal, PlaybackBar transport, ShellViewModel shell, PlaybackViewModel player,
        ExtensionsViewModel? extensions, Func<Guid, CatalogRow?> findTrack, Border? pluginDiagnostics = null,
        Border? windowedNowPlayingContent = null, QueueView? nowPlayingQueue = null, QueueView? visualizerQueue = null)
    {
        this.normal = normal;
        this.transport = transport;
        this.shell = shell;
        this.player = player;
        this.extensions = extensions;
        this.pluginDiagnostics = pluginDiagnostics;
        this.findTrack = findTrack;
        this.windowedNowPlayingContent = windowedNowPlayingContent;
        nowPlaying = windowedNowPlayingContent?.Child as NowPlayingView;
        this.visualizerQueue = visualizerQueue;
        AutomationProperties.SetAutomationId(this, "Player.Presentation.Surface");
        exitMinimum = ModeButton("Normal view", "SCR16.C02", WindowGlyph, new(PresentationMode.Normal));
        var identity = new StackPanel { Children = { minimumTitle, minimumArtist } }.WithSpacing(gap: 4);
        var compactArtwork = new Border { Width = 54, Height = 54, CornerRadius = new CornerRadius(5), Background = new SolidColorBrush(Color.FromRgb(35, 89, 67)),
            Child = new PathIcon { Width = 27, Height = 27, Foreground = Brushes.White, Data = Geometry.Parse("M 6,2 L 15,0 V 11 C 15,14 10,15 10,12 C 10,10 12,9 13,9 V 4 L 8,5 V 13 C 8,16 3,17 3,14 C 3,12 5,11 6,11 Z") } };
        var compactHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Children = { compactArtwork, identity, exitMinimum } }.WithSpacing(columnGap: 14);
        Grid.SetColumn(identity, 1);
        Grid.SetColumn(exitMinimum, 2);
        exitMinimum.VerticalAlignment = VerticalAlignment.Center;
        minimum = new Border { Child = compactHeader }.WithSpacing(padding: new Thickness(14));
        AutomationProperties.SetAutomationId(minimum, "Player.Minimum");
        AutomationProperties.SetAutomationId(minimumTitle, "Player.Minimum.Title");

        showFull = StylePlotAction(ModeButton("Full screen", "SCR17.C01", FullGlyph, new(PresentationMode.FullVisualization)));
        exitBounded = StylePlotAction(ModeButton("Exit visualization", "SCR17.C02", BackGlyph, new(PresentationMode.Normal)));
        exitFull = StylePlotAction(ModeButton("Exit full screen", "SCR18.C01", BackGlyph, ModeSelection.RestoreWindowed));
        var visualActions = new StackPanel { Orientation = Orientation.Horizontal, Children = { showFull, exitBounded, exitFull } }.WithSpacing(gap: 6);
        var visualHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children =
            { new StackPanel { Children = { visualCaption, visualTrack } }.WithSpacing(gap: 3), visualActions } }.WithSpacing(margin: new Thickness(14));
        Grid.SetColumn(visualActions, 1);
        visualHeader.VerticalAlignment = VerticalAlignment.Top;
        visualStatus.HorizontalAlignment = HorizontalAlignment.Center;
        var visualFeedback = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, Children = { visualStatus } }.WithSpacing(gap: 8);
        if (extensions is not null)
        {
            visualizationPicker = new(extensions);
            visualActions.Children.Insert(0, StylePlotAction(LibraryView.IconButton("Choose visualization", "Player.Visualization.Picker.Open",
                VisualizationPickerReview.Glyph, extensions.OpenVisualizationPickerCommand)));
            inspectVisualization = StylePlotAction(LibraryView.IconButton("Open plugin diagnostics", "Player.Visualization.Diagnostics",
                PluginDiagnosticsReview.Glyph, extensions.InspectDiagnosticsCommand));
            inspectVisualization.HorizontalAlignment = HorizontalAlignment.Center;
            visualFeedback.Children.Add(inspectVisualization);
        }
        var plotContent = new Grid { Children = { plot, visualHeader, visualFeedback } };
        visualization = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { plotContent } };
        if (visualizerQueue is not null)
        {
            visualizerQueueToggle = CreateQueueToggle("Player.FullVisualization.QueueToggle", visible =>
            {
                showVisualizerQueue = visible;
                ProjectQueueVisibility(shell.State?.Mode ?? PresentationMode.Normal);
            });
            visualActions.Children.Insert(0, StylePlotAction(visualizerQueueToggle));
            AddQueuePane(visualization, visualizerQueue, "Player.FullVisualization.Queue");
        }
        AutomationProperties.SetAutomationId(plot, "Player.Visualization.Values");
        AutomationProperties.SetAutomationId(visualization, "Player.Visualization");
        AutomationProperties.SetAutomationId(visualStatus, "Player.Visualization.Status");

        if (nowPlaying is not null)
        {
            var nowPlayingActions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            if (nowPlayingQueue is not null)
            {
                nowPlayingActions.Children.Add(CreateQueueToggle("Player.FullNowPlaying.QueueToggle", visible => nowPlayingQueue.IsVisible = visible));
                AddQueuePane(fullNowPlaying, nowPlayingQueue, "Player.FullNowPlaying.Queue");
                Grid.SetRow(nowPlayingQueue, 1);
            }
            nowPlayingActions.Children.Add(ModeButton("Exit full screen", "Player.FullNowPlaying.Exit", BackGlyph, ModeSelection.RestoreWindowed));
            fullNowPlaying.ColumnDefinitions = new ColumnDefinitions("*,Auto");
            fullNowPlaying.RowDefinitions = new RowDefinitions("Auto,*");
            Grid.SetColumnSpan(nowPlayingActions, 2);
            Grid.SetRow(fullNowPlayingContent, 1);
            fullNowPlaying.Children.Add(nowPlayingActions);
            fullNowPlaying.Children.Add(fullNowPlayingContent);
            AutomationProperties.SetAutomationId(fullNowPlaying, "Player.FullNowPlaying");
        }

        var menu = new StackPanel { MinWidth = 228, Children = { new TextBlock { Text = "Presentation", FontWeight = FontWeight.SemiBold } } }.WithSpacing(gap: 5);
        foreach (var mode in Enum.GetValues<PresentationMode>())
        {
            if (mode == PresentationMode.FullNowPlaying && nowPlayingQueue is null)
                continue;
            var option = new Button { Content = Caption(mode), HorizontalAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetAutomationId(option, $"Player.Presentation.Choose.{mode}");
            option.Click += async (_, _) => await ChooseAsync(mode);
            choices.Add(mode, option);
            menu.Children.Add(option);
        }
        cancelChooser = new Button { Content = "Cancel", Command = shell.CancelDialogCommand, HorizontalAlignment = HorizontalAlignment.Right };
        AutomationProperties.SetAutomationId(cancelChooser, "Player.Presentation.Cancel");
        menu.Children.Add(cancelChooser);
        chooser = WorkspaceDialog.Frame(menu);
        if (chooser.Child is Control menuSheet)
        {
            menuSheet.HorizontalAlignment = HorizontalAlignment.Right;
            menuSheet.VerticalAlignment = VerticalAlignment.Top;
        }
        AutomationProperties.SetAutomationId(chooser, "Player.Presentation.Chooser");
        chooser.IsVisible = false;
        var content = new Grid { Children = { normal, minimum, visualization, fullNowPlaying } };
        var overlays = new List<Control>();
        if (pluginDiagnostics is not null)
            overlays.Add(pluginDiagnostics);
        if (visualizationPicker is not null)
            overlays.Add(visualizationPicker.Dialog);
        var workspace = overlays.Count == 0 ? content : WorkspaceDialog.Attach(content, [.. overlays]);
        var frame = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Children = { workspace, transport } };
        Grid.SetRow(transport, 1);
        Content = WorkspaceDialog.Attach(frame, chooser);
        AddHandler(KeyDownEvent, EscapeRequested, RoutingStrategies.Tunnel | RoutingStrategies.Bubble);
        AttachedToVisualTree += (_, _) =>
        {
            shell.PropertyChanged += ShellChanged;
            player.PropertyChanged += PlayerChanged;
            if (extensions is not null)
                extensions.PropertyChanged += VisualizationChanged;
            Project();
            ProjectVisualization();
            RefreshMetadata();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            shell.PropertyChanged -= ShellChanged;
            player.PropertyChanged -= PlayerChanged;
            if (extensions is not null)
                extensions.PropertyChanged -= VisualizationChanged;
            SetWaiting(false);
        };
        Project();
        ProjectVisualization();
        RefreshMetadata();
    }

    /// <summary>Provides the normal player's mode chooser entry point.</summary>
    internal static Button CreateChooserButton(ShellViewModel shell) =>
        LibraryView.IconButton("Presentation", "Player.Presentation.Open", WindowGlyph, shell.OpenPresentationChooserCommand);

    /// <summary>Projects current track titles without replacing the playback owner or transport.</summary>
    internal void RefreshMetadata()
    {
        var id = player.State?.ActiveTrackId;
        var track = id is { } selected ? findTrack(selected) : null;
        minimumTitle.Text = track?.Title ?? (id is null ? "No track selected" : "Track");
        minimumArtist.Text = track?.Artist;
        visualTrack.Text = string.Join(" · ", new[] { minimumTitle.Text, track?.Artist, track?.Album }.Where(value => !string.IsNullOrWhiteSpace(value)));
    }

    private Button ModeButton(string label, string id, string glyph, ModeSelection selection)
    {
        var button = LibraryView.IconButton(label, id, glyph, shell.ChangePresentationCommand);
        button.CommandParameter = selection;
        return button;
    }

    /// <summary>Changes the visibility of one queue projection without issuing a playback command.</summary>
    /// <remarks>2026-12-29: Retain each surface's own toggle state for FR-PLAYQUEUE-001#ac-fullscreen-queue.</remarks>
    private static Button CreateQueueToggle(string id, Action<bool> setVisible)
    {
        var visible = false;
        var button = new Button { Content = "Show queue" };
        AutomationProperties.SetAutomationId(button, id);
        button.Click += (_, _) =>
        {
            visible = !visible;
            button.Content = visible ? "Hide queue" : "Show queue";
            setVisible(visible);
        };
        return button;
    }

    /// <summary>Adds the existing queue controls beside a full-screen surface.</summary>
    /// <remarks>2026-12-29: Keep the transport outside the queue panel for FR-PLAYQUEUE-001#ac-fullscreen-queue.</remarks>
    private static void AddQueuePane(Grid surface, QueueView queue, string id)
    {
        queue.Width = 420;
        queue.IsVisible = false;
        AutomationProperties.SetAutomationId(queue, id);
        Grid.SetColumn(queue, 1);
        surface.Children.Add(queue);
    }

    /// <summary>Pairs an opaque background with a readable icon against the dark visualization.</summary>
    /// <remarks>2026-11-26: Keep SCR17 and SCR18 legible in both themes for FR-PLAYER-001#ac-modes.</remarks>
    private static Button StylePlotAction(Button button)
    {
        button.Background = PlotAction;
        button.Foreground = Brushes.White;
        button.Resources["ButtonBackgroundPointerOver"] = PlotHover;
        button.Resources["ButtonForegroundPointerOver"] = Brushes.White;
        button.Resources["ButtonBackgroundPressed"] = PlotPressed;
        button.Resources["ButtonForegroundPressed"] = Brushes.White;
        return button;
    }

    private OverlayState? CurrentChooser => shell.State is { Overlays.IsDefaultOrEmpty: false } state &&
        state.Overlays[^1] is { Intent: OverlayIntent.ChoosePresentation } overlay && overlay.OwnerId == shell.WindowId ? overlay : null;

    private async Task ChooseAsync(PresentationMode mode)
    {
        if (CurrentChooser is not { } opened || !shell.ChangePresentationCommand.CanExecute(new(mode)))
            return;
        await shell.ChangePresentationCommand.ExecuteAsync(new(mode));
        if (shell.Failure is null && shell.State?.Mode == mode && CurrentChooser?.OverlayId == opened.OverlayId && shell.CloseDialogCommand.CanExecute(opened.OverlayId))
            await shell.CloseDialogCommand.ExecuteAsync(opened.OverlayId);
    }

    /// <summary>Dismisses the opened dialog before leaving the active visualization mode.</summary>
    /// <remarks>2026-11-26: Close SCR24 using its existing command for FR-PLUGINS-001#ac-recovery.</remarks>
    private async void EscapeRequested(object? sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape || args.Handled)
            return;
        if (CurrentChooser is { } opened && shell.CancelDialogCommand.CanExecute(opened.OverlayId))
        {
            args.Handled = true;
            await shell.CancelDialogCommand.ExecuteAsync(opened.OverlayId);
        }
        else if (pluginDiagnostics?.IsVisible == true && extensions is not null)
        {
            args.Handled = true;
            extensions.CloseDiagnosticsCommand.Execute(null);
        }
        else if (visualizationPicker?.Dialog.IsVisible == true && extensions is not null)
        {
            args.Handled = true;
            if (extensions.CancelVisualizationPickerCommand.CanExecute(null))
                extensions.CancelVisualizationPickerCommand.Execute(null);
        }
        else if (CurrentChooser is null && shell.State?.Mode is (PresentationMode.FullVisualization or PresentationMode.FullNowPlaying) &&
            shell.ChangePresentationCommand.CanExecute(ModeSelection.RestoreWindowed))
        {
            args.Handled = true;
            await shell.ChangePresentationCommand.ExecuteAsync(ModeSelection.RestoreWindowed);
        }
    }

    private void Project()
    {
        var mode = shell.State?.Mode ?? PresentationMode.Normal;
        var open = CurrentChooser;
        var wasOpen = chooser.IsVisible;
        if (appliedMode != mode && TopLevel.GetTopLevel(this) is Window window)
            SetWindowMode(window, mode);
        normal.IsVisible = mode == PresentationMode.Normal;
        minimum.IsVisible = mode == PresentationMode.Minimum;
        visualization.IsVisible = mode is PresentationMode.BoundedVisualization or PresentationMode.FullVisualization;
        ProjectNowPlaying(mode == PresentationMode.FullNowPlaying);
        ProjectQueueVisibility(mode);
        AutomationProperties.SetName(this, Caption(mode));
        showFull.IsVisible = exitBounded.IsVisible = mode == PresentationMode.BoundedVisualization;
        exitFull.IsVisible = mode == PresentationMode.FullVisualization;
        cancelChooser.CommandParameter = open?.OverlayId;
        foreach (var (choice, button) in choices)
        {
            button.Content = choice == mode ? Caption(choice) + " ✓" : Caption(choice);
            button.IsEnabled = !shell.IsWriting;
        }
        chooser.IsVisible = open is not null;
        SetWaiting(chooser.IsVisible && shell.IsWriting);
        if (!wasOpen && chooser.IsVisible && choices.TryGetValue(mode, out var focusedChoice))
            focusedChoice.Focus();
        transport.ApplyPresentation(mode);
    }

    /// <summary>Places the same Now Playing view in the active layout.</summary>
    /// <remarks>2026-12-29: Avoid replacing the view or playback session for FR-PLAYQUEUE-001#ac-fullscreen-queue.</remarks>
    private void ProjectNowPlaying(bool full)
    {
        if (nowPlaying is null || windowedNowPlayingContent is null)
            return;
        if (full != fullNowPlaying.IsVisible)
        {
            var previous = full ? windowedNowPlayingContent : fullNowPlayingContent;
            var next = full ? fullNowPlayingContent : windowedNowPlayingContent;
            previous.Child = null;
            next.Child = nowPlaying;
            fullNowPlaying.IsVisible = full;
        }
    }

    /// <summary>Projects the visualizer queue only in the active full-screen mode.</summary>
    /// <remarks>2026-12-29: Restore the visualizer-specific visibility when re-entered for FR-PLAYQUEUE-001#ac-fullscreen-queue.</remarks>
    private void ProjectQueueVisibility(PresentationMode mode)
    {
        if (visualizerQueue is not null && visualizerQueueToggle is not null)
        {
            visualizerQueueToggle.IsVisible = mode == PresentationMode.FullVisualization;
            visualizerQueue.IsVisible = visualizerQueueToggle.IsVisible && showVisualizerQueue;
        }
    }

    private void SetWindowMode(Window window, PresentationMode mode)
    {
        var previous = appliedMode;
        appliedMode = mode;
        var wasFull = previous is PresentationMode.FullVisualization or PresentationMode.FullNowPlaying;
        if (!wasFull)
            windowed[previous] = new(window.Width, window.Height, window.MinWidth, window.MinHeight, window.CanResize, window.WindowState);
        if (mode is PresentationMode.FullVisualization or PresentationMode.FullNowPlaying)
        {
            if (!wasFull)
                beforeFullFocus = window.FocusManager?.GetFocusedElement();
            window.WindowState = WindowState.FullScreen;
            return;
        }
        var size = windowed.GetValueOrDefault(mode) ?? (mode == PresentationMode.Minimum
            ? new WindowGeometry(650, 223, 380, 175, false, WindowState.Normal)
            : new WindowGeometry(900, 610, 480, 320, true, WindowState.Normal));
        window.WindowState = WindowState.Normal;
        window.MinWidth = size.MinWidth;
        window.MinHeight = size.MinHeight;
        window.Width = size.Width;
        window.Height = size.Height;
        window.CanResize = size.CanResize;
        window.WindowState = size.State;
        if (wasFull)
        {
            var returnFocus = beforeFullFocus;
            beforeFullFocus = null;
            if (returnFocus is Control control)
                Dispatcher.UIThread.Post(() =>
                {
                    if (control.IsEffectivelyVisible && control.IsEffectivelyEnabled)
                        control.Focus();
                });
        }
    }

    private static string Caption(PresentationMode mode) => mode switch
    {
        PresentationMode.BoundedVisualization => "Bounded Visualization",
        PresentationMode.FullVisualization => "Full Visualization",
        PresentationMode.FullNowPlaying => "Full-screen Now Playing",
        _ => mode.ToString()
    };

    /// <summary>Offers diagnostics for the exact version that owns a detached visualization.</summary>
    /// <remarks>2026-11-26: Bind the STB16 recovery entry to FR-PLUGINS-001#ac-recovery.</remarks>
    private void ProjectVisualization()
    {
        var state = extensions?.Visualization;
        plot.Project(state);
        visualCaption.Text = state?.Choice switch
        {
            { PluginId: not null, ContributionId: var contribution } => contribution,
            { ContributionId: "waveform" } => "Waveform",
            _ => "Spectrum"
        };
        visualStatus.Text = state switch
        {
            { DetachedReason: { } code } => $"Visualization detached · {code}",
            { Supported: false } => "Visualization unavailable for this engine",
            { Frame: not null } => string.Empty,
            _ => "Waiting for audio"
        };
        visualStatus.IsVisible = !string.IsNullOrEmpty(visualStatus.Text);
        if (inspectVisualization is not null)
        {
            var version = state is { DetachedReason: not null, Choice: { PluginId: { } id, Version: { } selected } }
                ? new PluginVersion(id, selected) : null;
            inspectVisualization.CommandParameter = version;
            inspectVisualization.IsVisible = version is not null;
        }
    }

    private void ShellChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(ShellViewModel.State) or nameof(PresentationViewModel.IsWriting))
            Project();
    }

    private void PlayerChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(PlaybackViewModel.State))
            RefreshMetadata();
    }

    private void VisualizationChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ExtensionsViewModel.Visualization))
            ProjectVisualization();
    }

    private void SetWaiting(bool waiting)
    {
        if (waiting)
        {
            wait ??= new Cursor(StandardCursorType.Wait);
            chooser.Cursor = wait;
        }
        else if (wait is { } cursor)
        {
            chooser.ClearValue(CursorProperty);
            cursor.Dispose();
            wait = null;
        }
    }

    private sealed record WindowGeometry(double Width, double Height, double MinWidth, double MinHeight, bool CanResize, WindowState State);
}
