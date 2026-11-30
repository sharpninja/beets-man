using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Persistence;
using BeetsMan.Testing;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerDesktopStartupTests
{
    /// <summary>Rates a track from the receiving desktop through ordinary CQRS, including local batch review and restart.</summary>
    /// <remarks>2026-11-30: Bind TEST-PEERSYNC-001 to reverse authoring with colliding private and shared track IDs.</remarks>
    [Fact]
    public async Task SelectedSharedRating_ReceivesPrivateBatchesAndPublishesApprovedEdits()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(70));
        var token = deadline.Token;
        var track = Guid.NewGuid();
        var ownCatalog = Guid.NewGuid();
        var targetProfile = directory.CreateSubdirectory("shared-rating-target");
        await PrepareBaselineStoreAsync(directory, library, [RatedTrack(track, 1)], token);
        var receiverSettings = await PrepareBaselineStoreAsync(targetProfile, ownCatalog, [RatedTrack(track, 5)], token);
        using var sourceVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        using var receiverVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        await using var source = CreateDesktop(sourceVault);
        await using var receiver = CreateDesktop(receiverVault, targetProfile, ownCatalog);
        var left = await OpenAsync(source, token);
        var right = await OpenAsync(receiver, token);
        var (agreement, _) = await StartAuthoringPairAsync(left, right, token);
        var local = await ReadAsync(right, token);
        var binding = Assert.IsType<Guid>(local.Agreements.Single(item => item.AgreementId == agreement).LocalCatalogId);
        var receiverId = Assert.IsType<DirectPeerIdentity>(local.LocalIdentity).InstanceId;
        var sourceTarget = new DirectPeerCatalogTarget(agreement, library);
        var receivingTarget = new DirectPeerCatalogTarget(agreement, binding);

        var initial = await ReadScopedRatingAsync(right, receivingTarget, track, token);
        var initialPrivate = Success(await right.QueryAsync(new GetTrackRating(track), Request(), token));
        var edit = new SetTrackRating(track, initial.TrackRevision, 3);
        var root = ScopedRatingCommand(receivingTarget);
        var offline = Success(await right.SendAsync(new SetPeerDiscoveryEnabled(false, local.Discovery.PreferenceRevision), Command(), token));
        var committed = Success(await right.SendAsync(edit, root, token));
        Assert.Equal(initial, await ReadScopedRatingAsync(left, sourceTarget, track, token));
        Success(await right.SendAsync(new SetPeerDiscoveryEnabled(true, offline.PreferenceRevision), Command(), token));
        await WhenCheckpointAsync(left, agreement, receiverId, cursor => cursor.ReceivedThrough == 1, token);
        var remote = await ReadScopedRatingAsync(left, sourceTarget, track, token);
        var stale = Assert.IsType<Outcome<TrackRatingState>.Conflict>(await right.SendAsync(edit with { Rating = 4 }, ScopedRatingCommand(receivingTarget), token));
        var wrongBinding = Assert.IsType<Outcome<TrackRatingState>.Invalid>(await right.SendAsync(edit,
            ScopedRatingCommand(receivingTarget with { LocalCatalogId = ownCatalog }), token));

        var (staged, stillRemote, restored) = await StageAndRevertSharedRatingAsync(left, right, sourceTarget, receivingTarget, committed, token);
        await ApproveSharedRatingAsync(right, receivingTarget, committed, token);
        await WhenCheckpointAsync(left, agreement, receiverId, cursor => cursor.ReceivedThrough == 2, token);
        var approved = await ReadScopedRatingAsync(left, sourceTarget, track, token);
        await receiver.DisposeAsync();
        var isolated = await VerifySharedBatchKeyAsync(receiverSettings.DatabasePath, agreement, token);

        await using var restarted = CreateDesktop(receiverVault, targetProfile, ownCatalog);
        var reopened = await OpenAsync(restarted, token);
        var replay = Success(await reopened.SendAsync(edit, root, token));
        var changedReplay = Assert.IsType<Outcome<TrackRatingState>.Conflict>(await reopened.SendAsync(edit with { Rating = 5 }, root, token));
        var finalPrivate = Success(await reopened.QueryAsync(new GetTrackRating(track), Request(), token));
        var live = (await ReadAsync(reopened, token)).Agreements.Single(item => item.AgreementId == agreement);
        Success(await reopened.SendAsync(new RevokeDirectPeerAgreement(agreement, live.Revision), Command(), token));
        var denied = Assert.IsType<Outcome<TrackRatingState>.Invalid>(await reopened.SendAsync(new SetTrackRating(track, approved.TrackRevision, 4),
            ScopedRatingCommand(receivingTarget), token));
        Assert.Equal(approved, await ReadScopedRatingAsync(reopened, receivingTarget, track, token));

        DirectPeerSharedRatingAssertions.Verify(new(initial.Rating, initialPrivate.Rating, remote.Rating, staged.Rating,
            stillRemote.Rating, restored.Rating, approved.Rating, finalPrivate.Rating, initial.TrackRevision, committed.TrackRevision,
            committed == replay, isolated, stale.Code, Assert.Single(wrongBinding.Issues).Code, changedReplay.Code, Assert.Single(denied.Issues).Code));
    }

    /// <summary>Checks the same raw ID in both storage namespaces after the shared batch has committed.</summary>
    /// <remarks>2026-11-30: Verify TR-PEERSYNC-ARCH-001#ac-scoped-effects when agreement and library identifiers collide.</remarks>
    private async Task<bool> VerifySharedBatchKeyAsync(string database, Guid agreement, CancellationToken token)
    {
        using var store = LiteDbDesktopPlaylistStore.Open(database, allowCreate: false);
        var scope = new LibraryBatchScope(agreement, origin);
        return Success(await ((IWriteUnitOfWork<ILibraryBatchRepository>)store).ExecuteAsync(repository =>
            new Outcome<bool>.Success(repository.Read(scope).Revision == 0 && repository.Read(scope with { IsDirectPeer = true }).Revision > 0), token));
    }

    /// <summary>Verifies a receiving desktop can review and revert its selected catalog stage without publishing it.</summary>
    private async Task<(TrackRatingState Staged, TrackRatingState Remote, TrackRatingState Restored)> StageAndRevertSharedRatingAsync(
        IRequestDispatcher left, IRequestDispatcher right, DirectPeerCatalogTarget source, DirectPeerCatalogTarget receiver,
        TrackRatingState initial, CancellationToken token)
    {
        Success(await right.SendAsync(new SetLibraryBatchMode(true, 0), ScopedRatingCommand(receiver), token));
        var edit = new SetTrackRating(initial.TrackId, initial.TrackRevision, 4);
        Assert.NotNull(Success(await right.SendAsync(edit, ScopedRatingCommand(receiver), token)).Stage);
        var staged = await ReadScopedRatingAsync(right, receiver, initial.TrackId, token);
        var remote = await ReadScopedRatingAsync(left, source, initial.TrackId, token);
        var review = Success(await right.QueryAsync(new GetLibraryBatchReview(), Request() with { DirectCatalog = receiver }, token));
        Assert.IsType<LibraryBatchChange.TrackRating>(Assert.Single(review.Entries).Change);
        Assert.False(Success(await right.QueryAsync(new GetLibraryBatchMode(), Request(), token)).IsEnabled);
        Success(await right.SendAsync(new RevertLibraryBatch(review.Version), ScopedRatingCommand(receiver), token));
        return (staged, remote, await ReadScopedRatingAsync(right, receiver, initial.TrackId, token));
    }

    /// <summary>Approves a latest shared revision through the existing batch review command.</summary>
    private async Task ApproveSharedRatingAsync(IRequestDispatcher right, DirectPeerCatalogTarget receiver, TrackRatingState initial, CancellationToken token)
    {
        Success(await right.SendAsync(new SetTrackRating(initial.TrackId, initial.TrackRevision, 2), ScopedRatingCommand(receiver), token));
        var review = Success(await right.QueryAsync(new GetLibraryBatchReview(), Request() with { DirectCatalog = receiver }, token));
        var approval = new CommitLibraryBatch(new(review.Version, review.ReviewId!.Value), KeepModeEnabled: false);
        Assert.Equal(receiver.AgreementId, Success(await right.SendAsync(approval, ScopedRatingCommand(receiver), token)).LibraryId);
    }

    /// <summary>Reads a rating by the normal query contract with an explicit direct catalog selection.</summary>
    private async Task<TrackRatingState> ReadScopedRatingAsync(IRequestDispatcher desktop, DirectPeerCatalogTarget catalog, Guid track, CancellationToken token) =>
        Success(await desktop.QueryAsync(new GetTrackRating(track), Request() with { DirectCatalog = catalog }, token));

    /// <summary>Creates an ordinary command context targeted to one activated shared catalog.</summary>
    private CommandContext ScopedRatingCommand(DirectPeerCatalogTarget catalog) => new(Request() with { DirectCatalog = catalog }, Guid.NewGuid());
}
