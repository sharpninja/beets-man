using System.Collections.Immutable;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Persistence;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Testing;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerDesktopStartupTests
{
    /// <summary>Uses normal desktop commands to publish playlists, favorites and play history through two live standalone apps.</summary>
    /// <remarks>2026-11-30: Bind TEST-PEERSYNC-001 to private staging, review and revert, ordered playlist occurrences and durable listener replay.</remarks>
    [Fact]
    public async Task StandaloneAuthoring_PublishesApprovedPlaylistsAndListenerRecords()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(65));
        var token = deadline.Token;
        var track = Guid.NewGuid();
        var targetCatalog = Guid.NewGuid();
        var targetProfile = directory.CreateSubdirectory("authoring-target");
        var sourceSettings = await PrepareBaselineStoreAsync(directory, library, [BaselineTrack(track, "Shared track")], token);
        await PrepareBaselineStoreAsync(targetProfile, targetCatalog, [BaselineTrack(track, "Personal track")], token);
        using var sourceVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        using var targetVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        await using var source = CreateDesktop(sourceVault);
        await using var target = CreateDesktop(targetVault, targetProfile, targetCatalog);
        var active = Success(await source.StartAsync(token));
        var left = Assert.IsAssignableFrom<IRequestDispatcher>(active.Workspace);
        var playbackSession = Assert.IsType<Guid>(active.PlaybackSessionId);
        var right = await OpenAsync(target, token);
        var (agreement, author) = await StartAuthoringPairAsync(left, right, token);

        var draft = await NewPlaylistDraftAsync(left, track, token);
        var privateDraft = await NewPlaylistDraftAsync(left, track, token);
        Success(await left.SendAsync(new SetLibraryBatchMode(true, 0), Command(), token));
        var reversed = await ExerciseAuthoringRevertAsync(left, right, agreement, draft, track, token);
        var published = await ApproveAuthoredBatchAsync(left, draft, track, token);
        await WhenCheckpointAsync(right, agreement, author, cursor => cursor.ReceivedThrough == 2, token);
        var firstPage = await AuthoredPageAsync(right, agreement, token);
        var created = Assert.IsType<ReplicaPlaylist>(firstPage.Single(row => row.Change.RecordId == published.PlaylistId).Change.Entity);
        Assert.Equal("Approved playlist", created.Name);
        Assert.Equal(draft.Entries.Select(entry => entry.EntryId), created.Entries.Select(entry => entry.EntryId));
        var committedFavoriteVisible = firstPage.Any(row => row.Change.Entity is ReplicaFavorite favorite && favorite.TrackId == track);

        var mode = Success(await left.QueryAsync(new GetLibraryBatchMode(), Request(), token));
        Success(await left.SendAsync(new SetLibraryBatchMode(false, mode.Revision), Command(), token));
        var favoriteBefore = Success(await left.QueryAsync(new GetFavorite(track), Request(), token));
        Assert.True(favoriteBefore.IsFavorite);
        var removed = Success(await left.SendAsync(new SetFavorite(track, false, favoriteBefore.Revision), Command(), token));
        Assert.False(removed.PendingSync);
        var publishedDraft = Success(await left.QueryAsync(new GetPlaylistDraft(draft.DraftId), Request(), token));
        Assert.Equal(published, publishedDraft.BasePlaylist);
        var save = new SavePlaylist(draft.DraftId, "Updated standalone playlist", publishedDraft.Revision, published.Revision);
        var saveRoot = Command();
        var saved = Success(await left.SendAsync(save, saveRoot, token));
        var queueSave = await PublishReorderedQueueAsync(left, playbackSession, saved, draft, token);
        var play = new RecordPlay(Guid.NewGuid(), track, new DateTimeOffset(2026, 11, 29, 19, 0, 0, TimeSpan.Zero));
        var firstPlay = Success(await left.SendAsync(play, Command(), token));
        var replayedWithNewOperation = Success(await left.SendAsync(play, Command(), token));
        await WhenCheckpointAsync(right, agreement, author, cursor => cursor.ReceivedThrough == 6, token);
        var final = await AuthoredPageAsync(right, agreement, token);
        var updated = Assert.IsType<ReplicaPlaylist>(final.Single(row => row.Change.RecordId == saved.PlaylistId).Change.Entity);
        Assert.Equal("Updated standalone playlist", updated.Name);
        Assert.Equal(queueSave.Revision, updated.PlaylistRevision);
        var history = final.Where(row => row.Change.Entity is ReplicaPlay hit && hit.TrackId == track && hit.PlayedAtUtc == play.PlayedAtUtc).ToArray();
        var own = Success(await right.QueryAsync(new BrowseCatalog(CatalogCategory.Tracks, new(), new(CatalogSortKey.Title)), Request(), token));
        var recoveryDraft = await NewPlaylistDraftAsync(left, track, token);
        await source.DisposeAsync();
        var recoveryRoot = Command();
        await StageInterruptedNamedSaveAsync(sourceSettings.DatabasePath, recoveryDraft, recoveryRoot.OperationId, token);

        await using var restarted = CreateDesktop(sourceVault);
        var reopened = await OpenAsync(restarted, token);
        await WhenCheckpointAsync(right, agreement, author, cursor => cursor.ReceivedThrough == 7, token);
        var recoveredRows = await AuthoredPageAsync(right, agreement, token);
        Assert.Single(recoveredRows.Where(row => row.Change.Entity is ReplicaPlaylist { Name: "Recovered standalone playlist" }));
        var savedAgain = Success(await reopened.SendAsync(save, saveRoot, token));
        var plays = Success(await reopened.QueryAsync(new GetListeningHistory(10), Request(), token));
        Assert.Equal(firstPlay, Assert.Single(plays));
        DirectPeerAuthoringAssertions.Verify(new(track, draft.Entries.Reverse().Select(item => item.EntryId).ToArray(),
            updated.Entries.Select(item => item.EntryId).ToArray(), updated.Entries.Select(item => item.TrackId).ToArray(),
            reversed.StagedPlaylist, reversed.RevertedPlaylist, reversed.StagedFavorite, committedFavoriteVisible,
            final.Any(row => row.Change.Entity is ReplicaFavorite favorite && favorite.TrackId == track), firstPlay.PendingSync,
            firstPlay == replayedWithNewOperation, history.Length, Assert.Single(history).Change.RecordId, play.PlayId, saved == savedAgain,
            final.Any(row => row.Change.RecordId == privateDraft.DraftId), Assert.Single(own.Rows).Title == "Personal track"));
    }

    /// <summary>Publishes an actual queue auto-save and returns the bound playlist receipt.</summary>
    /// <remarks>2026-11-30: Exercise FR-PLAYER-001#ac-queue-autosave with the standalone journal.</remarks>
    private async Task<PlaylistSavedReceipt> PublishReorderedQueueAsync(IRequestDispatcher left, Guid session, PlaylistSavedReceipt saved,
        PlaylistDraft draft, CancellationToken token)
    {
        var loaded = Success(await left.SendAsync(new LoadPlaylistQueue(session, saved.PlaylistId, saved.Revision), Command(), token));
        Success(await left.SendAsync(new SetQueueAutoSave(session, true, loaded.Queue.QueueRevision), Command(), token));
        var edit = new QueueEdit.Reorder([draft.Entries[1].EntryId, draft.Entries[0].EntryId]);
        var result = Success(await left.SendAsync(new EditQueue(session, edit, loaded.Queue.QueueRevision, saved.Revision), Command(), token));
        var receipt = Assert.IsType<PlaylistSavedReceipt>(result.Queue.SaveReceipt);
        Assert.Equal(session, receipt.QueueSessionId);
        Assert.Equal(saved.Revision + 1, receipt.Revision);
        return receipt;
    }

    /// <summary>Leaves the durable stage that would exist after an interruption before local publication.</summary>
    /// <remarks>2026-11-30: Exercise restart recovery of the original save intent for FR-RECORDS-001#ac-offline.</remarks>
    private async Task StageInterruptedNamedSaveAsync(string path, PlaylistDraft draft, Guid operation, CancellationToken token)
    {
        using var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false);
        Success(await ((IWriteUnitOfWork<IPlaylistDraftWriteRepositories>)store).ExecuteAsync(repositories =>
        {
            repositories.Operations.Add(new(new(origin, operation), draft.DraftId, draft.Revision, null,
                "Recovered standalone playlist", draft.Entries, PendingPlaylistSaveStatus.Pending));
            return new Outcome<bool>.Success(true);
        }, token));
    }

    /// <summary>Negotiates an all-record session using the actual standalone CQRS routes.</summary>
    /// <remarks>2026-11-30: Allow explicitly approved audio for TEST-PEERSYNC-001 receiver storage fixtures.</remarks>
    private async Task<(Guid Agreement, Guid Author)> StartAuthoringPairAsync(IRequestDispatcher left, IRequestDispatcher right, CancellationToken token,
        DirectPeerDirections audio = DirectPeerDirections.None, Guid? receivingRoot = null)
    {
        Success(await left.SendAsync(new SetPeerDiscoveryEnabled(true, 0), Command(), token));
        Success(await right.SendAsync(new SetPeerDiscoveryEnabled(true, 0), Command(), token));
        var local = Assert.IsType<DirectPeerIdentity>((await ReadAsync(left, token)).LocalIdentity);
        var terms = new DirectPeerTerms(library, local.InstanceId,
            DirectPeerRecordKinds.Catalog | DirectPeerRecordKinds.Playlist | DirectPeerRecordKinds.Favorite | DirectPeerRecordKinds.ListeningHistory,
            DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator, audio);
        var offer = await ProposeAsync(left, terms, token);
        var id = offer.Receipt.ProposalId;
        Success(await left.SendAsync(Decision(offer.Receipt), Command(), token));
        var reviewed = await WaitProposalAsync(right, id, item => item.RemotelyApproved, token);
        Success(await right.SendAsync(Decision(reviewed), Command(), token));
        var here = await WaitAgreementAsync(left, id, revoked: false, token);
        var there = await WaitAgreementAsync(right, id, revoked: false, token);
        Success(await left.SendAsync(new StartDirectPeerSync(id, here.Revision, library, DirectPeerCatalogChoice.UseSourceCatalog, null), Command(), token));
        Success(await right.SendAsync(new StartDirectPeerSync(id, there.Revision, Guid.NewGuid(), DirectPeerCatalogChoice.CreateSeparateCatalog, receivingRoot), Command(), token));
        await WaitForAsync(async () => (await ReadAsync(left, token)).Agreements.FirstOrDefault(item => item.BaselinePeerConfirmed), token);
        await WaitForAsync(async () => (await ReadAsync(right, token)).Agreements.FirstOrDefault(item => item.BaselinePeerConfirmed), token);
        return (id, local.InstanceId);
    }

    /// <summary>Checks the private overlay and both shared projections before and after reverting a batch.</summary>
    private async Task<(bool StagedPlaylist, bool RevertedPlaylist, bool StagedFavorite)> ExerciseAuthoringRevertAsync(IRequestDispatcher left,
        IRequestDispatcher right, Guid agreement, PlaylistDraft draft, Guid track, CancellationToken token)
    {
        var stage = Success(await left.SendAsync(new SavePlaylist(draft.DraftId, "Reverted playlist", draft.Revision, null), Command(), token));
        Assert.NotNull(stage.LocalBatch);
        var stagedFavorite = Success(await left.SendAsync(new SetFavorite(track, true, 0), Command(), token));
        Assert.True(stagedFavorite.PendingSync);
        var local = Success(await left.QueryAsync(new GetFavorite(track), Request(), token));
        Assert.True(local.IsFavorite);
        Assert.True(local.PendingSync);
        var staged = (await AuthoredPageAsync(left, agreement, token)).AddRange(await AuthoredPageAsync(right, agreement, token));
        var review = Success(await left.QueryAsync(new GetLibraryBatchReview(), Request(), token));
        Assert.Collection(review.Entries, entry => Assert.IsType<LibraryBatchChange.Playlist>(entry.Change),
            entry => Assert.IsType<LibraryBatchChange.Favorite>(entry.Change));
        Success(await left.SendAsync(new RevertLibraryBatch(review.Version), Command(), token));
        var reverted = (await AuthoredPageAsync(left, agreement, token)).AddRange(await AuthoredPageAsync(right, agreement, token));
        var after = Success(await left.QueryAsync(new GetFavorite(track), Request(), token));
        Assert.False(after.IsFavorite);
        Assert.False(after.PendingSync);
        return (staged.Any(row => row.Change.Entity is ReplicaPlaylist), reverted.Any(row => row.Change.Entity is ReplicaPlaylist),
            staged.Concat(reverted).Any(row => row.Change.Entity is ReplicaFavorite));
    }

    /// <summary>Approves two stages of the same draft and one favorite as a single publication.</summary>
    private async Task<PlaylistVersion> ApproveAuthoredBatchAsync(IRequestDispatcher left, PlaylistDraft draft, Guid track, CancellationToken token)
    {
        Success(await left.SendAsync(new SavePlaylist(draft.DraftId, "First reviewed name", draft.Revision, null), Command(), token));
        Success(await left.SendAsync(new SavePlaylist(draft.DraftId, "Approved playlist", draft.Revision, null), Command(), token));
        Success(await left.SendAsync(new SetFavorite(track, true, 0), Command(), token));
        var review = Success(await left.QueryAsync(new GetLibraryBatchReview(), Request(), token));
        var commit = Success(await left.SendAsync(new CommitLibraryBatch(new(review.Version, review.ReviewId!.Value)), Command(), token));
        Assert.Equal(review.Entries.Take(2).Select(entry => entry.OperationId), commit.Playlists.Select(playlist => playlist.EntryOperationId));
        return Assert.Single(commit.Playlists.Select(playlist => playlist.Version).Distinct());
    }

    /// <summary>Creates a draft with two distinct occurrences of one track through normal playlist commands.</summary>
    private async Task<PlaylistDraft> NewPlaylistDraftAsync(IRequestDispatcher workspace, Guid track, CancellationToken token)
    {
        var empty = Success(await workspace.SendAsync(new CreatePlaylistDraft(new PlaylistDraftSource.Empty()), Command(), token));
        return Success(await workspace.SendAsync(new EditPlaylistDraft(empty.DraftId, new PlaylistDraftEdit.Append([track, track]), empty.Revision), Command(), token));
    }

    /// <summary>Reads the actual committed catalog page associated with the agreement.</summary>
    private async Task<ImmutableArray<CatalogSnapshotRecord>> AuthoredPageAsync(IRequestDispatcher workspace, Guid agreement, CancellationToken token) =>
        Success(await workspace.QueryAsync(new GetDirectPeerCatalogPage(agreement), Request(), token));
}
