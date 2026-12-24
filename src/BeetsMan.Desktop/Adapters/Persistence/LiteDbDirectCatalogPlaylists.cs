using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Persistence;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Connects ordinary playlist editing and named publication to one verified direct catalog.</summary>
/// <remarks>2026-11-30: Reuse the normal workspace commands and operation receipts for FR-PEERSYNC-001#ac-committed-records.</remarks>
internal sealed class DirectCatalogPlaylists(LiteDbDesktopPlaylistStore store, DirectPeerCatalogTarget target, Guid origin) :
    IPlaylistDraftReader, IWriteUnitOfWork<IPlaylistDraftWriteRepositories>, IPublishedPlaylistReader, IPlaylistPublicationHost,
    IQueuePlaylistSaveStore, IQueuePlaylistBatchStore
{
    /// <inheritdoc />
    public Task<Outcome<PlaylistDraft?>> ReadDraftAsync(Guid draftId, CancellationToken cancellationToken) =>
        store.ReadDirectPlaylistDraftAsync(target, draftId, cancellationToken);

    /// <inheritdoc />
    public Task<Outcome<ImmutableArray<PendingPlaylistSave>>> ReadPendingDraftSavesAsync(Guid originInstanceId, CancellationToken cancellationToken) =>
        store.ReadPendingDirectPlaylistsAsync(target, originInstanceId, cancellationToken);

    /// <inheritdoc />
    public Task<Outcome<TResult>> ExecuteAsync<TResult>(Func<IPlaylistDraftWriteRepositories, Outcome<TResult>> write, CancellationToken cancellationToken) =>
        store.EditDirectPlaylistDraftAsync(target, write, cancellationToken);

    /// <inheritdoc />
    public Task<Outcome<PublishedPlaylist>> ReadAsync(Guid playlistId, CancellationToken cancellationToken) =>
        store.ReadDirectPlaylistAsync(target, playlistId, cancellationToken);

    /// <inheritdoc />
    public Task<Outcome<PlaylistSavedReceipt>> SaveAsync(PendingPlaylistSave operation, RequestContext request, CancellationToken cancellationToken) =>
        request.DirectCatalog == target && request.OriginInstanceId == origin && operation.Key.OriginInstanceId == origin
            ? store.PublishDirectPlaylistAsync(target, operation, cancellationToken)
            : Task.FromResult<Outcome<PlaylistSavedReceipt>>(new Outcome<PlaylistSavedReceipt>.Invalid([new("playlist-origin-mismatch")]));

    /// <inheritdoc />
    public Task<Outcome<PlaybackCheckpoint?>> ReadCheckpointAsync(Guid sessionId, CancellationToken cancellationToken) => store.ReadCheckpointAsync(sessionId, cancellationToken);

    /// <inheritdoc />
    public Task<Outcome<PlaybackCheckpoint>> SaveCheckpointAsync(PlaybackCheckpoint checkpoint, long expectedRevision, CancellationToken cancellationToken) =>
        checkpoint.PlaylistBacking?.DirectCatalog == target ? store.SaveCheckpointAsync(checkpoint, expectedRevision, cancellationToken) :
            Task.FromResult<Outcome<PlaybackCheckpoint>>(new Outcome<PlaybackCheckpoint>.Invalid([new("invalid-queue-save-intent")]));

    /// <inheritdoc />
    public Task<Outcome<PlaybackCheckpoint>> StageQueueSaveAsync(PlaybackCheckpoint checkpoint, long expectedRevision,
        PendingPlaylistSave operation, CancellationToken cancellationToken) => store.StageDirectQueueSaveAsync(target, checkpoint, expectedRevision, operation, cancellationToken);

    /// <inheritdoc />
    public Task<Outcome<PendingPlaylistSave?>> ReadQueueSaveAsync(OperationKey key, CancellationToken cancellationToken) =>
        store.ReadDirectQueueSaveAsync(target, key, cancellationToken);

    /// <inheritdoc />
    public Task<Outcome<ImmutableArray<PendingPlaylistSave>>> ReadPendingQueueSavesAsync(Guid sessionId, CancellationToken cancellationToken) =>
        store.ReadPendingDirectQueueSavesAsync(target, sessionId, cancellationToken);

    /// <inheritdoc />
    public Task<Outcome<PendingPlaylistSave>> RecordQueueSaveAsync(PendingPlaylistSave operation, CancellationToken cancellationToken) =>
        store.RecordDirectQueueSaveAsync(target, operation, cancellationToken);

    /// <inheritdoc />
    public Task<Outcome<LibraryBatchStageReceipt>> StageQueueBatchSaveAsync(PlaybackCheckpoint checkpoint, long expectedRevision,
        Func<ILibraryBatchRepository, Outcome<LibraryBatchStageReceipt>> stage, CancellationToken token) =>
        store.StageDirectQueueBatchSaveAsync(target, checkpoint, expectedRevision, stage, token);
}

