using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using BeetsMan.Desktop.Application.MediaSync;
using BeetsMan.Desktop.Presentation;

namespace BeetsMan.Desktop.Views;

/// <summary>Shows actual receiver progress and opens details for the inspected transfer.</summary>
/// <remarks>2026-11-26: Share the STB10 and STB20 transfer status for FR-FILESYNC-001#ac-safety.</remarks>
/// <remarks>2026-11-26: Show the receiver-confirmed byte totals beside file counts in SCR50.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed class SyncTransferStatus : StackPanel
{
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly ProgressBar progress = new() { Height = 6 };
    private readonly Button details;

    /// <summary>Creates the progress controls for a particular Sync view.</summary>
    internal SyncTransferStatus(MediaSyncViewModel model, string automationPrefix)
    {
        this.WithSpacing(gap: 6);
        AutomationProperties.SetAutomationId(status, automationPrefix + ".Progress");
        details = LibraryView.IconButton("Transfer error details", automationPrefix + ".Details",
            "F0 M 7,0 L 14,13 H 0 Z M 6.3,4 H 7.7 V 8.5 H 6.3 Z M 6.3,10 H 7.7 V 11.4 H 6.3 Z",
            model.OpenTransferErrorCommand);
        Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { status, details } }.WithSpacing(gap: 8));
        Children.Add(progress);
    }

    /// <summary>Projects the current failure and count without estimating unobserved progress.</summary>
    internal void Project(MediaTransferState? transfer, string? feedback = null)
    {
        status.Text = transfer is null ? feedback : DescribeTransfer(transfer);
        details.CommandParameter = transfer?.TransferId ?? Guid.Empty;
        details.IsVisible = transfer?.FailureCode is not null;
        progress.IsVisible = transfer?.TotalBytes > 0 || transfer?.TotalFiles > 0;
        progress.Value = transfer switch
        {
            { TotalBytes: > 0 } bytes => (double)bytes.BytesTransferred / bytes.TotalBytes.Value * 100,
            { FilesVerified: { } verified, TotalFiles: > 0 } files => (double)verified / files.TotalFiles.Value * 100,
            _ => 0
        };
        IsVisible = status.Text is not null;
    }

    private static string DescribeTransfer(MediaTransferState state)
    {
        var phase = state switch
        {
            { Phase: TransferPhase.Failed } => "Transfer failed",
            { FailureCode: not null } => "Transfer interrupted",
            { Phase: TransferPhase.Complete } => "Transfer complete",
            { Phase: TransferPhase.Running } => "Transferring",
            { Phase: TransferPhase.Paused } => "Transfer paused",
            _ => "Transfer queued"
        };
        var files = state is { FilesVerified: { } verified, TotalFiles: { } expected } ? $"{verified} of {expected} files" : null;
        var bytes = state.TotalBytes is > 0 ? $"{FormatByteCount(state.BytesTransferred)} of {FormatByteCount(state.TotalBytes.Value)}" : null;
        return string.Join(" · ", new[] { phase, files, bytes }.Where(part => part is not null));
    }

    private static string FormatByteCount(long bytes) => bytes switch
    {
        >= 1_000_000_000 => $"{bytes / 1_000_000_000m:0.##} GB",
        >= 1_000_000 => $"{bytes / 1_000_000m:0.##} MB",
        >= 1_000 => $"{bytes / 1_000m:0.##} kB",
        _ => $"{bytes} B"
    };
}
