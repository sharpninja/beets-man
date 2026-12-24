using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Persistence;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Binds ordinary playlist and queue operations to one selected complete Direct native catalog.</summary>
/// <remarks>2026-12-05: FR-PLAYER-001#ac-queue-autosave and FR-LIBRARYREPLICA-001#ac-local-review share one scoped local publication owner.</remarks>
internal sealed class DirectNativeCatalogPlaylists(LiteDbDesktopPlaylistStore store, LibraryBatchScope scope) :
    IPlaylistDraftReader, IWriteUnitOfWork<IPlaylistDraftWriteRepositories>, IPublishedPlaylistReader, IPlaylistPublicationHost,
    IQueuePlaylistSaveStore, IQueuePlaylistBatchStore
{
    private DirectPeerCatalogTarget Target => scope.NativeDirectCatalog!.Value;

    public Task<Outcome<PlaylistDraft?>> ReadDraftAsync(Guid draft, CancellationToken token) =>
        ExecuteAsync(repositories => new Outcome<PlaylistDraft?>.Success(repositories.Drafts.Find(draft)), token, writable: false);

    public Task<Outcome<ImmutableArray<PendingPlaylistSave>>> ReadPendingDraftSavesAsync(Guid origin, CancellationToken token) =>
        store.ReadPendingDirectNativePlaylistsAsync(scope, origin, token);

    public Task<Outcome<TResult>> ExecuteAsync<TResult>(Func<IPlaylistDraftWriteRepositories, Outcome<TResult>> write, CancellationToken token) =>
        ExecuteAsync(write, token, writable: true);

    private Task<Outcome<TResult>> ExecuteAsync<TResult>(Func<IPlaylistDraftWriteRepositories, Outcome<TResult>> write,
        CancellationToken token, bool writable) => store.EditDirectNativePlaylistDraftAsync(scope, writable, write, token);

    public Task<Outcome<PublishedPlaylist>> ReadAsync(Guid playlist, CancellationToken token) =>
        store.ReadPublishedDirectNativePlaylistAsync(scope, playlist, token);

    public Task<Outcome<PlaylistSavedReceipt>> SaveAsync(PendingPlaylistSave operation, RequestContext request, CancellationToken token) =>
        request.DirectCatalog == Target && request.OriginInstanceId == scope.OriginInstanceId && operation.Key.OriginInstanceId == scope.OriginInstanceId
            ? store.PublishDirectNativePlaylistAsync(scope, operation, token)
            : Task.FromResult<Outcome<PlaylistSavedReceipt>>(new Outcome<PlaylistSavedReceipt>.Invalid([new("playlist-origin-mismatch")]));

    public Task<Outcome<PlaybackCheckpoint?>> ReadCheckpointAsync(Guid session, CancellationToken token) =>
        store.ReadDirectNativeQueueCheckpointAsync(scope, session, token);

    public Task<Outcome<PlaybackCheckpoint>> SaveCheckpointAsync(PlaybackCheckpoint checkpoint, long revision, CancellationToken token) =>
        store.SaveDirectNativeQueueCheckpointAsync(scope, checkpoint, revision, token);

    public Task<Outcome<PlaybackCheckpoint>> StageQueueSaveAsync(PlaybackCheckpoint checkpoint, long revision,
        PendingPlaylistSave operation, CancellationToken token) => store.StageDirectNativeQueueSaveAsync(scope, checkpoint, revision, operation, token);

    public Task<Outcome<PendingPlaylistSave?>> ReadQueueSaveAsync(OperationKey key, CancellationToken token) =>
        store.ReadDirectNativeQueueSaveAsync(scope, key, token);

    public Task<Outcome<ImmutableArray<PendingPlaylistSave>>> ReadPendingQueueSavesAsync(Guid session, CancellationToken token) =>
        store.ReadPendingDirectNativeQueueSavesAsync(scope, session, token);

    public Task<Outcome<PendingPlaylistSave>> RecordQueueSaveAsync(PendingPlaylistSave operation, CancellationToken token) =>
        store.RecordDirectNativeQueueSaveAsync(scope, operation, token);

    public Task<Outcome<LibraryBatchStageReceipt>> StageQueueBatchSaveAsync(PlaybackCheckpoint checkpoint, long revision,
        Func<ILibraryBatchRepository, Outcome<LibraryBatchStageReceipt>> stage, CancellationToken token) =>
        store.StageDirectNativeQueueBatchSaveAsync(scope, checkpoint, revision, stage, token);
}

