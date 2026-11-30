using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.MediaSync;
using BeetsMan.Desktop.Bootstrap;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class SyncWorkspaceScreenTests
{
    /// <summary>Reviews a native path collision, cancels its removal, and approves the exact subsequent layout replacement.</summary>
    /// <remarks>2026-11-27: Exercise the connected STB20 Cancel and Confirm branches for FR-FILESYNC-001#ac-layouts and ac-safety.</remarks>
    private static async Task VerifyConnectedLayoutAsync(NativeAndroidPublication publication, DesktopPresentation models, Window window,
        Func<string, Task> click, Func<Func<MediaTransferState, bool>, Task> awaitProgress, CancellationToken token)
    {
        var export = models.DeviceExport;
        var oldPlaylist = Path.Combine(publication.Share, publication.PlaylistPath);
        var newPlaylist = Path.Combine(publication.Share, publication.AlternatePlaylistPath);
        var collision = Path.Combine(publication.Share, publication.CollisionPath);
        var collisionBytes = await File.ReadAllBytesAsync(collision, token);
        var originalBytes = await File.ReadAllBytesAsync(oldPlaylist, token);
        var oldTransfer = export.Publication!.TransferId;

        await ReviewRemovalAsync(capture: true);
        await click("SCR54.C02");
        Assert.Null(export.RemovalProposal);
        Assert.Null(export.PreviewResult);
        Assert.Equal("musicolet", export.Layouts?.ActiveProfile?.ProfileId);
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(oldPlaylist, token));
        Assert.False(File.Exists(newPlaylist));
        Assert.Equal(collisionBytes, await File.ReadAllBytesAsync(collision, token));
        RemoteControlIntegrationTests.CaptureEvidence(window, "live-layout-cancelled.png");

        await ReviewRemovalAsync(capture: false);
        Find<CheckBox>("Sync.ExportReview.AcknowledgeRemoval").IsChecked = true;
        Assert.True(Find<Button>("SCR54.C01").IsEffectivelyEnabled);
        RemoteControlIntegrationTests.CaptureEvidence(window, "live-layout-removal-approved.png");
        ExportPublicationReceipt result;
        TransferRecoveryReceipt? recovery = null;
        try
        {
            if (publication.RecoverLayout)
                await publication.SetReceivingFolderPausedAsync(true, token);
            await click("SCR54.C01");
            await Assert.IsAssignableFrom<Task>(export.ConfirmOwnedRemovalCommand.ExecutionTask).WaitAsync(token);
            Assert.Null(export.Failure);
            result = Assert.IsType<ExportPublicationReceipt>(export.Publication);
            if (publication.RecoverLayout)
                recovery = await RecoverTransferAsync(Assert.IsType<Guid>(result.TransferId));
        }
        finally
        {
            if (publication.RecoverLayout)
                await publication.SetReceivingFolderPausedAsync(false, CancellationToken.None);
        }
        var transfer = Assert.IsType<Guid>(result.TransferId);
        Assert.NotEqual(oldTransfer, transfer);
        await awaitProgress(state => state.TransferId == transfer && state.Phase == TransferPhase.Complete);
        Assert.Equal(NativeAndroidPublication.AlternateProfile, export.Layouts?.ActiveProfile?.ProfileId);
        Assert.Equal((1, 1), (models.Sync.Transfer!.FilesVerified, models.Sync.Transfer.TotalFiles));
        Assert.Contains("1 of 1 files", Find<TextBlock>("Sync.Android.Transfer.Progress").Text, StringComparison.Ordinal);
        Assert.Contains("Alternate layout", Find<TextBlock>("Sync.Android.AssignedProfile").Text, StringComparison.Ordinal);
        Assert.False(File.Exists(oldPlaylist));
        var playlistBytes = NativeAndroidPublication.PlaylistBytes(publication.AlternatePlaylist);
        Assert.Equal(playlistBytes, await File.ReadAllBytesAsync(newPlaylist, token));
        Assert.Equal(collisionBytes, await File.ReadAllBytesAsync(collision, token));
        RemoteControlIntegrationTests.CaptureEvidence(window, "live-layout-replaced.png");
        await File.WriteAllTextAsync(publication.LayoutReceipt, JsonSerializer.Serialize(new
        {
            result.PublicationId, TransferId = transfer, PriorTransferId = oldTransfer,
            Removed = publication.PlaylistPath, New = publication.AlternatePlaylistPath,
            PlaylistSha256 = NativeAndroidPublication.Hash(playlistBytes), Collision = publication.CollisionPath,
            CollisionSha256 = NativeAndroidPublication.Hash(collisionBytes), models.Sync.Transfer.FilesVerified, models.Sync.Transfer.TotalFiles,
            Recovery = recovery
        }), token);

        T Find<T>(string id) where T : Control => Assert.Single(window.GetVisualDescendants().OfType<T>(),
            control => control.IsEffectivelyVisible && AutomationProperties.GetAutomationId(control) == id);

        async Task<TransferRecoveryReceipt> RecoverTransferAsync(Guid id)
        {
            await awaitProgress(state => state.TransferId == id && state.FailureCode == "export-receiver-folder-paused");
            var interrupted = models.Sync.Transfer!;
            Assert.True(interrupted.Retryable);
            Assert.NotEqual(TransferPhase.Complete, interrupted.Phase);
            Assert.Equal(0, interrupted.FilesVerified.GetValueOrDefault());
            Assert.Null(interrupted.LastVerifiedAt);
            await click("Sync.Android.Transfer.Details");
            Assert.True(models.Sync.IsTransferErrorOpen);
            Assert.Equal(NativeAndroidPublication.ReceiverRoot, Find<TextBlock>("Sync.Transfer.ReceivingFolder").Text);
            Assert.Equal(interrupted.FilesVerified is null ? "No verified progress recorded" : "0 files",
                Find<TextBlock>("Sync.Transfer.LastVerified").Text);
            RemoteControlIntegrationTests.CaptureEvidence(window, "live-layout-interrupted.png");
            await click("SCR55.C02");
            Assert.False(models.Sync.IsTransferErrorOpen);
            Assert.Equal(interrupted, models.Sync.Transfer);
            RemoteControlIntegrationTests.CaptureEvidence(window, "live-layout-error-closed.png");
            await click("Sync.Android.Transfer.Details");
            Assert.True(models.Sync.IsTransferErrorOpen);
            await publication.SetReceivingFolderPausedAsync(false, token);
            await click("SCR55.C01");
            await Assert.IsAssignableFrom<Task>(models.Sync.RetryTransferCommand.ExecutionTask).WaitAsync(token);
            Assert.False(models.Sync.IsTransferErrorOpen);
            Assert.Null(models.Sync.Failure);
            var accepted = Assert.IsType<MediaTransferState>(models.Sync.Transfer);
            Assert.Equal(id, accepted.TransferId);
            Assert.Equal(interrupted.ShareId, accepted.ShareId);
            Assert.True(accepted.Revision > interrupted.Revision);
            Assert.Null(accepted.FailureCode);
            RemoteControlIntegrationTests.CaptureEvidence(window, "live-layout-retry-accepted.png");
            return new(id, interrupted.Revision, accepted.Revision, interrupted.FailureCode!);
        }

        async Task ReviewRemovalAsync(bool capture)
        {
            await click("SCR50.C01");
            await Assert.IsAssignableFrom<Task>(export.OpenLayoutEditorCommand.ExecutionTask).WaitAsync(token);
            var profiles = Find<ComboBox>("Sync.LayoutReview.Profile");
            profiles.SelectedItem = Assert.Single(profiles.ItemsSource!.Cast<DeviceProfile>(),
                profile => profile.ProfileId == NativeAndroidPublication.AlternateProfile);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Equal("musicolet", export.Layouts?.ActiveProfile?.ProfileId);
            if (capture)
                RemoteControlIntegrationTests.CaptureEvidence(window, "live-layout-selected.png");
            await click("SCR52.C01");
            await Assert.IsAssignableFrom<Task>(export.PreviewLayoutCommand.ExecutionTask).WaitAsync(token);
            var blocked = Assert.IsType<DeviceExportPreview>(export.PreviewResult);
            Assert.Contains(blocked.BlockingIssues, issue => issue.Code == "export-destination-collision" && issue.Field == publication.CollisionPath);
            Assert.False(Find<Button>("SCR53.C01").IsEffectivelyEnabled);
            if (capture)
                RemoteControlIntegrationTests.CaptureEvidence(window, "live-layout-collision.png");
            var choices = Find<ComboBox>("Sync.ExportReview.CollisionTrack");
            Assert.Equal(2, choices.ItemCount);
            choices.SelectedIndex = 1;
            Find<TextBox>("Sync.ExportReview.NewPath").Text = publication.MissingPath;
            await click("Sync.ExportReview.RecheckPaths");
            await Assert.IsAssignableFrom<Task>(export.ResolveLayoutCollisionCommand.ExecutionTask).WaitAsync(token);
            var reviewed = Assert.IsType<DeviceExportPreview>(export.PreviewResult);
            Assert.Empty(reviewed.BlockingIssues);
            Assert.Equal([publication.PlaylistPath], reviewed.ProposedRemovals);
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(oldPlaylist, token));
            Assert.False(File.Exists(newPlaylist));
            if (capture)
                RemoteControlIntegrationTests.CaptureEvidence(window, "live-layout-corrected.png");
            await click("SCR53.C01");
            await Assert.IsAssignableFrom<Task>(export.PublishCommand.ExecutionTask).WaitAsync(token);
            var proposal = Assert.IsType<OwnedRemovalProposal>(export.RemovalProposal);
            Assert.Equal([publication.PlaylistPath], proposal.Paths);
            Assert.Equal(publication.PlaylistPath, Find<TextBlock>("Sync.ExportReview.RemovalPaths").Text);
            Assert.False(Find<Button>("SCR54.C01").IsEffectivelyEnabled);
            Assert.Equal("musicolet", export.Layouts?.ActiveProfile?.ProfileId);
            if (capture)
                RemoteControlIntegrationTests.CaptureEvidence(window, "live-layout-removal-confirmation.png");
        }
    }

    /// <summary>Identifies the same receiver checkpoint before and after the approved retry.</summary>
    private sealed record TransferRecoveryReceipt(Guid TransferId, long InterruptedRevision, long AcceptedRevision, string FailureCode);
}
