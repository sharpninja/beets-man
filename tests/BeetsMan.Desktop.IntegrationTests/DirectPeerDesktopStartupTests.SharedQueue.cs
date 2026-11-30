using System.Collections.Immutable;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Testing;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerDesktopStartupTests
{
    /// <summary>Loads a shared queue, publishes exact ordered auto-saves and recovers a scoped interrupted save.</summary>
    /// <remarks>2026-11-30: Verify FR-PLAYER-001#ac-queue-autosave using normal player commands on the receiving desktop.</remarks>
    [Fact]
    public async Task SelectedSharedQueue_RetainsBackingAcrossApprovalAndRestart()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(75));
        var token = deadline.Token;
        var track = Guid.NewGuid();
        var playlist = Guid.NewGuid();
        var emptyPlaylist = Guid.NewGuid();
        var ownCatalog = Guid.NewGuid();
        var profile = directory.CreateSubdirectory("shared-queue-target");
        ImmutableArray<PlaylistEntryData> entries = [new(Guid.NewGuid(), track), new(Guid.NewGuid(), track), new(Guid.NewGuid(), track)];
        await PrepareBaselineStoreAsync(directory, library, [BaselineTrack(track, "Shared track"), SeedPlaylist("Shared queue"),
            new(CatalogEntityKind.Playlist, CatalogEntityOperation.Upsert, emptyPlaylist, new ReplicaPlaylist("Empty shared queue", 1, []))], token);
        var receiverSettings = await PrepareBaselineStoreAsync(profile, ownCatalog, [BaselineTrack(track, "Private track"), SeedPlaylist("Private queue")], token);
        using var sourceVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        using var receiverVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        await using var source = CreateDesktop(sourceVault);
        await using var receiver = CreateDesktop(receiverVault, profile, ownCatalog);
        var left = await OpenAsync(source, token);
        var running = Success(await receiver.StartAsync(token));
        var right = Assert.IsAssignableFrom<IRequestDispatcher>(running.Workspace);
        var session = Assert.IsType<Guid>(running.PlaybackSessionId);
        var (agreement, _) = await StartAuthoringPairAsync(left, right, token);
        var paired = await ReadAsync(right, token);
        var receiverId = Assert.IsType<DirectPeerIdentity>(paired.LocalIdentity).InstanceId;
        var catalog = Assert.IsType<Guid>(paired.Agreements.Single(item => item.AgreementId == agreement).LocalCatalogId);
        var target = new DirectPeerCatalogTarget(agreement, catalog);
        var shared = Request() with { DirectCatalog = target };
        var remote = Request() with { DirectCatalog = new DirectPeerCatalogTarget(agreement, library) };

        var own = await ReadPublishedPlaylistAsync(right, Request(), playlist, token);
        var privateQueue = Success(await right.SendAsync(new LoadPlaylistQueue(session, playlist, own.Version.Revision), Command(), token));
        var badScope = Assert.IsType<Outcome<PlaybackState>.Conflict>(await right.SendAsync(new SetQueueAutoSave(session, true, privateQueue.Queue.QueueRevision),
            new(shared, Guid.NewGuid()), token));
        Success(await right.SendAsync(new PlayQueueEntry(session, entries[0].EntryId), Command(), token));
        Success(await right.SendAsync(new LoadPlaylistQueue(session, emptyPlaylist, 1), new(shared, Guid.NewGuid()), token));
        var unavailableTransport = Assert.IsType<Outcome<PlaybackState>.DependencyFailure>(await right.SendAsync(new Transport(session, TransportAction.Play), Command(), token));
        var published = await ReadPublishedPlaylistAsync(right, shared, playlist, token);
        var selected = Success(await right.SendAsync(new LoadPlaylistQueue(session, playlist, published.Version.Revision), new(shared, Guid.NewGuid()), token));
        var unavailable = Assert.IsType<Outcome<PlaybackState>.DependencyFailure>(await right.SendAsync(new PlayQueueEntry(session, entries[0].EntryId), Command(), token));
        Assert.Equal(unavailable.Code, unavailableTransport.Code);
        var loaded = selected.Queue.DirectCatalog == target && selected.Queue.BackingPlaylistName == "Shared queue" &&
            selected.Queue.Entries.Select(entry => entry.EntryId).SequenceEqual(entries.Select(entry => entry.EntryId));
        Success(await right.SendAsync(new SetQueueAutoSave(session, true, selected.Queue.QueueRevision), Command(), token));
        var reverse = entries.Reverse().Select(entry => entry.EntryId).ToImmutableArray();
        var edit = new EditQueue(session, new QueueEdit.Reorder(reverse), selected.Queue.QueueRevision, published.Version.Revision);
        var operation = Command();
        var saved = Success(await right.SendAsync(edit, operation, token));
        await WhenCheckpointAsync(left, agreement, receiverId, cursor => cursor.ReceivedThrough == 1, token);
        var updated = await ReadPublishedPlaylistAsync(left, remote, playlist, token);

        var (staged, approved, oldRemote, settled) = await ReviewSharedQueueAsync(left, right, shared, remote, session, saved.Queue, token);
        await WhenCheckpointAsync(left, agreement, receiverId, cursor => cursor.ReceivedThrough == 2, token);
        await receiver.DisposeAsync();
        var pending = await StageInterruptedSharedQueueAsync(receiverSettings.DatabasePath, target, session, settled, token);
        await using var restarted = CreateDesktop(receiverVault, profile, ownCatalog);
        var reopened = await OpenAsync(restarted, token);
        var restored = Success(await reopened.QueryAsync(new GetPlaybackState(session), Request(), token));
        Assert.Equal(QueueSaveStatus.Saved, restored.Queue.SaveStatus);
        await WhenCheckpointAsync(left, agreement, receiverId, cursor => cursor.ReceivedThrough == 3, token);
        var repeated = Success(await reopened.SendAsync(edit, operation, token));
        var afterReplay = await ReadPublishedPlaylistAsync(left, remote, playlist, token);
        var privateAgain = await ReadPublishedPlaylistAsync(reopened, Request(), playlist, token);
        DirectPeerSharedQueueAssertions.Verify(new(entries.Select(item => item.EntryId).ToArray(), updated.Entries.Select(item => item.EntryId).ToArray(),
            privateAgain.Entries.Select(item => item.EntryId).ToArray(), oldRemote, loaded, saved.Queue.SaveStatus == QueueSaveStatus.Saved &&
            saved.Queue.SaveReceipt?.QueueSessionId == session, staged, approved, restored.Queue.DirectCatalog == target,
            restored.Queue.SaveStatus == QueueSaveStatus.Saved && restored.Queue.Entries.SequenceEqual(pending.Queue),
            repeated.Queue.SaveReceipt == restored.Queue.SaveReceipt && afterReplay.Version == restored.Queue.BackingPlaylist,
            badScope.Code, unavailable.Code));

        CatalogFeedChange SeedPlaylist(string name) => new(CatalogEntityKind.Playlist, CatalogEntityOperation.Upsert, playlist, new ReplicaPlaylist(name, 8, entries));
    }

    /// <summary>Stages a queue edit and settles it through the shared batch owner.</summary>
    private async Task<(bool Staged, bool Approved, Guid[] RemoteOrder, PlaylistVersion Settled)> ReviewSharedQueueAsync(IRequestDispatcher left, IRequestDispatcher right,
        RequestContext shared, RequestContext remote, Guid session, QueueSnapshot prior, CancellationToken token)
    {
        CommandContext Attempt() => new(shared, Guid.NewGuid());
        Success(await right.SendAsync(new SetLibraryBatchMode(true, 0), Attempt(), token));
        var edit = new EditQueue(session, new QueueEdit.Remove([prior.Entries[1].EntryId]), prior.QueueRevision, prior.BackingPlaylist!.Revision);
        var staged = Success(await right.SendAsync(edit, Command(), token));
        var visible = await ReadPublishedPlaylistAsync(left, remote, prior.BackingPlaylist.PlaylistId, token);
        var review = Success(await right.QueryAsync(new GetLibraryBatchReview(), shared, token));
        Assert.NotNull(Assert.IsType<LibraryBatchChange.Playlist>(Assert.Single(review.Entries).Change).QueueSource);
        var commit = Success(await right.SendAsync(new CommitLibraryBatch(new(review.Version, review.ReviewId!.Value), KeepModeEnabled: false), Attempt(), token));
        var queue = Success(await right.QueryAsync(new GetPlaybackState(session), Request(), token)).Queue;
        var version = Assert.IsType<PlaylistVersion>(queue.BackingPlaylist);
        return (staged.Queue.SaveStatus == QueueSaveStatus.StagedInBatch, queue.SaveStatus == QueueSaveStatus.Saved &&
            version == Assert.Single(commit.Playlists).Version, visible.Entries.Select(entry => entry.EntryId).ToArray(), version);
    }

    /// <summary>Reproduces an interruption after the queue checkpoint and intent committed.</summary>
    private async Task<PlaybackCheckpoint> StageInterruptedSharedQueueAsync(string path, DirectPeerCatalogTarget target, Guid session,
        PlaylistVersion settled, CancellationToken token)
    {
        using var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false);
        var checkpoint = Assert.IsType<PlaybackCheckpoint>(Success(await store.ReadCheckpointAsync(session, token)));
        var binding = Assert.IsType<PlaylistQueueBinding>(checkpoint.PlaylistBacking);
        Assert.Equal(target, binding.DirectCatalog);
        var key = new OperationKey(origin, Guid.NewGuid());
        var next = checkpoint with { QueueRevision = checkpoint.QueueRevision + 1, CheckpointRevision = checkpoint.CheckpointRevision + 1,
            PlaylistBacking = binding with { Version = settled, LastSave = key, StagedSave = null }, Queue = [.. checkpoint.Queue.Reverse()] };
        var operation = new PendingPlaylistSave(key, Guid.Empty, 0, settled, binding.Name,
            [.. next.Queue.Select(entry => new PlaylistEntry(entry.EntryId, entry.TrackId))], PendingPlaylistSaveStatus.Pending,
            QueueSource: new(session, next.QueueRevision, "interrupted-queue-intent", null, true));
        return Success(await store.StageDirectQueueSaveAsync(target, next, checkpoint.CheckpointRevision, operation, token));
    }
}
