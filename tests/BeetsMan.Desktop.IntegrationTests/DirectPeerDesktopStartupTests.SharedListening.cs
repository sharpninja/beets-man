using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Testing;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerDesktopStartupTests
{
    /// <summary>Publishes shared favorites and listening history from a receiving catalog with matching private IDs.</summary>
    /// <remarks>2026-11-30: Bind TEST-PEERSYNC-001 to local staging, mixed approval, removal, play identity and restart replay.</remarks>
    [Fact]
    public async Task SelectedSharedListener_PublishesMixedBatchAndIdempotentHistory()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(70));
        var token = deadline.Token;
        var track = Guid.NewGuid();
        var ownCatalog = Guid.NewGuid();
        var profile = directory.CreateSubdirectory("shared-listening-target");
        await PrepareBaselineStoreAsync(directory, library, [RatedTrack(track, 1)], token);
        await PrepareBaselineStoreAsync(profile, ownCatalog, [RatedTrack(track, 5)], token);
        using var sourceVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        using var receiverVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        await using var source = CreateDesktop(sourceVault);
        await using var receiver = CreateDesktop(receiverVault, profile, ownCatalog);
        var left = await OpenAsync(source, token);
        var right = await OpenAsync(receiver, token);
        var play = new RecordPlay(Guid.NewGuid(), track, new DateTimeOffset(2026, 11, 29, 22, 0, 0, TimeSpan.Zero));
        var privatePlay = play with { PlayedAtUtc = play.PlayedAtUtc.AddHours(-1) };
        Success(await right.SendAsync(new SetFavorite(track, true, 0), Command(), token));
        Success(await right.SendAsync(privatePlay, Command(), token));

        var (agreement, _) = await StartAuthoringPairAsync(left, right, token);
        var state = await ReadAsync(right, token);
        var receiverId = Assert.IsType<DirectPeerIdentity>(state.LocalIdentity).InstanceId;
        var destination = Assert.IsType<Guid>(state.Agreements.Single(item => item.AgreementId == agreement).LocalCatalogId);
        var localContext = Request() with { DirectCatalog = new DirectPeerCatalogTarget(agreement, destination) };
        var remoteContext = Request() with { DirectCatalog = new DirectPeerCatalogTarget(agreement, library) };
        var isolation = await ReviewSharedListeningBatchAsync(left, right, localContext, remoteContext, track, token);
        await WhenCheckpointAsync(left, agreement, receiverId, cursor => cursor.ReceivedThrough == 2, token);
        var approved = Success(await left.QueryAsync(new GetFavorite(track), remoteContext, token));
        var mixedRating = Success(await left.QueryAsync(new GetTrackRating(track), remoteContext, token));
        var removalAttempt = new CommandContext(localContext, Guid.NewGuid());
        var remove = new SetFavorite(track, false, approved.Revision);
        var removed = Success(await right.SendAsync(remove, removalAttempt, token));
        var staleFavorite = Assert.IsType<Outcome<FavoriteState>.Conflict>(await right.SendAsync(remove with { IsFavorite = true },
            new(localContext, Guid.NewGuid()), token));

        var acceptedPlay = Success(await right.SendAsync(play, new(localContext, Guid.NewGuid()), token));
        var duplicate = Success(await right.SendAsync(play, new(localContext, Guid.NewGuid()), token));
        var altered = Assert.IsType<Outcome<RecordedPlay>.Conflict>(await right.SendAsync(play with { PlayedAtUtc = privatePlay.PlayedAtUtc },
            new(localContext, Guid.NewGuid()), token));
        await WhenCheckpointAsync(left, agreement, receiverId, cursor => cursor.ReceivedThrough == 4, token);
        var liveFavorite = Success(await left.QueryAsync(new GetFavorite(track), remoteContext, token));
        var plays = Success(await left.QueryAsync(new GetListeningHistory(10), remoteContext, token));
        await receiver.DisposeAsync();

        await using var restarted = CreateDesktop(receiverVault, profile, ownCatalog);
        var reopened = await OpenAsync(restarted, token);
        var replay = Success(await reopened.SendAsync(remove, removalAttempt, token));
        var privateFavorite = Success(await reopened.QueryAsync(new GetFavorite(track), Request(), token));
        var privateRating = Success(await reopened.QueryAsync(new GetTrackRating(track), Request(), token));
        var privateHistory = Success(await reopened.QueryAsync(new GetListeningHistory(10), Request(), token));
        Assert.Equal(privatePlay.PlayedAtUtc, Assert.Single(privateHistory).PlayedAtUtc);
        DirectPeerSharedListenerAssertions.Verify(new(isolation.Staged, isolation.Remote, isolation.AfterRevert, approved.IsFavorite,
            mixedRating.Rating, liveFavorite.IsFavorite, privateFavorite.IsFavorite, privateRating.Rating, privateHistory.Length, plays.Length,
            Assert.Single(plays) == new RecordedPlay(play.PlayId, track, play.PlayedAtUtc, false), acceptedPlay == duplicate, removed == replay,
            altered.Code, staleFavorite.Code));
    }

    /// <summary>Stages, reverts, and finally approves separate favorite and rating entries in the selected library.</summary>
    private async Task<(bool Staged, bool Remote, bool AfterRevert)> ReviewSharedListeningBatchAsync(IRequestDispatcher left,
        IRequestDispatcher right, RequestContext local, RequestContext remote, Guid track, CancellationToken token)
    {
        CommandContext CommandForShared() => new(local, Guid.NewGuid());
        Success(await right.SendAsync(new SetLibraryBatchMode(true, 0), CommandForShared(), token));
        var favorite = new SetFavorite(track, true, 0);
        Assert.True(Success(await right.SendAsync(favorite, CommandForShared(), token)).PendingSync);
        var staged = Success(await right.QueryAsync(new GetFavorite(track), local, token));
        var sourceBefore = Success(await left.QueryAsync(new GetFavorite(track), remote, token));
        var review = Success(await right.QueryAsync(new GetLibraryBatchReview(), local, token));
        Success(await right.SendAsync(new RevertLibraryBatch(review.Version), CommandForShared(), token));
        var afterRevert = Success(await right.QueryAsync(new GetFavorite(track), local, token));
        Success(await right.SendAsync(favorite, CommandForShared(), token));
        var currentRating = Success(await right.QueryAsync(new GetTrackRating(track), local, token));
        Success(await right.SendAsync(new SetTrackRating(track, currentRating.TrackRevision, 3), CommandForShared(), token));
        var mixed = Success(await right.QueryAsync(new GetLibraryBatchReview(), local, token));
        Assert.Collection(mixed.Entries, entry => Assert.IsType<LibraryBatchChange.Favorite>(entry.Change),
            entry => Assert.IsType<LibraryBatchChange.TrackRating>(entry.Change));
        Success(await right.SendAsync(new CommitLibraryBatch(new(mixed.Version, mixed.ReviewId!.Value), KeepModeEnabled: false), CommandForShared(), token));
        return (staged.IsFavorite && staged.PendingSync, sourceBefore.IsFavorite, afterRevert.IsFavorite);
    }
}
