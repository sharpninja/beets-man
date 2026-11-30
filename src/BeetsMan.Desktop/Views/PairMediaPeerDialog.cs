using System.ComponentModel;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using BeetsMan.Desktop.Application.MediaSync;
using BeetsMan.Desktop.Presentation;
using CommunityToolkit.Mvvm.Input;

namespace BeetsMan.Desktop.Views;

/// <summary>Reviews the configured path for a registered device before offering its share.</summary>
/// <remarks>2026-11-26: Bind SCR51 for FR-FILESYNC-001#ac-mirror, ac-layouts and FR-DISPATCH-001#ac-wait-pointer.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed class PairMediaPeerDialog
{
    internal const string ShareGlyph = "M 2,7 H 3.5 V 12 H 10.5 V 7 H 12 V 13.5 H 2 Z M 6.25,10 V 4 L 4.6,5.65 L 3.55,4.6 L 7,1.15 L 10.45,4.6 L 9.4,5.65 L 7.75,4 V 10 Z";
    private readonly MediaSyncViewModel model;
    private readonly ShellViewModel shell;
    private readonly TextBox native = Named(new TextBox(), "Pairing.DeviceId");
    private readonly RadioButton mirror = new() { GroupName = "MediaShareKind", Content = "PC mirror" };
    private readonly RadioButton android = Named(new RadioButton { GroupName = "MediaShareKind", Content = "Android export" }, "Pairing.Android");
    private readonly TextBlock name = new();
    private readonly TextBlock destination = Named(new TextBlock { TextWrapping = TextWrapping.Wrap }, "Pairing.Destination");
    private readonly TextBlock feedback = new() { TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel fields;
    private readonly Button share;
    private readonly Button cancel;
    private Cursor? wait;
    private Guid? displayedOverlay;
    private bool resetting;

    /// <summary>Hosts the review on the existing shell overlay and binds its typed commands.</summary>
    /// <remarks>2026-11-26: Keep SCR51 separate from Android export selection for FR-FILESYNC-001#ac-layouts.</remarks>
    internal PairMediaPeerDialog(MediaSyncViewModel model, ShellViewModel shell)
    {
        this.model = model;
        this.shell = shell;
        AutomationProperties.SetName(native, "Syncthing device ID");
        AutomationProperties.SetAutomationId(mirror, "Pairing.PcMirror");
        AutomationProperties.SetAutomationId(feedback, "Pairing.Status");
        share = LibraryView.IconButton("Share files", "SCR51.C01", ShareGlyph, model.ApprovePairingCommand);
        cancel = LibraryView.IconButton("Cancel", "SCR51.C02", CliPlaybackPanel.CloseGlyph, shell.CancelDialogCommand);
        fields = new StackPanel
        {
            Children =
            {
                new TextBlock { Text = "Syncthing device ID" }, native,
                new StackPanel { Orientation = Orientation.Horizontal, Children = { mirror, android } }.WithSpacing(gap: 15),
                new TextBlock { Text = "Share destination", FontWeight = FontWeight.SemiBold }, name, destination
            }
        }.WithSpacing(gap: 8);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancel, share } }.WithSpacing(gap: 8);
        Dialog = Named(WorkspaceDialog.Frame(new StackPanel
        {
            Children =
            {
                new TextBlock { Text = "Pair Media Peer", FontSize = 23, FontWeight = FontWeight.SemiBold },
                new TextBlock { Text = "Connect a receiving device through Syncthing-Fork.", TextWrapping = TextWrapping.Wrap },
                fields, feedback, actions
            }
        }.WithSpacing(gap: 12), maxWidth: 520, centered: true), "Pairing.Dialog");
        Dialog.IsVisible = false;
        native.TextChanged += (_, _) => RequestCandidate();
        mirror.IsCheckedChanged += (_, _) => { if (mirror.IsChecked == true) RequestCandidate(); };
        android.IsCheckedChanged += (_, _) => { if (android.IsChecked == true) RequestCandidate(); };
        Dialog.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape && cancel.IsEffectivelyEnabled && displayedOverlay is { } id)
            {
                shell.CancelDialogCommand.Execute(id);
                args.Handled = true;
            }
        };
        Dialog.AttachedToVisualTree += (_, _) =>
        {
            shell.PropertyChanged += ShellChanged;
            model.PropertyChanged += ModelChanged;
            model.ApprovePairingCommand.PropertyChanged += CommandChanged;
            model.LookupPairingCommand.PropertyChanged += CommandChanged;
            ProjectOverlay();
        };
        Dialog.DetachedFromVisualTree += (_, _) =>
        {
            shell.PropertyChanged -= ShellChanged;
            model.PropertyChanged -= ModelChanged;
            model.ApprovePairingCommand.PropertyChanged -= CommandChanged;
            model.LookupPairingCommand.PropertyChanged -= CommandChanged;
            Dialog.Cursor = null;
            wait?.Dispose();
            wait = null;
        };
    }

    /// <summary>Gets the overlay attached to the window's shared dialog host.</summary>
    internal Border Dialog { get; }

    private void RequestCandidate()
    {
        if (resetting || displayedOverlay is null)
            return;
        model.LookupPairingCommand.Execute(new GetMediaPairingCandidate(native.Text ?? string.Empty,
            android.IsChecked == true ? MediaPeerKind.Android : MediaPeerKind.PcMirror));
    }

    private void ShellChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ShellViewModel.State))
            ProjectOverlay();
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(MediaSyncViewModel.PairingCandidate) or nameof(MediaSyncViewModel.Failure) or
            nameof(MediaSyncViewModel.IsInteractionBlocked) or nameof(MediaSyncViewModel.IsWriting))
            ProjectReview();
    }

    private void CommandChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(IAsyncRelayCommand.IsRunning))
            ProjectReview();
    }

    /// <summary>Opens or retires the form only when the shell changes the owned pairing overlay.</summary>
    /// <remarks>2026-11-26: Restore focus and retire late reads for FR-DISPATCH-001#ac-update.</remarks>
    private void ProjectOverlay()
    {
        var current = model.ActivePairingOverlay;
        if (displayedOverlay != current)
        {
            displayedOverlay = current;
            model.ResetPairingReview();
            resetting = true;
            try
            {
                native.Text = string.Empty;
                mirror.IsChecked = true;
            }
            finally { resetting = false; }
            cancel.CommandParameter = current;
            Dialog.IsVisible = current is not null;
            if (current is not null)
                Dispatcher.UIThread.Post(() => { if (displayedOverlay == current) native.Focus(); }, DispatcherPriority.Input);
        }
        ProjectReview();
    }

    /// <summary>Shows the resolved destination and applies the system pointer only while approval blocks the form.</summary>
    /// <remarks>2026-11-26: Keep SCR51 editable while looking up candidates for FR-DISPATCH-001#ac-wait-pointer.</remarks>
    private void ProjectReview()
    {
        if (displayedOverlay is null)
        {
            Dialog.Cursor = null;
            return;
        }
        var busy = model.ApprovePairingCommand.IsRunning || model.IsInteractionBlocked;
        var finding = model.LookupPairingCommand.IsRunning;
        Dialog.Cursor = busy ? wait ??= new Cursor(StandardCursorType.Wait) : null;
        fields.IsEnabled = !busy;
        cancel.IsEnabled = !busy;
        share.IsEnabled = !busy && !finding && !model.IsWriting && model.PairingCandidate is not null;
        name.Text = model.PairingCandidate?.Name;
        name.IsVisible = name.Text is not null;
        destination.Text = model.PairingCandidate?.Share.LocalRoot;
        feedback.Text = DescribeStatus(finding, model.Failure, model.PairingCandidate);
        feedback.IsVisible = !string.IsNullOrEmpty(feedback.Text);
    }

    private static string? DescribeStatus(bool finding, PresentationFailure? failure, MediaPairingCandidate? candidate)
    {
        if (finding)
            return "Looking up the registered device…";
        if (failure?.Kind == PresentationFailureKind.Conflict)
            return candidate is null ? "The registered share changed. Check the device ID and try again." :
                "The registered share changed. Review the current destination before sharing.";
        if (failure?.Issues.Any(issue => issue.Code == "pairing-peer-unavailable") == true)
            return "No registered device with that ID is configured for this share type.";
        if (failure is not null)
            return failure.Code ?? string.Join(Environment.NewLine, failure.Issues.Select(issue => issue.Code));
        return candidate is null ? null : $"Accept the share on {candidate.Name}.";
    }

    private static T Named<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }
}