public sealed partial class LiteDbDesktopPlaylistStore
{
    private Task<Outcome<TResult>> UseDirectNativePlaylistsAsync<TResult>(LibraryBatchScope scope, bool writable,
        Func<SelectedDirectNativeCatalog, DirectPeerAgreementState, Outcome<TResult>> use, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<TResult>(repository =>
        {
            var authorized = ResolveDirectNativePlaylistOwner(repository, scope, writable, token);
            return authorized is Outcome<NativeDirectPlaylistOwner>.Success { Value: var owner }
                ? use(owner.Selection, owner.Agreement) : DirectCatalogFailure<NativeDirectPlaylistOwner, TResult>(authorized);
        }, token), token);

    private Outcome<NativeDirectPlaylistOwner> ResolveDirectNativePlaylistOwner(DirectPeerAgreements repository,
        LibraryBatchScope scope, bool writable, CancellationToken token)
    {
        if (!scope.IsDirectPeer || scope.NativeDirectCatalog is not { } target)
            return NativePlaylistDenied<NativeDirectPlaylistOwner>();
        var checkedOwner = ResolveDirectNativeCatalog(repository, target, writable, token);
        if (checkedOwner is not Outcome<SelectedDirectNativeCatalog?>.Success { Value: var selected })
            return DirectCatalogFailure<SelectedDirectNativeCatalog?, NativeDirectPlaylistOwner>(checkedOwner);
        if (selected is null || selected.Binding.LibraryId != scope.LibraryId || selected.LocalInstanceId != scope.OriginInstanceId ||
            repository.Find(target.AgreementId) is not { } agreement ||
            !agreement.Transcript.Terms.RecordKinds.HasFlag(DirectPeerRecordKinds.Playlist))
            return NativePlaylistDenied<NativeDirectPlaylistOwner>();
        var direction = selected.LocalInstanceId == agreement.Transcript.Initiator.InstanceId
            ? DirectPeerDirections.InitiatorToResponder : DirectPeerDirections.ResponderToInitiator;
        return !writable || agreement.Transcript.Terms.RecordDirections.HasFlag(direction)
            ? new Outcome<NativeDirectPlaylistOwner>.Success(new(selected, agreement)) : NativePlaylistDenied<NativeDirectPlaylistOwner>();
    }

    /// <summary>Finds interrupted native saves using the actual signed Direct instance and its verified local catalog.</summary>
    internal Task<Outcome<ImmutableArray<(DirectPeerCatalogTarget Target, SelectedDirectNativeCatalog Owner)>>> FindNativeDirectPlaylistRecoveryAsync(
        Guid session, CancellationToken token) => OnLaneAsync(() =>
        TransactPeerAgreement<ImmutableArray<(DirectPeerCatalogTarget, SelectedDirectNativeCatalog)>>(repository =>
        {
            var targets = ImmutableArray.CreateBuilder<(DirectPeerCatalogTarget, SelectedDirectNativeCatalog)>();
            foreach (var agreement in repository.List().Where(item => item.IsActive && item.Transcript.Terms.IsCompleteNativeReplica))
            {
                token.ThrowIfCancellationRequested();
                var library = agreement.Transcript.Terms.LibraryId;
                var id = agreement.Transcript.ProposalId;
                var binding = database.GetCollection<BsonDocument>(NativeReplicaBindings).FindById(NativeReplicaEnrollmentId(library, id));
                if (binding is null || !binding["LocalCatalogId"].IsGuid) continue;
                var target = new DirectPeerCatalogTarget(id, binding["LocalCatalogId"].AsGuid);
                if (ResolveDirectNativeCatalog(repository, target, true, token) is not Outcome<SelectedDirectNativeCatalog?>.Success { Value: { } owner })
                    continue;
                var scope = new LibraryBatchScope(library, owner.LocalInstanceId) { IsDirectPeer = true, NativeDirectCatalog = target };
                if (ResolveDirectNativePlaylistOwner(repository, scope, true, token) is Outcome<NativeDirectPlaylistOwner>.Success &&
                    (!ReadNamedDraftSaves(owner.LocalInstanceId, id).IsEmpty ||
                        ReadQueueSaves(session, id).Any(operation => operation.Key.OriginInstanceId == owner.LocalInstanceId)))
                    targets.Add((target, owner));
            }
            return new Outcome<ImmutableArray<(DirectPeerCatalogTarget, SelectedDirectNativeCatalog)>>.Success(targets.ToImmutable());
        }, token), token);

