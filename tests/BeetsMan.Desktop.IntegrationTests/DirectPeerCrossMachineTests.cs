using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Testing;
using Grpc.Core;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Runs one isolated native transport peer per machine and drives its actual desktop controls.</summary>
/// <remarks>2026-11-30: Exercise the LAB-OMARCHY to PAYTON-LEGION2 workflow for TEST-PEERSYNC-001 using action-only RemoteControl.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
[Trait("Category", "NativeDesktop")]
[Trait("Category", "CrossMachine")]
public sealed class DirectPeerCrossMachineTests
{
    [Fact]
    public async Task DirectSyncExchangesRecordsAndAudioAcrossTwoMachines()
    {
        var track = Guid.Parse(Environment.GetEnvironmentVariable("BEETSMAN_TEST_CROSS_TRACK") ??
            throw new InvalidOperationException("Specify the shared fixture track on both native machines."));
        var expected = Environment.GetEnvironmentVariable("BEETSMAN_TEST_CROSS_PEER") ??
            throw new InvalidOperationException("Specify the other native machine's display name.");
        var barrier = Environment.GetEnvironmentVariable("BEETSMAN_TEST_CROSS_BARRIER") ??
            throw new InvalidOperationException("Specify a fresh shared fixture directory on both native machines.");
        Assert.True(Path.IsPathFullyQualified(barrier) && Directory.Exists(barrier));
        Assert.False(string.Equals(Environment.MachineName, expected, StringComparison.OrdinalIgnoreCase));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(4));
        var token = deadline.Token;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            using var fixture = new DirectPeerDesktopStartupTests();
            await fixture.ExerciseCrossMachineAsync(track, expected, barrier, source: OperatingSystem.IsLinux(), token);
            return true;
        }, TestContext.Current.CancellationToken);
    }
}

