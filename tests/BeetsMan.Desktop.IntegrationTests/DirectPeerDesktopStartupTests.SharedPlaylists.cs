using System.Collections.Immutable;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Testing;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerDesktopStartupTests
{
    /// <summary>Edits and saves a shared playlist using ordinary commands while matching private data remains isolated.</summary>
    /// <remarks>2026-11-30: Bind TEST-PEERSYNC-001 to ordered playlist changes, private batches, stale fencing and restart recovery.</remarks>
    [Fact]
    public async Task SelectedSharedPlaylists_PreservesOrderAndRecoversNamedSaves()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(75));
        var token = deadline.Token;
        var track = Guid.NewGuid();
        var playlist = Guid.NewGuid();
        var ownCatalog = Guid.NewGuid();
        var profile = directory.CreateSubdirectory("shared-playlist-target");
        ImmutableArray<PlaylistEntryData> entries = [new(Guid.NewGuid(), track), new(Guid.NewGuid(), track)];
        await PrepareBaselineStoreAsync(directory, library, [BaselineTrack(track, "Shared track"), SeedPlaylist("Shared baseline")], token);
        var receiverSettings = await PrepareBaselineStoreAsync(profile, ownCatalog,
            [BaselineTrack(track, "Private track"), SeedPlaylist("Private playlist")], token);
        using var sourceVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        using var receiverVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        await using var source = CreateDesktop(sourceVault);
        await using var receiver = CreateDesktop(receiverVault, profile, ownCatalog);
        var left = await OpenAsync(source, token);
        var right = await OpenAsync(receiver, token);
        var (agreement, _) = await StartAuthoringPairAsync(left, right, token);
        var paired = await ReadAsync(right, token);
        var receiverId = Assert.IsType<DirectPeerIdentity>(paired.LocalIdentity).InstanceId;
        var catalog = Assert.IsType<Guid>(paired.Agreements.Single(item => item.AgreementId == agreement).LocalCatalogId);
        var target = new DirectPeerCatalogTarget(agreement, catalog);
        var shared = Request() with { DirectCatalog = target };
        var remote = Request() with { DirectCatalog = new DirectPeerCatalogTarget(agreement, library) };

        var (draft, staleDraft, draftIsolated) = await CreateMatchingPrivateAndSharedDraftsAsync(right, shared, playlist, token);
        var beforeSave = await ReadPublishedPlaylistAsync(left, remote, playlist, token);
        var (staged, reverted, oneVersion) = await ReviewSharedPlaylistAsync(left, right, shared, remote, draft, token);
        await WhenCheckpointAsync(left, agreement, receiverId, cursor => cursor.ReceivedThrough == 1, token);
        var approved = await ReadPublishedPlaylistAsync(left, remote, playlist, token);
        var stale = Assert.IsType<Outcome<PlaylistSavedReceipt>.Conflict>(await right.SendAsync(
            new SavePlaylist(staleDraft.DraftId, "Stale amendment", staleDraft.Revision, staleDraft.BasePlaylist!.Revision), new(shared, Guid.NewGuid()), token));
        var latest = Success(await right.QueryAsync(new GetPlaylistDraft(draft.DraftId), shared, token));
        Assert.Equal(approved.Version, latest.BasePlaylist);
        var save = new SavePlaylist(latest.DraftId, "Updated playlist", latest.Revision, latest.BasePlaylist!.Revision);
        var attempt = new CommandContext(shared, Guid.NewGuid());
        var saved = Success(await right.SendAsync(save, attempt, token));
        await WhenCheckpointAsync(left, agreement, receiverId, cursor => cursor.ReceivedThrough == 2, token);
        var updated = await ReadPublishedPlaylistAsync(left, remote, playlist, token);
        var recover = Success(await right.SendAsync(new CreatePlaylistDraft(new PlaylistDraftSource.Empty()), new(shared, Guid.NewGuid()), token));
        await receiver.DisposeAsync();
        await StageSharedSaveBeforeRestartAsync(receiverSettings.DatabasePath, target, recover, token);

        await using var restarted = CreateDesktop(receiverVault, profile, ownCatalog);
        var reopened = await OpenAsync(restarted, token);
        await WhenCheckpointAsync(left, agreement, receiverId, cursor => cursor.ReceivedThrough == 3, token);
        var received = await AuthoredPageAsync(left, agreement, token);
        var own = await ReadPublishedPlaylistAsync(reopened, Request(), playlist, token);
        var replayed = Success(await reopened.SendAsync(save, attempt, token));
        var originalIds = entries.Select(entry => entry.EntryId).ToArray();
        DirectPeerSharedPlaylistAssertions.Verify(new(originalIds, updated.Entries.Select(entry => entry.EntryId).ToArray(),
            own.Entries.Select(entry => entry.EntryId).ToArray(), beforeSave.Name, staged, reverted, approved.Name, updated.Name,
            own.Name, draftIsolated, saved == replayed, received.Count(row => row.Change.Entity is ReplicaPlaylist { Name: "Recovered shared save" }),
            stale.Code, oneVersion));

        CatalogFeedChange SeedPlaylist(string name) => new(CatalogEntityKind.Playlist, CatalogEntityOperation.Upsert, playlist,
            new ReplicaPlaylist(name, 8, entries));
    }

    /// <summary>Creates separate drafts with the same command ID and edits only the selected draft.</summary>
    private async Task<(PlaylistDraft Edited, PlaylistDraft Stale, bool Isolated)> CreateMatchingPrivateAndSharedDraftsAsync(IRequestDispatcher receiver,
        RequestContext shared, Guid playlist, CancellationToken token)
    {
        var editId = Guid.NewGuid();
        var own = await ReadPublishedPlaylistAsync(receiver, Request(), playlist, token);
        var selected = await ReadPublishedPlaylistAsync(receiver, shared, playlist, token);
        var privateDraft = Success(await receiver.SendAsync(new CreatePlaylistDraft(new PlaylistDraftSource.SavedPlaylist(playlist, own.Version.Revision)),
            new(Request(), editId), token));
        var clone = new CreatePlaylistDraft(new PlaylistDraftSource.SavedPlaylist(playlist, selected.Version.Revision));
        var sharedDraft = Success(await receiver.SendAsync(clone, new(shared, editId), token));
        var stale = Success(await receiver.SendAsync(clone, new(shared, Guid.NewGuid()), token));
        var reverse = sharedDraft.Entries.Reverse().Select(entry => entry.EntryId).ToImmutableArray();
        var edited = Success(await receiver.SendAsync(new EditPlaylistDraft(editId, new PlaylistDraftEdit.Reorder(reverse), sharedDraft.Revision),
            new(shared, Guid.NewGuid()), token));
        var privateAgain = Success(await receiver.QueryAsync(new GetPlaylistDraft(editId), Request(), token));
        Assert.Equal(reverse, edited.Entries.Select(entry => entry.EntryId));
        return (edited, stale, privateDraft.DraftId == edited.DraftId && privateAgain.Name == "Private playlist" &&
            privateAgain.Revision == privateDraft.Revision && privateAgain.Entries.SequenceEqual(privateDraft.Entries));
    }

    /// <summary>Observes staged and reverted privacy, then approves repeated saves to one final version.</summary>
    private async Task<(string Staged, string Reverted, bool OneVersion)> ReviewSharedPlaylistAsync(IRequestDispatcher left, IRequestDispatcher right,
        RequestContext shared, RequestContext remote, PlaylistDraft draft, CancellationToken token)
    {
        CommandContext Attempt() => new(shared, Guid.NewGuid());
        SavePlaylist Save(string name) => new(draft.DraftId, name, draft.Revision, draft.BasePlaylist!.Revision);
        var id = draft.BasePlaylist!.PlaylistId;
        Success(await right.SendAsync(new SetLibraryBatchMode(true, 0), Attempt(), token));
        Assert.NotNull(Success(await right.SendAsync(Save("Reverted playlist"), Attempt(), token)).LocalBatch);
        var staged = await ReadPublishedPlaylistAsync(left, remote, id, token);
        var pending = Success(await right.QueryAsync(new GetLibraryBatchReview(), shared, token));
        Success(await right.SendAsync(new RevertLibraryBatch(pending.Version), Attempt(), token));
        var reverted = await ReadPublishedPlaylistAsync(left, remote, id, token);
        Success(await right.SendAsync(Save("First reviewed name"), Attempt(), token));
        Success(await right.SendAsync(Save("Approved playlist"), Attempt(), token));
        var review = Success(await right.QueryAsync(new GetLibraryBatchReview(), shared, token));
        var receipt = Success(await right.SendAsync(new CommitLibraryBatch(new(review.Version, review.ReviewId!.Value), KeepModeEnabled: false), Attempt(), token));
        return (staged.Name, reverted.Name, receipt.Playlists.Select(item => item.EntryOperationId).SequenceEqual(review.Entries.Select(item => item.OperationId)) &&
            receipt.Playlists.Select(item => item.Version).Distinct().Count() == 1);
    }

    /// <summary>Preserves the exact prepared operation left by an interruption before publication.</summary>
    private async Task StageSharedSaveBeforeRestartAsync(string path, DirectPeerCatalogTarget target, PlaylistDraft draft, CancellationToken token)
    {
        using var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false);
        Success(await store.EditDirectPlaylistDraftAsync(target, repository =>
        {
            repository.Operations.Add(new(new(origin, Guid.NewGuid()), draft.DraftId, draft.Revision, null, "Recovered shared save", draft.Entries,
                PendingPlaylistSaveStatus.Pending));
            return new Outcome<bool>.Success(true);
        }, token));
    }

    /// <summary>Queries a saved playlist from the normal typed surface for the selected scope.</summary>
    private static async Task<PublishedPlaylist> ReadPublishedPlaylistAsync(IRequestDispatcher workspace, RequestContext context, Guid playlist, CancellationToken token) =>
        Success(await workspace.QueryAsync(new GetPublishedPlaylist(playlist), context, token));
}
