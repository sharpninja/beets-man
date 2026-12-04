using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Testing;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerDesktopStartupTests
{
    /// <summary>Creates concurrent edits while the receiver is offline and resolves them with the Direct Sync controls.</summary>
    /// <remarks>2026-12-03: Verify TEST-PEERSYNC-001 across two physical peers, using shared markers only for test ordering.</remarks>
    private async Task ReviewCrossMachineConflictAsync(DirectCrossActions remote, IRequestDispatcher workspace,
        DirectPeerCatalogTarget target, Guid track, string barrier, bool source, CancellationToken token)
    {
        await CreateCrossMachineConflictAsync(workspace, target, track, barrier, source, token);
        var agreement = target.AgreementId;
        var conflict = await WaitForAsync(async () => Success(await workspace.QueryAsync(
            new GetDirectPeerConflicts(agreement, null, 2), Request(), token)).Conflicts.SingleOrDefault(), token);
        Assert.Equal(track, conflict.RecordId);
        DirectPeerConflictAssertions.VerifyCrossMachineConflict(await SharedRatingAsync(workspace, agreement, track, token),
            conflict.Id, conflict.Heads.Select(RatingFromHead).Order().ToArray());

        await remote.ClickAsync("DirectSync.LoadConflicts");
        await remote.ClickAsync($"DirectSync.Conflict.{conflict.Id}");
        var receiverReviewed = $"receiver-reviewed-{conflict.Id}";
        ReportCross($"Opened conflict {conflict.Id} with ratings 3 and 4 and retained common rating 5.");
        if (source)
        {
            await WaitForCrossMarkerAsync(barrier, receiverReviewed, token);
            var kept = conflict.Heads.Single(head => RatingFromHead(head) == 3);
            await remote.ClickAsync($"DirectSync.Keep.{kept.Id.OperationId:N}");
            await remote.ClickAsync("DirectSync.ResolveConflict");
        }
        else
        {
            Directory.CreateDirectory(Path.Combine(barrier, receiverReviewed));
        }

        var settled = await WaitForAsync(async () => (await ReadAsync(workspace, token)).Agreements.SingleOrDefault(
            item => item.AgreementId == agreement && item.OpenConflicts == 0), token);
        var rating = await ReadScopedRatingAsync(workspace, target, track, token);
        DirectPeerConflictAssertions.VerifyCrossMachineResolution(rating.Rating, settled.OpenConflicts);
        ReportCross($"Conflict {conflict.Id} closed with reviewed rating {rating.Rating}.");
    }

    /// <summary>Orders the two local writes while the receiver transport stays stopped.</summary>
    /// <remarks>2026-12-03: Make concurrent edits deterministic for TEST-PEERSYNC-001 without altering the peer protocol.</remarks>
    private async Task CreateCrossMachineConflictAsync(IRequestDispatcher workspace, DirectPeerCatalogTarget target,
        Guid track, string barrier, bool source, CancellationToken token)
    {
        var discovery = (await ReadAsync(workspace, token)).Discovery;
        Assert.True(discovery.IsRunning);
        if (source)
            await WaitForCrossMarkerAsync(barrier, "receiver-edited-offline", token);
        else
            discovery = Success(await workspace.SendAsync(new SetPeerDiscoveryEnabled(false, discovery.PreferenceRevision), Command(), token));
        Assert.Equal(source, discovery.IsRunning);

        var common = await ReadScopedRatingAsync(workspace, target, track, token);
        Assert.Equal(5, common.Rating);
        var rating = source ? 3 : 4;
        var saved = Success(await workspace.SendAsync(new SetTrackRating(track, common.TrackRevision, rating), ScopedRatingCommand(target), token));
        Assert.Equal(rating, saved.Rating);
        Directory.CreateDirectory(Path.Combine(barrier, source ? "source-edited" : "receiver-edited-offline"));
        if (!source)
        {
            await WaitForCrossMarkerAsync(barrier, "source-edited", token);
            Assert.True(Success(await workspace.SendAsync(new SetPeerDiscoveryEnabled(true, discovery.PreferenceRevision), Command(), token)).IsRunning);
        }
    }

    /// <summary>Waits for the other fixture to publish its completed step on the lab share.</summary>
    /// <remarks>2026-12-03: Keep TEST-PEERSYNC-001 synchronization outside the app's state and network protocol.</remarks>
    private static Task<string> WaitForCrossMarkerAsync(string barrier, string name, CancellationToken token)
    {
        var path = Path.Combine(barrier, name);
        return WaitForAsync(() => Directory.Exists(path) ? path : null, token);
    }
}