public sealed partial class DirectPeerDesktopStartupTests
{
    /// <summary>Mounts the real standalone desktop composition against one isolated LiteDB library.</summary>
    /// <remarks>2026-11-30: Keep user data outside the cross-machine fixture for TEST-PEERSYNC-001.</remarks>
    internal async Task ExerciseCrossMachineAsync(Guid track, string expectedPeer, string barrier, bool source, CancellationToken token)
    {
        var seed = RatedTrack(track, source ? 1 : 2);
        if (!source)
            seed = seed with { Entity = Assert.IsType<BeetsMan.Host.Contracts.V1.ReplicaTrack>(seed.Entity) with { Title = "Private same ID" } };
        var settings = await PrepareBaselineStoreAsync(directory, library, [seed], token);
        var music = Path.Combine(Directory.CreateDirectory(Path.Combine(settings.MusicRoot, "test")).FullName, "clip.flac");
        byte[] privateContent = [9, 13, 25];
        await File.WriteAllBytesAsync(music, source ? DirectPeerAudioStageAssertions.Expected : privateContent, token);
        var incoming = directory.CreateSubdirectory("Approved");
        using var vault = new FixtureKeyVault(useWindowsKeyForTls: true);
        await using var startup = CreateDesktop(vault, presentationScheduler: new AvaloniaUiScheduler());
        var ready = Success(await startup.StartAsync(token));
        var workspace = Assert.IsAssignableFrom<IRequestDispatcher>(ready.Workspace);
        var presentation = Assert.IsType<DesktopPresentation>(ready.Presentation);
        var root = source ? null : Success(await workspace.SendAsync(new ApproveDirectPeerReceivingRoot(incoming.FullName), Command(), token));
        var view = DesktopApp.CreateWorkspace(presentation, ready.PluginPackages, ready.Bootstrap.Effective, hostName: null);
        var window = new Window { Content = view, Width = 1080, Height = 800 };
        await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, _) =>
        {
            var remote = new DirectCrossActions(client, headers, window, token);
            var model = presentation.DirectPeerSync;
            await remote.ClickAsync("Workspace.Sync");
            await remote.ClickAsync("DirectSync.Discover");
            ReportCross($"Enabled discovery on {Environment.MachineName}; awaiting {expectedPeer}.");
            var peer = await WaitForAsync(() => model.State?.Discovery.Candidates.FirstOrDefault(item =>
                string.Equals(item.DisplayName, expectedPeer, StringComparison.OrdinalIgnoreCase)), token);
            ReportCross($"Discovered {peer.DisplayName} from {Environment.MachineName}");
            var review = await CrossReviewAsync(remote, model, peer, source, token);
            await remote.SetAsync("DirectSync.PeerCode", "Text", review.Fingerprint);
            await remote.ClickAsync("DirectSync.Approve");
            ReportCross("Submitted local approval; awaiting the agreement.");
            await remote.ClickAsync("DirectSync.OpenAgreement");
            if (!source)
            {
                await remote.ClickAsync("DirectSync.SeparateCatalog");
                await remote.SetAsync("DirectSync.ReceivingFolder", "SelectedIndex", "0");
            }
            await remote.ClickAsync("DirectSync.Start");
            ReportCross("Started the reviewed baseline; awaiting both checkpoints.");
            var active = await WaitForAsync(() => model.SelectedAgreement is { SyncStage: DirectPeerSyncStage.Incremental, BaselinePeerConfirmed: true } agreement
                ? agreement : null, token);
            var target = new DirectPeerCatalogTarget(active.AgreementId, Assert.IsType<Guid>(active.LocalCatalogId));
            Assert.Equal(source, target.LocalCatalogId == library);
            if (!source)
                Assert.Equal(1, (await ReadScopedRatingAsync(workspace, target, track, token)).Rating);
            ReportCross($"Activated agreement {active.AgreementId:D} fingerprint {review.Fingerprint} on {Environment.MachineName}");
            if (source)
                await CrossSourceAsync(remote, model, workspace, target, track, barrier, token);
            else
                await CrossReceiverAsync(remote, presentation, workspace, target, track, root!, privateContent, music, barrier, token);
        }, token, ["Text", "SelectedIndex", "IsChecked"], maxSnapshotBytes: 16 * 1024 * 1024);
    }

    private static async Task<DirectPeerProposalReview> CrossReviewAsync(DirectCrossActions remote, DirectPeerSyncViewModel model,
        DirectPeerCandidate peer, bool source, CancellationToken token)
    {
        if (source)
        {
            await remote.ClickAsync($"DirectSync.Candidate.{peer.Id:N}");
            await remote.SetAsync("DirectSync.Records.Favorites", "IsChecked", "True");
            await remote.SetAsync("DirectSync.Audio.Send", "IsChecked", "True");
            await remote.ClickAsync("DirectSync.Propose");
            ReportCross("Submitted the selected peer proposal; awaiting the review fingerprint.");
        }
        else
        {
            var incoming = await WaitForAsync(() => model.State?.Proposals.FirstOrDefault(item => item.RemotelyApproved && !item.LocallyApproved), token);
            Assert.Empty(model.State!.Agreements);
            await remote.ClickAsync($"DirectSync.Review.{incoming.ProposalId:N}");
            ReportCross("Opened the remotely approved proposal for local review.");
        }
        var review = await WaitForAsync(() => model.ReviewedProposal, token);
        Assert.Equal(DirectPeerDirections.InitiatorToResponder, review.Terms.AudioDirections);
        Assert.True(review.Terms.RecordKinds.HasFlag(DirectPeerRecordKinds.Favorite));
        return review;
    }

    private async Task CrossSourceAsync(DirectCrossActions remote, DirectPeerSyncViewModel model, IRequestDispatcher workspace,
        DirectPeerCatalogTarget target, Guid track, string barrier, CancellationToken token)
    {
        var rating = await WaitForAsync(async () => await ReadScopedRatingAsync(workspace, target, track, token) is { Rating: 4 } received ? received : null, token);
        Success(await workspace.SendAsync(new SetTrackRating(track, rating.TrackRevision, 5), ScopedRatingCommand(target), token));
        ReportCross("Received rating 4 and published rating 5; awaiting the audio acknowledgement.");
        await ReviewCrossMachineConflictAsync(remote, workspace, target, track, barrier, source: true, token);
        await WaitForAsync(async () => Success(await workspace.QueryAsync(new GetFavorite(track), Request() with { DirectCatalog = target }, token)) is
            { IsFavorite: true } received ? received : null, token);
        await remote.ClickAsync("DirectSync.ReviewRevoke");
        await remote.ClickAsync("DirectSync.ConfirmRevoke");
        await WaitForAsync(() => model.SelectedAgreement is { IsRevoked: true } revoked ? revoked : null, token);
        ReportCross("Received the remote batch and audio acknowledgement, then submitted revocation.");
        await Task.Delay(TimeSpan.FromSeconds(8), token);
    }

    /// <summary>Commits an offline edit, then verifies the returned rating, received file, and remote revocation.</summary>
    /// <remarks>2026-11-30: Exercise TEST-PEERSYNC-001 offline replay without restarting the Omarchy listener.</remarks>
    /// <remarks>2026-12-03: Verify TEST-PEERSYNC-001 reconnect through the visible discovery action and shared-library status.</remarks>
    private async Task CrossReceiverAsync(DirectCrossActions remote, DesktopPresentation presentation, IRequestDispatcher workspace,
        DirectPeerCatalogTarget target, Guid track, DirectPeerReceivingRoot root, byte[] privateContent, string privatePath, string barrier, CancellationToken token)
    {
        var context = Request() with { DirectCatalog = target };
        await remote.ClickAsync("DirectSync.BackToOverview");
        await remote.ClickAsync("DirectSync.Discover");
        var disconnected = await remote.WaitForTextAsync("DirectSync.DiscoveryStatus", "Discovery is off on this desktop.");
        Assert.False((await ReadAsync(workspace, token)).Discovery.IsRunning);
        var rating = await ReadScopedRatingAsync(workspace, target, track, token);
        Success(await workspace.SendAsync(new SetLibraryBatchMode(true, 0), ScopedRatingCommand(target), token));
        Assert.NotNull(Success(await workspace.SendAsync(new SetTrackRating(track, rating.TrackRevision, 4), ScopedRatingCommand(target), token)).Stage);
        var review = Success(await workspace.QueryAsync(new GetLibraryBatchReview(), context, token));
        Assert.IsType<LibraryBatchChange.TrackRating>(Assert.Single(review.Entries).Change);
        Success(await workspace.SendAsync(new CommitLibraryBatch(new(review.Version, review.ReviewId!.Value), KeepModeEnabled: false), ScopedRatingCommand(target), token));
        Assert.Equal(4, (await ReadScopedRatingAsync(workspace, target, track, token)).Rating);
        Assert.False((await ReadAsync(workspace, token)).Discovery.IsRunning);
        ReportCross("Committed the rating batch with the receiver listener stopped.");
        await remote.ClickAsync("DirectSync.Discover");
        var discovered = await remote.WaitForTextAsync("DirectSync.DiscoveryStatus", "Select a desktop to review what you want to share.");
        await remote.ClickAsync($"DirectSync.Agreement.{target.AgreementId:N}");
        var ready = await remote.WaitForTextAsync("DirectSync.AgreementStatus", "Library ready · changes sync in the background");
        DirectPeerConflictAssertions.VerifyCrossMachineReconnect(disconnected, discovered, ready);
        ReportCross($"Discovery controls showed '{disconnected}', '{discovered}', and '{ready}'.");
        await WaitForAsync(async () => await ReadScopedRatingAsync(workspace, target, track, token) is { Rating: 5 } received ? received : null, token);
        Assert.Equal(2, Success(await workspace.QueryAsync(new GetTrackRating(track), Request(), token)).Rating);
        await remote.ClickAsync("DirectSync.OpenCatalog");
        await WaitForAsync(() => presentation.Library.Page is { Rows.Length: 1 } page && page.Rows[0].Availability == TrackAvailability.Unavailable ? page : null, token);
        await remote.SetAsync("Library.Details", "SelectedIndex", "0");
        await remote.ClickAsync("Library.RequestAudio");
        await remote.ClickAsync("DirectSync.RequestAudio");
        ReportCross("Requested the selected missing audio into the approved folder.");
        var model = presentation.DirectPeerSync;
        var transfer = await WaitForAsync(() => model.State?.Transfers.SingleOrDefault(item => item.TrackId == track && item.Status == DirectPeerAudioStatus.Available), token);
        Assert.Equal(DirectPeerAudioStageAssertions.Expected, await File.ReadAllBytesAsync(Path.Combine(root.AbsolutePath, "test", "clip.flac"), token));
        Assert.Equal(privateContent, await File.ReadAllBytesAsync(privatePath, token));
        Assert.Equal(Digest(DirectPeerAudioStageAssertions.Expected), transfer.ContentDigest);
        await ReviewCrossMachineConflictAsync(remote, workspace, target, track, barrier, source: false, token);
        Assert.Equal(2, Success(await workspace.QueryAsync(new GetTrackRating(track), Request(), token)).Rating);
        Success(await workspace.SendAsync(new SetFavorite(track, true, 0), ScopedRatingCommand(target), token));
        await WaitForAsync(() => model.SelectedAgreement is { IsRevoked: true } closed ? closed : null, token);
        Assert.Equal(3, (await ReadScopedRatingAsync(workspace, target, track, token)).Rating);
        Assert.IsType<Outcome<TrackRatingState>.Invalid>(await workspace.SendAsync(new SetTrackRating(track, 1, 1), ScopedRatingCommand(target), token));
        ReportCross($"Verified audio {transfer.ContentDigest}, retained the private file, and refused a write after remote revocation.");
        await Task.Delay(TimeSpan.FromSeconds(4), token);
    }

    /// <summary>Writes test milestones to the test output and an optional operator-supplied receipt.</summary>
    /// <remarks>2026-11-30: Locate the active cross-host step of TEST-PEERSYNC-001 even if native teardown delays the TRX.</remarks>
    private static void ReportCross(string message)
    {
        TestContext.Current.TestOutputHelper?.WriteLine(message);
        if (Environment.GetEnvironmentVariable("BEETSMAN_TEST_CROSS_PROGRESS") is { Length: > 0 } path)
            File.AppendAllText(path, $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
    }

    private sealed class DirectCrossActions(RemoteControl.RemoteControlClient client, Metadata headers, Window window, CancellationToken token)
    {
        internal async Task ClickAsync(string id)
        {
            var node = await FindAsync(id);
            var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, Deadline(), token);
            Assert.True(result.Succeeded, $"{id}: {result.Message}");
        }

        internal async Task SetAsync(string id, string property, string value)
        {
            var node = await FindAsync(id);
            var result = await client.SetPropertyAsync(new SetPropertyRequest { NodeId = node.Id, PropertyName = property, Value = value }, headers, Deadline(), token);
            Assert.True(result.Succeeded, $"{id}: {result.Message}");
        }

        /// <summary>Waits for the expected text on a visible Avalonia control.</summary>
        /// <remarks>2026-12-03: Observe TEST-PEERSYNC-001 disconnect and reconnect from the rendered window.</remarks>
        internal Task<string> WaitForTextAsync(string id, string expected) => WaitForAsync(async () =>
            await Dispatcher.UIThread.InvokeAsync(() => window.GetVisualDescendants().OfType<TextBlock>()
                .SingleOrDefault(text => text.IsEffectivelyVisible &&
                    string.Equals(AutomationProperties.GetAutomationId(text), id, StringComparison.Ordinal) &&
                    string.Equals(text.Text, expected, StringComparison.Ordinal))?.Text), token);

        private async Task<TreeNode> FindAsync(string id) => await WaitForAsync(async () =>
        {
            var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, Deadline(), token);
            return snapshot.Nodes.SingleOrDefault(node => node.IsVisible && node.IsEnabled && string.Equals(node.AutomationId, id, StringComparison.Ordinal));
        }, token);

        private static DateTime Deadline() => DateTime.UtcNow.AddSeconds(6);
    }
}
