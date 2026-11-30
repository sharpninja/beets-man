using System.ComponentModel;
using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using BeetsMan.Desktop.Presentation;
using CommunityToolkit.Mvvm.Input;

namespace BeetsMan.Desktop.Views;

/// <summary>Displays the exact receiving folder and the last successful observation of the transfer.</summary>
/// <remarks>2026-11-26: Bind SCR55 in STB10 and STB20 for FR-FILESYNC-001#ac-safety and FR-DISPATCH-001#ac-wait-pointer.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed class TransferErrorReview
{
    private readonly MediaSyncViewModel model;
    private readonly TextBlock device = Text();
    private readonly TextBlock reason = Text();
    private readonly TextBlock folder = Text();
    private readonly TextBlock lastVerified = Text();
    private readonly TextBlock feedback = Text();
    private readonly Button retry;
    private readonly Button close;
    private Cursor? wait;

    /// <summary>Builds SCR55 using the shared workspace dialog and the existing transfer commands.</summary>
    internal TransferErrorReview(MediaSyncViewModel model)
    {
        this.model = model;
        retry = LibraryView.IconButton("Retry transfer", "SCR55.C01", SyncDirectoryView.RefreshGlyph, model.RetryTransferCommand);
        close = LibraryView.IconButton("Close transfer error", "SCR55.C02", CliPlaybackPanel.CloseGlyph, model.CloseTransferErrorCommand);
        AutomationProperties.SetAutomationId(folder, "Sync.Transfer.ReceivingFolder");
        AutomationProperties.SetAutomationId(lastVerified, "Sync.Transfer.LastVerified");
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { close, retry } }.WithSpacing(gap: 8);
        var panel = new StackPanel { Children =
        {
            new TextBlock { Text = "Transfer Error", FontSize = 24, FontWeight = FontWeight.SemiBold },
            device, reason, new TextBlock { Text = "Folder", FontWeight = FontWeight.SemiBold }, folder,
            new TextBlock { Text = "Last verified progress", FontWeight = FontWeight.SemiBold }, lastVerified, feedback, actions
        } }.WithSpacing(gap: 10);
        Dialog = WorkspaceDialog.Frame(panel, maxWidth: 550, centered: true);
        AutomationProperties.SetAutomationId(Dialog, "Sync.Transfer.Error");
        Dialog.AttachedToVisualTree += (_, _) =>
        {
            model.PropertyChanged += ModelChanged;
            model.RetryTransferCommand.PropertyChanged += RetryChanged;
            Refresh();
        };
        Dialog.DetachedFromVisualTree += (_, _) =>
        {
            model.PropertyChanged -= ModelChanged;
            model.RetryTransferCommand.PropertyChanged -= RetryChanged;
            Dialog.Cursor = null;
            wait?.Dispose();
            wait = null;
        };
        Dialog.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape && close.IsEffectivelyEnabled)
            {
                model.CloseTransferErrorCommand.Execute(null);
                args.Handled = true;
            }
        };
        Refresh();
    }

    /// <summary>Gets the modal hosted by the owning Library window.</summary>
    internal Border Dialog { get; }

    private void ModelChanged(object? sender, PropertyChangedEventArgs args) => Refresh();

    private void RetryChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(IAsyncRelayCommand.IsRunning))
            Refresh();
    }

    /// <summary>Projects information verified by the receiver and blocks this dialog until Retry settles.</summary>
    private void Refresh()
    {
        var transfer = model.Transfer;
        Dialog.IsVisible = model.IsTransferErrorOpen && transfer is not null;
        var blocked = model.IsInteractionBlocked || model.RetryTransferCommand.IsRunning;
        Dialog.Cursor = Dialog.IsVisible && blocked ? wait ??= new(StandardCursorType.Wait) : null;
        close.IsEnabled = !blocked;
        retry.IsEnabled = !blocked && model.RetryTransferCommand.CanExecute(null);
        if (!Dialog.IsVisible || transfer is null)
            return;
        var peerId = model.State?.Shares.FirstOrDefault(share => share.ShareId == transfer.ShareId)?.PeerId;
        device.Text = model.State?.Peers.FirstOrDefault(peer => peer.PeerId == peerId)?.Name ?? "Android export";
        reason.Text = transfer.FailureCode switch
        {
            "export-receiver-folder-unavailable" or "export-receiver-access-denied" =>
                "The receiving folder is unavailable. Restore access on the device, then retry.",
            "export-receiver-folder-paused" => "The receiving folder is paused. Resume sharing on the device, then retry.",
            "export-receiver-awaiting-acceptance" => "Accept the receiving folder on the device, then retry.",
            "export-receiver-folder-scope-mismatch" => "The receiving folder differs from the registered destination.",
            _ => transfer.Retryable ? "Check the connection to the receiving device, then retry." : "The transfer could not continue."
        };
        folder.Text = transfer.ReceivingFolder ?? "Unavailable";
        var observed = transfer.LastVerifiedAt?.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
        lastVerified.Text = (observed, transfer.FilesVerified) switch
        {
            ({ } time, { } files) => $"{time} · {files} files",
            ({ } time, null) => time,
            (null, { } files) => $"{files} files",
            _ => "No verified progress recorded"
        };
        feedback.Text = model.Failure is { } failure
            ? CliPlaybackPanel.FailureText(failure, "Could not retry the transfer.")
            : null;
        feedback.IsVisible = feedback.Text is not null;
    }

    private static TextBlock Text() => new() { TextWrapping = TextWrapping.Wrap };
}