    internal Task<Outcome<TResult>> EditDirectNativePlaylistDraftAsync<TResult>(LibraryBatchScope scope, bool writable,
        Func<IPlaylistDraftWriteRepositories, Outcome<TResult>> write, CancellationToken token) =>
        UseDirectNativePlaylistsAsync(scope, writable, (owner, _) =>
            WithPlaylistRepositories(scope.NativeDirectCatalog!.Value.AgreementId, write, DraftScope(owner)), token);

    internal Task<Outcome<PublishedPlaylist>> ReadPublishedDirectNativePlaylistAsync(LibraryBatchScope scope, Guid playlist, CancellationToken token) =>
        UseDirectNativePlaylistsAsync<PublishedPlaylist>(scope, false, (owner, _) =>
        {
            if (ReadLocalPlaylist(owner.Binding.LibraryId, playlist) is not { } row)
                return new Outcome<PublishedPlaylist>.Invalid([new("playlist-not-found")]);
            if (!row["Entries"].IsArray || !row["Name"].IsString)
                return new Outcome<PublishedPlaylist>.DependencyFailure("native-playlist-record-unavailable", false);
            var entries = ReadEntries(row["Entries"].AsArray);
            return ValidLocalPlaylist(row["Name"].AsString, entries) && row["PlaylistRevision"].IsInt64 && row["PlaylistRevision"].AsInt64 > 0 &&
                NativePlaylistOccurrencesResolve(owner, entries)
                ? new Outcome<PublishedPlaylist>.Success(new(new(playlist, row["PlaylistRevision"].AsInt64), row["Name"].AsString, entries))
                : new Outcome<PublishedPlaylist>.DependencyFailure("native-playlist-record-unavailable", false);
        }, token);

    internal Task<Outcome<ImmutableArray<PendingPlaylistSave>>> ReadPendingDirectNativePlaylistsAsync(LibraryBatchScope scope, Guid origin,
        CancellationToken token) => UseDirectNativePlaylistsAsync<ImmutableArray<PendingPlaylistSave>>(scope, false, (_, _) =>
        origin == scope.OriginInstanceId ? new Outcome<ImmutableArray<PendingPlaylistSave>>.Success(
            ReadNamedDraftSaves(origin, scope.NativeDirectCatalog!.Value.AgreementId)) : NativePlaylistDenied<ImmutableArray<PendingPlaylistSave>>(), token);

    internal Task<Outcome<PlaylistSavedReceipt>> PublishDirectNativePlaylistAsync(LibraryBatchScope scope, PendingPlaylistSave submitted,
        CancellationToken token) => UseDirectNativePlaylistsAsync<PlaylistSavedReceipt>(scope, true, (owner, agreement) =>
    {
        var target = scope.NativeDirectCatalog!.Value;
        return WithPlaylistRepositories(target.AgreementId, repositories =>
        {
            var staged = repositories.Operations.Find(submitted.Key);
            if (submitted.Key.OriginInstanceId != scope.OriginInstanceId || staged is null ||
                staged.DraftId != submitted.DraftId || staged.DraftRevision != submitted.DraftRevision || staged.BasePlaylist != submitted.BasePlaylist ||
                staged.QueueSource != submitted.QueueSource || !string.Equals(staged.Name, submitted.Name, StringComparison.Ordinal) ||
                !staged.Entries.SequenceEqual(submitted.Entries))
                return new Outcome<PlaylistSavedReceipt>.Conflict("operation-intent-mismatch", null);
            if (staged.Receipt is { } known) return new Outcome<PlaylistSavedReceipt>.Success(known);
            if (staged.Status != PendingPlaylistSaveStatus.Pending || staged.QueueSource is { ExpectedRevisionPinned: false } ||
                staged.QueueSource is not null && staged.BasePlaylist is null)
                return new Outcome<PlaylistSavedReceipt>.Invalid([new("invalid-playlist-save")]);

            var prepared = PlanNativeDirectPlaylist(owner, staged.BasePlaylist, staged.Name, staged.Entries, null);
            if (prepared is not Outcome<NativeDirectPlaylistPublication>.Success { Value: var planned })
                return DirectCatalogFailure<NativeDirectPlaylistPublication, PlaylistSavedReceipt>(prepared);
            var revision = AdvanceLocalCatalogRevision(scope.LibraryId, planned.BaseSourceRevision);
            var effect = ApplyNativeDirectPlaylist(owner, agreement, staged.Key.OperationId, revision, planned);
            if (effect is not Outcome<bool>.Success) return DirectCatalogFailure<bool, PlaylistSavedReceipt>(effect);

            var receipt = new PlaylistSavedReceipt(staged.DraftId, planned.Version.PlaylistId, planned.Version.Revision,
                QueueSessionId: staged.QueueSource?.SessionId) { FeedRevision = revision };
            if (staged.QueueSource is null) return PlaylistWorkspaceHandlers.CompleteNamedSave(repositories, staged, receipt);
            var saved = RecordQueueSave(staged with { Status = PendingPlaylistSaveStatus.Accepted, Receipt = receipt }, target.AgreementId);
            return saved is Outcome<PendingPlaylistSave>.Success ? new Outcome<PlaylistSavedReceipt>.Success(receipt)
                : DirectCatalogFailure<PendingPlaylistSave, PlaylistSavedReceipt>(saved);
        }, DraftScope(owner));
    }, token);

