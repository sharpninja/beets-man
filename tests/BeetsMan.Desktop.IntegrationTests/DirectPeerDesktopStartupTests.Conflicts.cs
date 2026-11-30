using System.Collections.Immutable;
using System.Text.Json;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Persistence;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Testing;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerDesktopStartupTests
{
    /// <summary>Uses the live catalog and conflict commands against diverging standalone records over TLS.</summary>
    /// <remarks>2026-11-29: Verify TEST-PEERSYNC-001 conflict and catalog CQRS, receipt replay, and removal.</remarks>
    [Fact]
    public async Task StandaloneConflict_ReviewedResolutionConvergesIntoLiveCatalog()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(65));
        var token = deadline.Token;
        var track = Guid.NewGuid();
        var ownLibrary = Guid.NewGuid();
        var destination = Guid.NewGuid();
        var targetProfile = directory.CreateSubdirectory("conflict-target");
        await PrepareBaselineStoreAsync(directory, library, [RatedTrack(track, 1)], token);
        var targetSettings = await PrepareBaselineStoreAsync(targetProfile, ownLibrary, [RatedTrack(track, 1)], token);
        using var sourceVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        using var targetVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        await using var source = CreateDesktop(sourceVault);
        await using var target = CreateDesktop(targetVault, targetProfile, ownLibrary);
        var left = await OpenAsync(source, token);
        var right = await OpenAsync(target, token);
        Success(await left.SendAsync(new SetPeerDiscoveryEnabled(true, 0), Command(), token));
        Success(await right.SendAsync(new SetPeerDiscoveryEnabled(true, 0), Command(), token));
        var local = Assert.IsType<DirectPeerIdentity>((await ReadAsync(left, token)).LocalIdentity);
        var remote = Assert.IsType<DirectPeerIdentity>((await ReadAsync(right, token)).LocalIdentity);
        var terms = new DirectPeerTerms(library, local.InstanceId, DirectPeerRecordKinds.Catalog,
            DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator, DirectPeerDirections.None);
        var offer = await ProposeAsync(left, terms, token);
        var id = offer.Receipt.ProposalId;
        Success(await left.SendAsync(Decision(offer.Receipt), Command(), token));
        var reviewed = await WaitProposalAsync(right, id, item => item.RemotelyApproved, token);
        Success(await right.SendAsync(Decision(reviewed), Command(), token));
        var leftConsent = await WaitAgreementAsync(left, id, revoked: false, token);
        var rightConsent = await WaitAgreementAsync(right, id, revoked: false, token);
        Success(await left.SendAsync(new StartDirectPeerSync(id, leftConsent.Revision, library, DirectPeerCatalogChoice.UseSourceCatalog, null), Command(), token));
        Success(await right.SendAsync(new StartDirectPeerSync(id, rightConsent.Revision, destination, DirectPeerCatalogChoice.CreateSeparateCatalog, null), Command(), token));
        await WaitForAsync(async () => (await ReadAsync(left, token)).Agreements.FirstOrDefault(item => item.BaselinePeerConfirmed), token);
        await WaitForAsync(async () => (await ReadAsync(right, token)).Agreements.FirstOrDefault(item => item.BaselinePeerConfirmed), token);

        var sourceRating = Success(await left.QueryAsync(new GetTrackRating(track), Request(), token));
        var common = Success(await left.SendAsync(new SetTrackRating(track, sourceRating.TrackRevision, 2), Command(), token));
        await WhenCheckpointAsync(right, id, local.InstanceId, cursor => cursor.ReceivedThrough == 1, token);
        var before = await SharedRatingAsync(right, id, track, token);
        Success(await right.SendAsync(new SetPeerDiscoveryEnabled(false, 1), Command(), token));
        await target.DisposeAsync();
        Success(await left.SendAsync(new SetTrackRating(track, common.TrackRevision, 3), Command(), token));
        await AuthorOfflineAsync(targetSettings.DatabasePath, remote, targetVault, id, RatedTrack(track, 4), token);

        await using var reopenedTarget = CreateDesktop(targetVault, targetProfile, ownLibrary);
        var remoteAgain = await OpenAsync(reopenedTarget, token);
        Success(await remoteAgain.SendAsync(new SetPeerDiscoveryEnabled(true, 2), Command(), token));
        var leftState = await WaitForAsync(async () => (await ReadAsync(left, token)).Agreements.FirstOrDefault(item => item.OpenConflicts == 1), token);
        var rightState = await WaitForAsync(async () => (await ReadAsync(remoteAgain, token)).Agreements.FirstOrDefault(item => item.OpenConflicts == 1), token);
        var leftConflict = Assert.Single(Success(await left.QueryAsync(new GetDirectPeerConflicts(id, null, 1), Request(), token)).Conflicts);
        var rightConflict = Assert.Single(Success(await remoteAgain.QueryAsync(new GetDirectPeerConflicts(id, null, 1), Request(), token)).Conflicts);
        Assert.Empty(Success(await left.QueryAsync(new GetDirectPeerConflicts(id, leftConflict.Id, 1), Request(), token)).Conflicts);
        var leftStable = await SharedRatingAsync(left, id, track, token);
        var rightStable = await SharedRatingAsync(remoteAgain, id, track, token);
        var heads = leftConflict.Heads.Select(head => head.Id).ToImmutableArray();
        var command = new ResolveDirectPeerConflict(id, leftConflict.Id, leftConflict.Revision, heads, MergedRating(track, 5));
        var stale = await left.SendAsync(command with { ReviewedHeads = [heads[0]] }, Command(), token);
        var root = Command();
        var committed = Success(await left.SendAsync(command, root, token));
        Assert.Null(committed.RemainingConflict);
        await WhenCheckpointAsync(remoteAgain, id, local.InstanceId, cursor => cursor.ReceivedThrough == 3, token);
        var leftFinal = await SharedRatingAsync(left, id, track, token);
        var rightFinal = await SharedRatingAsync(remoteAgain, id, track, token);
        var remaining = Success(await remoteAgain.QueryAsync(new GetDirectPeerConflicts(id, null, 10), Request(), token)).Conflicts.Length;
        await source.DisposeAsync();

        await using var reopenedSource = CreateDesktop(sourceVault);
        var localAgain = await OpenAsync(reopenedSource, token);
        var replay = Success(await localAgain.SendAsync(command, new(Request(), root.OperationId), token));
        var changed = await localAgain.SendAsync(command with { Resolution = MergedRating(track, 4) }, new(Request(), root.OperationId), token);
        Success(await remoteAgain.SendAsync(new SetPeerDiscoveryEnabled(false, 3), Command(), token));
        await reopenedTarget.DisposeAsync();
        await AuthorOfflineAsync(targetSettings.DatabasePath, remote, targetVault, id, new(CatalogEntityKind.Track, CatalogEntityOperation.Delete, track), token);
        await using var deletionTarget = CreateDesktop(targetVault, targetProfile, ownLibrary);
        var deletion = await OpenAsync(deletionTarget, token);
        Success(await deletion.SendAsync(new SetPeerDiscoveryEnabled(true, 4), Command(), token));
        await WhenCheckpointAsync(localAgain, id, remote.InstanceId, cursor => cursor.ReceivedThrough == 2, token);
        var visible = Success(await localAgain.QueryAsync(new GetDirectPeerCatalogPage(id), Request(), token));
        var targetVisible = Success(await deletion.QueryAsync(new GetDirectPeerCatalogPage(id), Request(), token));
        var own = Success(await deletion.QueryAsync(new GetTrackRating(track), Request(), token));
        DirectPeerConflictAssertions.Verify(new(before, leftStable, rightStable, leftConflict.Id, rightConflict.Id, leftState.OpenConflicts,
            rightState.OpenConflicts, rightConflict.Heads.Select(RatingFromHead).Order().ToArray(),
            Assert.IsType<Outcome<DirectPeerResolutionReceipt>.Conflict>(stale).Code, committed == replay,
            Assert.IsType<Outcome<DirectPeerResolutionReceipt>.Conflict>(changed).Code, leftFinal, rightFinal, remaining, own.Rating,
            visible.Concat(targetVisible).Any(row => row.Change.RecordId == track)));
    }

    private async Task<int?> SharedRatingAsync(IRequestDispatcher workspace, Guid agreement, Guid track, CancellationToken token) =>
        Assert.IsType<ReplicaTrack>(Success(await workspace.QueryAsync(new GetDirectPeerCatalogPage(agreement), Request(), token))
            .Single(row => row.Change.RecordId == track).Change.Entity).Rating;

    private static async Task AuthorOfflineAsync(string path, DirectPeerIdentity identity, FixtureKeyVault vault, Guid agreement,
        CatalogFeedChange change, CancellationToken token)
    {
        using var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false);
        var actor = new DirectPeerPublicIdentity(identity.InstanceId, vault.PublicKey);
        Success(await ((IWriteUnitOfWork<IDirectPeerRecordRepository>)store).ExecuteAsync(repository =>
            DirectPeerRecordJournal.AppendInTransaction(repository, agreement, actor, Guid.NewGuid(), change), token));
    }

    private static CatalogFeedChange RatedTrack(Guid track, int rating)
    {
        var change = BaselineTrack(track, "Shared track");
        return change with { Entity = Assert.IsType<ReplicaTrack>(change.Entity) with { Rating = rating } };
    }

    private static DirectPeerResolution MergedRating(Guid track, int rating) =>
        new DirectPeerResolution.Merge(new(false, [.. JsonSerializer.SerializeToUtf8Bytes(RatedTrack(track, rating))]));
}
