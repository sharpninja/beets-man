using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaSync;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class PcMirrorScreenTests
{
    /// <summary>Runs Pause, Resume, and the selected mirror's Rescan against an actual receiver and reads its final files back.</summary>
    /// <remarks>2026-11-27: Connect SCR48.C02 and SCR49.C01/C02 to native readback for TEST-FILESYNC-001 and FR-FILESYNC-001#ac-mirror.</remarks>
    private static async Task VerifyNativeMirrorAsync(string root, CancellationToken token)
    {
        var origin = Guid.NewGuid();
        await using var native = await NativePcMirrorFixture.StartAsync(root, origin, token);
        var initial = new ShellState(Guid.NewGuid(), 0, new(Workspace.Library), PresentationMode.Normal, PresentationMode.Normal, Guid.NewGuid(), []);
        var commands = new ShellHandlers(initial, null).Register(new RequestDispatcher.Builder());
        var dispatcher = new MediaMirrorHandlers(native.Adapter).Register(commands).Build();
        var services = new PresentationServices(dispatcher, new AvaloniaUiScheduler(), origin);
        var playback = new PlaybackPresentation(initial.PlaybackSessionId);
        using var shell = new ShellViewModel(services, initial.WindowId, initial);
        using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
        using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
        using var list = new SyncListViewModel(services, Guid.NewGuid(), new(Guid.Empty, "", 0));
        using var export = new DeviceExportViewModel(services, Guid.NewGuid(), list);
        using var media = new MediaSyncViewModel(services, Guid.NewGuid(), shell, export);
        var screen = BuildProduction(library, draft, shell, media, list, export);
        var window = new Window { Content = screen.Root, Width = 1100, Height = 720 };
        await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, _) =>
        {
            await ClickAsync("Workspace.Sync");
            await screen.Settle();
            await ClickAsync("Sync.PcMirrors");
            using var ready = CancellationTokenSource.CreateLinkedTokenSource(token);
            ready.CancelAfter(TimeSpan.FromSeconds(35));
            var initialShare = await AwaitCompleteAsync(1, ready.Token);
            var suffix = initialShare.ShareId.ToString("N");
            Assert.False(await native.IsPausedAsync(token));
            Assert.True(native.ReceiverHas(NativePcMirrorFixture.SeedFile));
            Assert.False(native.ReceiverHas(NativePcMirrorFixture.PendingFile));
            AssertCard("Complete", "1 of 1 files");
            RemoteControlIntegrationTests.CaptureEvidence(window, "native-mirror-initial.png");

            await ClickAsync($"SCR49.C01.{suffix}");
            await Assert.IsAssignableFrom<Task>(media.PauseMirrorCommand.ExecutionTask).WaitAsync(token);
            Assert.Null(media.Failure);
            var paused = Share();
            Assert.Equal(initialShare.ShareId, paused.ShareId);
            Assert.True(paused.Revision > initialShare.Revision);
            Assert.True(paused.Paused);
            Assert.True(await native.IsPausedAsync(token));
            await native.IndexPendingFileAsync(token);
            await Task.Delay(600, token);
            await media.RefreshDirectoryAsync(token);
            AssertCard("Paused", "1 of 1 files · Paused");
            Assert.False(native.ReceiverHas(NativePcMirrorFixture.PendingFile));
            RemoteControlIntegrationTests.CaptureEvidence(window, "native-mirror-paused.png");

            await ClickAsync($"SCR49.C02.{suffix}");
            await Assert.IsAssignableFrom<Task>(media.ResumeMirrorCommand.ExecutionTask).WaitAsync(token);
            Assert.Null(media.Failure);
            var resumed = Share();
            Assert.Equal(paused.ShareId, resumed.ShareId);
            Assert.True(resumed.Revision > paused.Revision);
            Assert.False(resumed.Paused);
            Assert.False(await native.IsPausedAsync(token));
            using var delivery = CancellationTokenSource.CreateLinkedTokenSource(token);
            delivery.CancelAfter(TimeSpan.FromSeconds(35));
            var completed = await AwaitCompleteAsync(2, delivery.Token);
            Assert.Equal(resumed.ShareId, completed.ShareId);
            AssertCard("Complete", "2 of 2 files");
            const string fixture = "Fixtures";
            var seedHash = await native.VerifyDigestAsync(NativePcMirrorFixture.SeedFile,
                Path.Combine(AppContext.BaseDirectory, fixture, "tone-44100-mono.m4a"), token);
            var pendingHash = await native.VerifyDigestAsync(NativePcMirrorFixture.PendingFile,
                Path.Combine(AppContext.BaseDirectory, fixture, "tone-44100-stereo.m4a"), token);
            RemoteControlIntegrationTests.CaptureEvidence(window, "native-mirror-resumed.png");

            await ClickAsync("Sync.Overview");
            await ClickAsync($"Sync.Overview.Peer.{native.PeerId:N}");
            Assert.Equal("Up to date", ReadText("Sync.Overview.ShareStatus"));
            var (cursor, _) = await native.ReadReceiverScanAsync(0, token);
            await ClickAsync("SCR48.C02");
            await Assert.IsAssignableFrom<Task>(media.RescanCommand.ExecutionTask).WaitAsync(token);
            Assert.Null(media.Failure);
            using var eventTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            eventTimeout.CancelAfter(TimeSpan.FromSeconds(10));
            long? scan = null;
            while (scan is null)
                (cursor, scan) = await native.ReadReceiverScanAsync(cursor, eventTimeout.Token);
            Assert.Equal(completed.ShareId, Share().ShareId);
            Assert.False(await native.IsPausedAsync(token));
            Assert.Equal("Up to date", ReadText("Sync.Overview.ShareStatus"));
            RemoteControlIntegrationTests.CaptureEvidence(window, "native-mirror-rescanned.png");

            var receipt = new { native.PeerId, completed.ShareId, PauseRevision = paused.Revision, ResumeRevision = resumed.Revision,
                SeedFiles = initialShare.Progress!.FilesReceived, ReceivedFiles = completed.Progress!.FilesReceived,
                SeedSha256 = seedHash, PendingSha256 = pendingHash, ReceiverScanEvent = scan.Value };
            await File.WriteAllTextAsync(Path.Combine(native.Root, "mirror-result.json"), JsonSerializer.Serialize(receipt), token);

            async Task ClickAsync(string id)
            {
                var deadline = DateTime.UtcNow.AddSeconds(6);
                var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                var control = Assert.Single(tree.Nodes, node => node.AutomationId == id && node.IsVisible && node.IsEnabled);
                var action = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = control.Id }, headers, deadline, token);
                Assert.True(action.Succeeded, action.Message);
            }

            MediaShare Share() => Assert.Single(media.State!.Shares, share => share.PeerId == native.PeerId);

            string? ReadText(string id) => Assert.Single(screen.Root.GetVisualDescendants().OfType<TextBlock>(),
                control => control.IsEffectivelyVisible && AutomationProperties.GetAutomationId(control) == id).Text;

            void AssertCard(string phase, string count)
            {
                Assert.Equal(phase, ReadText($"Sync.Mirror.{suffix}.Phase"));
                Assert.Equal(count, ReadText($"Sync.Mirror.{suffix}.Files"));
            }

            async Task<MediaShare> AwaitCompleteAsync(int files, CancellationToken stop)
            {
                while (true)
                {
                    await media.RefreshDirectoryAsync(stop);
                    var share = Share();
                    if (share.Progress is { Phase: MediaSharePhase.Complete, FilesReceived: { } received, TotalFiles: { } total } &&
                        received == files && total == files)
                        return share;
                    await Task.Delay(200, stop);
                }
            }
        }, token);
    }
}