    private Outcome<NativeDirectPlaylistPublication> PlanNativeDirectPlaylist(SelectedDirectNativeCatalog owner, PlaylistVersion? expected,
        string name, ImmutableArray<PlaylistEntry> entries, Guid? allocatedPlaylist)
    {
        if (!ValidLocalPlaylist(name, entries) || !NativePlaylistOccurrencesResolve(owner, entries))
            return new Outcome<NativeDirectPlaylistPublication>.Invalid([new("native-playlist-occurrence-unavailable")]);
        var id = expected?.PlaylistId ?? allocatedPlaylist ?? Guid.NewGuid();
        var previous = ReadLocalPlaylist(owner.Binding.LibraryId, id);
        var current = previous?["PlaylistRevision"].AsInt64;
        if (current != expected?.Revision || current == long.MaxValue)
            return new Outcome<NativeDirectPlaylistPublication>.Conflict("stale-saved-playlist", current);
        return new Outcome<NativeDirectPlaylistPublication>.Success(new(new(id, (current ?? 0) + 1), expected,
            previous?["SourceRevision"].AsInt64 ?? 0, name, entries));
    }

    private bool NativePlaylistOccurrencesResolve(SelectedDirectNativeCatalog owner, ImmutableArray<PlaylistEntry> entries)
    {
        var library = owner.Binding.LibraryId;
        var catalog = owner.Binding.LocalCatalogId;
        var keys = database.GetCollection<BsonDocument>(NativeEntityKeys);
        HashSet<Guid>? retired = null;
        return entries.All(entry => (MatchesNativeKey(NativeEntityKind.Item, entry.TrackId) ||
                (retired ??= ReadInheritedRetiredPlaylistReferences(database, library, catalog)).Contains(entry.TrackId)) &&
            (entry.AlbumContextId is not { } album || MatchesNativeKey(NativeEntityKind.Album, album)));

        bool MatchesNativeKey(NativeEntityKind kind, Guid stable) =>
            keys.FindById(NativeEntityKeyId(library, kind, stable)) is { } row &&
            ReadNativeKey(row) is { } mapped && mapped.LocalCatalogId == catalog;
    }

    private static PlaylistDraftCatalogScope DraftScope(SelectedDirectNativeCatalog owner) => new(owner.Binding.LibraryId, owner.Binding.LocalCatalogId);
    private static Outcome<T> NativePlaylistDenied<T>() => new Outcome<T>.Invalid([new("native-playlist-catalog-unavailable")]);
    private sealed record NativeDirectPlaylistOwner(SelectedDirectNativeCatalog Selection, DirectPeerAgreementState Agreement);
    private sealed record NativeDirectPlaylistPublication(PlaylistVersion Version, PlaylistVersion? Before, long BaseSourceRevision,
        string Name, ImmutableArray<PlaylistEntry> Entries);
}
