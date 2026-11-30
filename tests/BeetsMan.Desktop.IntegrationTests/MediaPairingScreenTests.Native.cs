using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaSync;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class MediaPairingScreenTests
{
    /// <summary>Proves that native receiver consent is separate from the desktop offer and loads the resulting layout.</summary>
    /// <remarks>2026-11-27: Verify the connected STB10 pairing, cancellation, invitation and Musicolet choice for TEST-FILESYNC-001.</remarks>
    /// <remarks>2026-11-27: Let Avalonia project the completed SCR50 selection before checking layout availability for FR-FILESYNC-001#ac-layouts.</remarks>
    private static async Task VerifyNativeConsentAsync(string config, CancellationToken token)
    {
        var origin = Guid.NewGuid();
        var peer = Guid.NewGuid();
        var consent = new NativeAndroidConsent(config);
        await using var host = await NativeAndroidScreenHost.StartAsync(config, origin, peer, token, consent: consent);
        var initial = new ShellState(Guid.NewGuid(), 0, new(Workspace.Library), PresentationMode.Normal, PresentationMode.Normal, Guid.NewGuid(), []);
        var queries = new DeviceExportQueryHandlers(host.Adapter);
        var routes = new ShellHandlers(initial, null).Register(new RequestDispatcher.Builder())
            .RegisterQuery<GetDeviceLayouts, DeviceLayoutsSnapshot>(queries)
            .RegisterQuery<GetDeviceExportPlan, DeviceExportPlan>(queries);
        var bus = new MediaMirrorHandlers(host.Adapter).Register(routes).Build();
        var services = new PresentationServices(bus, new AvaloniaUiScheduler(), origin);
        var playback = new PlaybackPresentation(initial.PlaybackSessionId);
        using var shell = new ShellViewModel(services, initial.WindowId, initial);
        using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
        using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
        using var list = new SyncListViewModel(services, Guid.NewGuid(), new(Guid.Empty, "", 0));
        using var export = new DeviceExportViewModel(services, Guid.NewGuid(), list);
        using var media = new MediaSyncViewModel(services, Guid.NewGuid(), shell, export);
        var panel = BindProduction(shell, library, draft, media, list, export);
        var window = new Window { Width = 1120, Height = 690, Content = panel.Root };
        await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, _) =>
        {
            await ClickAsync("Workspace.Sync");
            await panel.Settle();
            Assert.DoesNotContain(media.State!.Shares, share => share.PeerId == peer);
            await OpenReviewAsync();
            RemoteControlIntegrationTests.CaptureEvidence(window, "live-consent-review.png");
            await ClickAsync("SCR51.C02");
            await panel.Settle();
            Assert.False(Find<Control>("Pairing.Dialog").IsEffectivelyVisible);
            Assert.Null(media.PairingReceipt);
            await consent.VerifyUnconfiguredAsync(token);
            RemoteControlIntegrationTests.CaptureEvidence(window, "live-consent-cancelled.png");

            await OpenReviewAsync();
            await ClickAsync("SCR51.C01");
            await panel.Settle();
            Assert.Null(media.Failure);
            Assert.False(Find<Control>("Pairing.Dialog").IsEffectivelyVisible);
            Assert.Equal(peer, media.PairingReceipt?.PeerId);
            var share = Assert.Single(media.State!.Shares, item => item.PeerId == peer);
            Assert.Equal(MediaSharePhase.AwaitingAcceptance, share.Progress?.Phase);
            Assert.Equal("Share invitation pending", Find<TextBlock>("Sync.Overview.ShareStatus").Text);
            RemoteControlIntegrationTests.CaptureEvidence(window, "live-consent-pending.png");
            await consent.VerifyPendingAsync(token);
            var pending = new { consent.Folder, consent.ReceiverRoot, PeerId = peer, share.ShareId, PendingRevision = media.State.Revision };
            await WriteReceiptAsync("ui-consent-pending.json", pending);

            using var approval = CancellationTokenSource.CreateLinkedTokenSource(token);
            approval.CancelAfter(TimeSpan.FromMinutes(4));
            await consent.WaitForReceiverApprovalAsync(approval.Token);
            await media.RefreshDirectoryAsync(token);
            var accepted = Assert.Single(media.State!.Shares, item => item.PeerId == peer);
            Assert.Equal(share.ShareId, accepted.ShareId);
            Assert.Equal(MediaSharePhase.Ready, accepted.Progress?.Phase);
            Assert.True(media.State.Revision > pending.PendingRevision);
            Assert.Equal("Ready", Find<TextBlock>("Sync.Overview.ShareStatus").Text);
            RemoteControlIntegrationTests.CaptureEvidence(window, "live-consent-ready.png");

            await ClickAsync("Sync.AndroidDevices");
            await ClickAsync($"Sync.Android.Device.{peer:N}");
            await Assert.IsAssignableFrom<Task>(media.SelectDirectoryAndroidCommand.ExecutionTask).WaitAsync(token);
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
            Assert.Null(media.Failure);
            Assert.Equal(peer, export.Layouts?.DeviceId);
            var assigned = Assert.IsType<DeviceLayoutAssignment>(export.Layouts?.ActiveProfile);
            Assert.Equal("musicolet", assigned.ProfileId);
            Assert.Contains("Musicolet", Find<TextBlock>("Sync.Android.AssignedProfile").Text, StringComparison.Ordinal);
            var layoutButton = Find<Button>("SCR50.C01", visible: true);
            Assert.True(layoutButton.IsEffectivelyEnabled, "Selecting the approved Android peer must enable its layout chooser.");
            await ClickAsync("SCR50.C01");
            await Assert.IsAssignableFrom<Task>(export.OpenLayoutEditorCommand.ExecutionTask).WaitAsync(token);
            Assert.Equal(assigned.ProfileId, Assert.IsType<DeviceProfile>(Find<ComboBox>("Sync.LayoutReview.Profile").SelectedItem).ProfileId);
            Assert.Equal("m3u8", Find<TextBlock>("Sync.LayoutReview.Format").Text, ignoreCase: true);
            RemoteControlIntegrationTests.CaptureEvidence(window, "live-consent-layout.png");
            await WriteReceiptAsync("ui-consent-result.json", new { Pending = pending, ReadyRevision = media.State.Revision, Assigned = assigned });

            async Task OpenReviewAsync()
            {
                await ClickAsync("SCR48.C01");
                await panel.Settle();
                await ClickAsync("Pairing.Android");
                var field = Find<TextBox>("Pairing.DeviceId");
                Assert.False(Find<Button>("SCR51.C01").IsEffectivelyEnabled);
                field.Text = consent.DeviceId;
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                await panel.Settle();
                var review = Assert.IsType<MediaPairingCandidate>(media.PairingCandidate);
                Assert.Equal(peer, review.PeerId);
                Assert.Equal("musicolet", review.Share.ProfileId);
                Assert.Equal(consent.ReceiverRoot, Find<TextBlock>("Pairing.Destination").Text);
                await consent.VerifyUnconfiguredAsync(token);
            }

            async Task ClickAsync(string id)
            {
                var deadline = DateTime.UtcNow.AddSeconds(6);
                var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                var control = Assert.Single(snapshot.Nodes, node => node.AutomationId == id && node.IsVisible && node.IsEnabled);
                var action = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = control.Id }, headers, deadline, token);
                Assert.True(action.Succeeded, action.Message);
            }

            T Find<T>(string id, bool visible = false) where T : Control => Assert.Single(panel.Root.GetVisualDescendants().OfType<T>(),
                item => AutomationProperties.GetAutomationId(item) == id && (!visible || item.IsEffectivelyVisible));

            Task WriteReceiptAsync(string name, object content) => File.WriteAllTextAsync(Path.Combine(consent.Root, name),
                JsonSerializer.Serialize(content), token);
        }, token);
    }
}