public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Finds verified, active direct bindings with pending named or queue saves.</summary>
    /// <remarks>2026-11-30: Recover scoped writes at startup under FR-RECORDS-001#ac-offline.</remarks>
    internal Task<Outcome<ImmutableArray<DirectPeerCatalogTarget>>> FindDirectPlaylistRecoveryAsync(Guid origin, Guid session, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<ImmutableArray<DirectPeerCatalogTarget>>(repository =>
        {
            var targets = ImmutableArray.CreateBuilder<DirectPeerCatalogTarget>();
            foreach (var agreement in repository.List())
            {
                token.ThrowIfCancellationRequested();
                var id = agreement.Transcript.ProposalId;
                if (agreement.IsActive && agreement.Transcript.Terms.RecordKinds.HasFlag(DirectPeerRecordKinds.Playlist) &&
                    repository.ReadBaseline(id)?.BoundCatalogId is { } catalog &&
                    (!ReadNamedDraftSaves(origin, id).IsEmpty || ReadQueueSaves(session, id).Any(save => save.Key.OriginInstanceId == origin)))
                    targets.Add(new(id, catalog));
            }
            return new Outcome<ImmutableArray<DirectPeerCatalogTarget>>.Success(targets.ToImmutable());
        }, token), token);

    /// <summary>Reads an isolated draft by its owning agreement and draft identity.</summary>
    /// <remarks>2026-11-30: Keep shared draft reads separate for TR-PEERSYNC-ARCH-001#ac-scoped-effects.</remarks>
    internal Task<Outcome<PlaylistDraft?>> ReadDirectPlaylistDraftAsync(DirectPeerCatalogTarget target, Guid draft, CancellationToken token) =>
        InDirectCatalogAsync<PlaylistDraft?>(target, false, (_, _, _) =>
            new Outcome<PlaylistDraft?>.Success(new Drafts(database, directAgreement: target.AgreementId).Find(draft)), token, CatalogEntityKind.Playlist);

    /// <summary>Lists this origin's staged named playlist operations for one direct agreement.</summary>
    /// <remarks>2026-11-30: Preserve the exact restart intent for FR-RECORDS-001#ac-offline.</remarks>
    internal Task<Outcome<ImmutableArray<PendingPlaylistSave>>> ReadPendingDirectPlaylistsAsync(DirectPeerCatalogTarget target, Guid origin, CancellationToken token) =>
        InDirectCatalogAsync<ImmutableArray<PendingPlaylistSave>>(target, false, (_, _, _) =>
            new Outcome<ImmutableArray<PendingPlaylistSave>>.Success(ReadNamedDraftSaves(origin, target.AgreementId)), token, CatalogEntityKind.Playlist);

    /// <summary>Keeps local draft writes on the selected agreement's repository lane.</summary>
    /// <remarks>2026-11-30: Recheck direct edit authority for FR-PEERSYNC-001#ac-committed-records.</remarks>
    internal Task<Outcome<TResult>> EditDirectPlaylistDraftAsync<TResult>(DirectPeerCatalogTarget target,
        Func<IPlaylistDraftWriteRepositories, Outcome<TResult>> write, CancellationToken token) =>
        InDirectCatalogAsync(target, true, (_, _, _) => WithPlaylistRepositories(target.AgreementId, write), token, CatalogEntityKind.Playlist);

    /// <summary>Reads the visible playlist and its currently selectable edit revision.</summary>
    /// <remarks>2026-11-30: Preserve order and occurrence IDs for FR-PEERSYNC-001#ac-committed-records.</remarks>
    internal Task<Outcome<PublishedPlaylist>> ReadDirectPlaylistAsync(DirectPeerCatalogTarget target, Guid playlist, CancellationToken token) =>
        InDirectCatalogAsync<PublishedPlaylist>(target, false, (repository, _, progress) =>
        {
            var current = DirectPeerRecordJournal.ReadSelectedRecordInTransaction(repository, progress.Manifest!, new(CatalogEntityKind.Playlist, playlist));
            return current.Change?.Entity is ReplicaPlaylist visible
                ? new Outcome<PublishedPlaylist>.Success(new(new(playlist, current.EditionCount), visible.Name,
                    [.. visible.Entries.Select(entry => new PlaylistEntry(entry.EntryId, entry.TrackId, entry.AlbumContextId))]))
                : new Outcome<PublishedPlaylist>.Invalid([new("playlist-not-found")]);
        }, token, CatalogEntityKind.Playlist);

    /// <summary>Commits a named or queue-backed playlist edition and its exact receipt in one operation.</summary>
    /// <remarks>2026-11-30: Write receiving playlist edits into the direct journal for FR-PEERSYNC-001#ac-committed-records.</remarks>
    internal Task<Outcome<PlaylistSavedReceipt>> PublishDirectPlaylistAsync(DirectPeerCatalogTarget target, PendingPlaylistSave operation, CancellationToken token) =>
        InDirectCatalogAsync<PlaylistSavedReceipt>(target, true, (repository, local, progress) => WithPlaylistRepositories<Outcome<PlaylistSavedReceipt>>(
            target.AgreementId, scoped =>
            {
                if (scoped.Operations.Find(operation.Key) is not { } staged || staged.DraftId != operation.DraftId ||
                    staged.DraftRevision != operation.DraftRevision || staged.BasePlaylist != operation.BasePlaylist || staged.QueueSource != operation.QueueSource ||
                    !string.Equals(staged.Name, operation.Name, StringComparison.Ordinal) || !staged.Entries.SequenceEqual(operation.Entries))
                    return new Outcome<PlaylistSavedReceipt>.Conflict("operation-intent-mismatch", null);
                if (staged.Receipt is { } existing)
                    return new Outcome<PlaylistSavedReceipt>.Success(existing);
                if (staged.Status != PendingPlaylistSaveStatus.Pending || staged.QueueSource is { ExpectedRevisionPinned: false } ||
                    staged.QueueSource is not null && staged.BasePlaylist is null)
                    return new Outcome<PlaylistSavedReceipt>.Invalid([new("invalid-playlist-save")]);
                if (ValidLocalPlaylist(staged.Name, staged.Entries) &&
                    !DesktopPlaylistOccurrencesResolve(progress.Manifest!.LibraryId, target.LocalCatalogId, staged.Entries))
                    return new Outcome<PlaylistSavedReceipt>.Invalid([new("playlist-album-context-unavailable")]);
                var plan = PlanDirectPlaylist(repository, progress.Manifest!, staged.BasePlaylist, staged.Name, staged.Entries);
                if (plan is not Outcome<DirectPlaylistWrite>.Success { Value: var proposed })
                    return DirectCatalogFailure<DirectPlaylistWrite, PlaylistSavedReceipt>(plan);
                var saved = DirectPeerRecordJournal.AppendInTransaction(repository, target.AgreementId, local, staged.Key.OperationId, proposed.Change);
                if (saved is not Outcome<DirectPeerRecordOperation>.Success)
                    return DirectCatalogFailure<DirectPeerRecordOperation, PlaylistSavedReceipt>(saved);
                var receipt = new PlaylistSavedReceipt(staged.DraftId, proposed.Version.PlaylistId, proposed.Version.Revision, QueueSessionId: staged.QueueSource?.SessionId)
                    { FeedRevision = DirectCatalogRevision(repository, local, progress) };
                if (staged.QueueSource is null)
                    return PlaylistWorkspaceHandlers.CompleteNamedSave(scoped, staged, receipt);
                var recorded = RecordQueueSave(staged with { Status = PendingPlaylistSaveStatus.Accepted, Receipt = receipt }, target.AgreementId);
                return recorded is Outcome<PendingPlaylistSave>.Success ? new Outcome<PlaylistSavedReceipt>.Success(receipt) :
                    DirectCatalogFailure<PendingPlaylistSave, PlaylistSavedReceipt>(recorded);
            }), token, CatalogEntityKind.Playlist);

    /// <summary>Creates either a new saved playlist or a successor of the exact prior visible edition.</summary>
    /// <remarks>2026-11-30: Fence stale amendments and retain cross-origin ordering for FR-PEERSYNC-001#ac-committed-records.</remarks>
    private static Outcome<DirectPlaylistWrite> PlanDirectPlaylist(IDirectPeerRecordRepository repository, DirectPeerBaselineManifest manifest,
        PlaylistVersion? previous, string name, ImmutableArray<PlaylistEntry> entries)
    {
        if (!ValidLocalPlaylist(name, entries))
            return new Outcome<DirectPlaylistWrite>.Invalid([new("invalid-playlist-save")]);
        if (previous is null)
            return new Outcome<DirectPlaylistWrite>.Success(DirectPlaylistEdition(new(Guid.NewGuid(), 1), 1, name, entries));
        var effective = DirectPeerRecordJournal.ReadSelectedRecordInTransaction(repository, manifest, new(CatalogEntityKind.Playlist, previous.PlaylistId));
        if (effective.HasConflict)
            return new Outcome<DirectPlaylistWrite>.Conflict("direct-peer-record-review-required", effective.EditionCount);
        if (effective.Change?.Entity is not ReplicaPlaylist content || effective.EditionCount != previous.Revision)
            return new Outcome<DirectPlaylistWrite>.Conflict("stale-saved-playlist", effective.EditionCount);
        if (content.PlaylistRevision == long.MaxValue)
            return new Outcome<DirectPlaylistWrite>.Conflict("playlist-revision-exhausted", effective.EditionCount);
        var updated = previous with { Revision = previous.Revision + 1 };
        return new Outcome<DirectPlaylistWrite>.Success(DirectPlaylistEdition(updated, Math.Max(updated.Revision, content.PlaylistRevision + 1), name, entries));
    }

    private static DirectPlaylistWrite DirectPlaylistEdition(PlaylistVersion version, long bodyRevision, string name, ImmutableArray<PlaylistEntry> entries) =>
        new(version, new(CatalogEntityKind.Playlist, CatalogEntityOperation.Upsert, version.PlaylistId,
            new ReplicaPlaylist(name, bodyRevision, [.. entries.Select(entry =>
                new PlaylistEntryData(entry.EntryId, entry.TrackId, entry.AlbumContextId))])));

    /// <summary>Coalesces every reviewed save targeting one playlist into its final version and content.</summary>
    /// <remarks>2026-11-30: Keep a single published version for repeated stages for FR-LIBRARY-002#ac-batch-commit.</remarks>
    private Outcome<DirectPlaylistWrite> PlanDirectBatchPlaylist(IDirectPeerRecordRepository repository, DirectPeerBaselineManifest manifest,
        Dictionary<(bool Existing, Guid Id), (PlaylistVersion? Base, DirectPlaylistWrite Write)> playlists, LibraryBatchChange.Playlist staged)
    {
        var key = (staged.BasePlaylist is not null, staged.BasePlaylist?.PlaylistId ?? staged.DraftId);
        if (staged.QueueSource is { ExpectedRevisionPinned: false } || staged.QueueSource is not null && staged.BasePlaylist is null ||
            !ValidLocalPlaylist(staged.Name, staged.Entries))
            return new Outcome<DirectPlaylistWrite>.Invalid([new("invalid-playlist-save")]);
        if (!DesktopPlaylistOccurrencesResolve(manifest.LibraryId, repository.ReadBaseline(manifest.AgreementId)?.BoundCatalogId,
            staged.Entries))
            return new Outcome<DirectPlaylistWrite>.Invalid([new("playlist-album-context-unavailable")]);
        if (!playlists.TryGetValue(key, out var prior))
        {
            var prepared = PlanDirectPlaylist(repository, manifest, staged.BasePlaylist, staged.Name, staged.Entries);
            if (prepared is Outcome<DirectPlaylistWrite>.Success first)
                playlists.Add(key, (staged.BasePlaylist, first.Value));
            return prepared;
        }
        if (prior.Base != staged.BasePlaylist)
            return new Outcome<DirectPlaylistWrite>.Conflict("stale-saved-playlist", prior.Base?.Revision);
        var content = (ReplicaPlaylist)prior.Write.Change.Entity!;
        var final = DirectPlaylistEdition(prior.Write.Version, content.PlaylistRevision, staged.Name, staged.Entries);
        playlists[key] = (prior.Base, final);
        return new Outcome<DirectPlaylistWrite>.Success(final);
    }

    private sealed record DirectPlaylistWrite(PlaylistVersion Version, CatalogFeedChange Change);
}
