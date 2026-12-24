using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Persistence;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Chooses the locally authoritative playlist owner after a Registered native baseline is selected.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-full-replica and FR-PLAYER-001#ac-queue-autosave use one offline local effect and retain the unbaselined legacy Host route.</remarks>
internal sealed class RegisteredNativeCatalogPlaylists(LiteDbDesktopPlaylistStore store, Guid library, Guid origin,
    IPlaylistPublicationHost legacyPublisher, IPublishedPlaylistReader legacyReader, Func<RegisteredNativePlaylistScope, bool>? selectedInUi = null) :
    IPlaylistDraftReader, IWriteUnitOfWork<IPlaylistDraftWriteRepositories>, IPublishedPlaylistReader, IPlaylistPublicationHost,
    IQueuePlaylistSaveStore, IQueuePlaylistBatchStore, IPlaybackHistoryCheckpointStore
{
    public Task<Outcome<PlaylistDraft?>> ReadDraftAsync(Guid draft, CancellationToken token) =>
        WithOwner(scope => store.EditRegisteredPlaylistDraftAsync(scope, false,
            repositories => new Outcome<PlaylistDraft?>.Success(repositories.Drafts.Find(draft)), token), () => store.ReadDraftAsync(draft, token), token);

    public Task<Outcome<ImmutableArray<PendingPlaylistSave>>> ReadPendingDraftSavesAsync(Guid requested, CancellationToken token) =>
        requested == origin ? WithOwner(scope => store.ReadPendingRegisteredPlaylistDraftsAsync(scope, token),
            () => store.ReadPendingDraftSavesAsync(origin, token), token) : Denied<ImmutableArray<PendingPlaylistSave>>();

    public Task<Outcome<T>> ExecuteAsync<T>(Func<IPlaylistDraftWriteRepositories, Outcome<T>> write, CancellationToken token) =>
        WithOwner(scope => store.EditRegisteredPlaylistDraftAsync(scope, true, write, token), () => store.ExecuteAsync(write, token), token);

    public Task<Outcome<PublishedPlaylist>> ReadAsync(Guid playlist, CancellationToken token) =>
        WithOwner(scope => store.ReadRegisteredSavedPlaylistAsync(scope, playlist, token), () => legacyReader.ReadAsync(playlist, token), token);

    public Task<Outcome<PlaylistSavedReceipt>> SaveAsync(PendingPlaylistSave operation, RequestContext request, CancellationToken token) =>
        request.DirectCatalog is null && (request.OriginInstanceId is null || request.OriginInstanceId == origin) && operation.Key.OriginInstanceId == origin
            ? WithOwner(scope => store.PublishRegisteredNativePlaylistAsync(scope, operation, token), () => legacyPublisher.SaveAsync(operation, request, token), token)
            : Denied<PlaylistSavedReceipt>();

    public Task<Outcome<PlaybackCheckpoint?>> ReadCheckpointAsync(Guid session, CancellationToken token) =>
        WithOwner(scope => store.ReadRegisteredPlaylistCheckpointAsync(scope, session, token), () => store.ReadCheckpointAsync(session, token), token);

    public Task<Outcome<PlaybackCheckpoint>> SaveCheckpointAsync(PlaybackCheckpoint checkpoint, long revision, CancellationToken token) =>
        WithOwner(scope => store.SaveRegisteredPlaylistCheckpointAsync(scope, checkpoint, revision, token),
            () => checkpoint.PlaylistBacking?.RegisteredCatalog is null ? store.SaveCheckpointAsync(checkpoint, revision, token) : Denied<PlaybackCheckpoint>(), token);

    /// <summary>Preserves the owning store's atomic playback checkpoint and listening history boundary.</summary>
    public Task<Outcome<PlaybackCheckpoint>> SaveCheckpointWithPlayAsync(PlaybackCheckpoint checkpoint, long expectedRevision,
        LibraryRecordScope scope, RecordPlay play, CancellationToken token) =>
        store.SaveCheckpointWithPlayAsync(checkpoint, expectedRevision, scope, play, token);

    public Task<Outcome<PlaybackCheckpoint>> StageQueueSaveAsync(PlaybackCheckpoint checkpoint, long revision, PendingPlaylistSave operation, CancellationToken token) =>
        WithOwner(scope => store.StageRegisteredPlaylistQueueAsync(scope, checkpoint, revision, operation, token),
            () => store.StageQueueSaveAsync(checkpoint, revision, operation, token), token);

    public Task<Outcome<PendingPlaylistSave?>> ReadQueueSaveAsync(OperationKey key, CancellationToken token) =>
        key.OriginInstanceId == origin ? WithOwner(scope => store.ReadRegisteredPlaylistQueueSaveAsync(scope, key, token),
            () => store.ReadQueueSaveAsync(key, token), token) : Denied<PendingPlaylistSave?>();

    public Task<Outcome<ImmutableArray<PendingPlaylistSave>>> ReadPendingQueueSavesAsync(Guid session, CancellationToken token) =>
        WithOwner(scope => store.ReadPendingRegisteredPlaylistQueueAsync(scope, session, token), () => store.ReadPendingQueueSavesAsync(session, token), token);

    public Task<Outcome<PendingPlaylistSave>> RecordQueueSaveAsync(PendingPlaylistSave operation, CancellationToken token) =>
        operation.Key.OriginInstanceId == origin ? WithOwner(scope => store.RecordRegisteredPlaylistQueueSaveAsync(scope, operation, token),
            () => store.RecordQueueSaveAsync(operation, token), token) : Denied<PendingPlaylistSave>();

    public Task<Outcome<LibraryBatchStageReceipt>> StageQueueBatchSaveAsync(PlaybackCheckpoint checkpoint, long revision,
        Func<ILibraryBatchRepository, Outcome<LibraryBatchStageReceipt>> stage, CancellationToken token) =>
        WithOwner(scope => store.StageRegisteredPlaylistQueueBatchAsync(scope, checkpoint, revision, stage, token),
            () => ((IQueuePlaylistBatchStore)store).StageQueueBatchSaveAsync(checkpoint, revision, stage, token), token);

    private async Task<Outcome<T>> WithOwner<T>(Func<RegisteredNativePlaylistScope, Task<Outcome<T>>> native,
        Func<Task<Outcome<T>>> legacy, CancellationToken token)
    {
        var selected = await store.ReadSelectedRegisteredPlaylistScopeAsync(library, origin, token).ConfigureAwait(false);
        if (selected is not Outcome<RegisteredNativePlaylistScope?>.Success { Value: var owner })
            return selected switch
            {
                Outcome<RegisteredNativePlaylistScope?>.Cancelled => new Outcome<T>.Cancelled(),
                Outcome<RegisteredNativePlaylistScope?>.Conflict conflict => new Outcome<T>.Conflict(conflict.Code, conflict.ActualRevision),
                Outcome<RegisteredNativePlaylistScope?>.Invalid invalid => new Outcome<T>.Invalid(invalid.Issues),
                Outcome<RegisteredNativePlaylistScope?>.DependencyFailure failure => new Outcome<T>.DependencyFailure(failure.Code, failure.Retryable),
                _ => throw new InvalidOperationException("Unexpected Registered playlist selection result.")
            };
        if (owner is not { } scope)
            return await legacy().ConfigureAwait(false);
        return selectedInUi?.Invoke(scope) != false ? await native(scope).ConfigureAwait(false) : await Denied<T>().ConfigureAwait(false);
    }

    private static Task<Outcome<T>> Denied<T>() =>
        Task.FromResult<Outcome<T>>(new Outcome<T>.Conflict("registered-native-playlist-scope-changed", null));
}

public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Loads the exact selected Registered playlist owner from the durable baseline approval.</summary>
    internal Task<Outcome<RegisteredNativePlaylistScope?>> ReadSelectedRegisteredPlaylistScopeAsync(Guid library, Guid origin, CancellationToken token) =>
        OnLaneAsync(() => ReadSelectedRegisteredPlaylistScope(library, origin), token);

    private Outcome<RegisteredNativePlaylistScope?> ReadSelectedRegisteredPlaylistScope(Guid library, Guid origin)
    {
        var selected = ReadSelectedRegisteredNativeReplica(library, origin);
        if (selected is not Outcome<SelectedRegisteredNativeReplica?>.Success { Value: var owner })
            return NativeBaselineFailure<SelectedRegisteredNativeReplica?, RegisteredNativePlaylistScope?>(selected);
        if (owner is null)
            return new Outcome<RegisteredNativePlaylistScope?>.Success(null);
        var job = PendingRecords().FindById(OperationId(new(origin, owner.SnapshotId)));
        if (job is not null && job["IntentDigest"].IsString && job["Payload"].IsDocument)
        {
            var scope = new RegisteredNativePlaylistScope(library, owner.AgreementId, owner.SnapshotId, owner.Binding.LocalCatalogId,
                origin, job["Payload"].AsDocument["AgreementRevision"].AsInt64, job["IntentDigest"].AsString);
            if (scope.IsValid())
                return new Outcome<RegisteredNativePlaylistScope?>.Success(scope);
        }
        return RegisteredPlaylistDenied<RegisteredNativePlaylistScope?>();
    }

    private Task<Outcome<T>> WithRegisteredPlaylistOwner<T>(RegisteredNativePlaylistScope scope, bool writable,
        Func<RegisteredNativeEditAuthority?, Outcome<T>> use, CancellationToken token) =>
        OnLaneAsync(() => Transact(() =>
        {
            var selected = ReadSelectedRegisteredPlaylistScope(scope.LibraryId, scope.OriginInstanceId);
            if (selected is not Outcome<RegisteredNativePlaylistScope?>.Success { Value: var active } || active != scope)
                return RegisteredPlaylistDenied<T>();
            if (!writable)
                return use(null);
            var authority = ReadRegisteredNativeEditAuthority(scope.LibraryId, scope.OriginInstanceId);
            return authority is Outcome<RegisteredNativeEditAuthority?>.Success { Value: { } edit } && RegisteredPlaylistScope(edit) == scope
                ? use(edit) : RegisteredPlaylistDenied<T>();
        }, token), token);

    private static RegisteredNativePlaylistScope RegisteredPlaylistScope(RegisteredNativeEditAuthority authority) =>
        new(authority.Binding.LibraryId, authority.Access.Enrollment.AgreementId, authority.Access.SnapshotId, authority.Binding.LocalCatalogId,
            authority.Recipient, authority.Access.Enrollment.AgreementRevision, authority.Access.Enrollment.ScopeDigest);

    private static Outcome<T> RegisteredPlaylistDenied<T>() =>
        new Outcome<T>.Conflict("registered-native-playlist-scope-changed", null);

    internal Task<Outcome<T>> EditRegisteredPlaylistDraftAsync<T>(RegisteredNativePlaylistScope scope, bool write,
        Func<IPlaylistDraftWriteRepositories, Outcome<T>> edit, CancellationToken token) =>
        WithRegisteredPlaylistOwner(scope, write, _ => WithRegisteredPlaylistRepositories(scope, edit), token);

    private T WithRegisteredPlaylistRepositories<T>(RegisteredNativePlaylistScope scope, Func<IPlaylistDraftWriteRepositories, T> action) =>
        WithPlaylistRepositories(null, action, new(scope.LibraryId, scope.LocalCatalogId), scope);

    internal Task<Outcome<ImmutableArray<PendingPlaylistSave>>> ReadPendingRegisteredPlaylistDraftsAsync(
        RegisteredNativePlaylistScope scope, CancellationToken token) =>
        WithRegisteredPlaylistOwner(scope, false, _ => new Outcome<ImmutableArray<PendingPlaylistSave>>.Success(
            ReadNamedDraftSaves(scope.OriginInstanceId, null, scope)), token);

    internal Task<Outcome<PublishedPlaylist>> ReadRegisteredSavedPlaylistAsync(RegisteredNativePlaylistScope scope, Guid playlist, CancellationToken token) =>
        WithRegisteredPlaylistOwner<PublishedPlaylist>(scope, false, _ =>
        {
            var edition = ReadNativePlaylistEdition(scope.LibraryId, playlist);
            return edition is not null && ValidLocalPlaylist(edition.Name, edition.Entries) && RegisteredOccurrencesResolve(scope, edition.Entries)
                ? new Outcome<PublishedPlaylist>.Success(edition with { RegisteredCatalog = scope })
                : new Outcome<PublishedPlaylist>.Invalid([new("playlist-not-found")]);
        }, token);

    internal Task<Outcome<PlaylistSavedReceipt>> PublishRegisteredNativePlaylistAsync(RegisteredNativePlaylistScope scope, PendingPlaylistSave submitted,
        CancellationToken token) => WithRegisteredPlaylistOwner(scope, true, authority => WithRegisteredPlaylistRepositories(scope, repositories =>
        {
            var staged = submitted.QueueSource is null ? repositories.Operations.Find(submitted.Key) :
                FindOperation(PendingRecords(), submitted.Key, registered: scope);
            if (submitted.Key.OriginInstanceId != scope.OriginInstanceId || staged is null ||
                staged.DraftId != submitted.DraftId || staged.DraftRevision != submitted.DraftRevision || staged.BasePlaylist != submitted.BasePlaylist ||
                staged.QueueSource != submitted.QueueSource || staged.Name != submitted.Name || !staged.Entries.SequenceEqual(submitted.Entries))
                return new Outcome<PlaylistSavedReceipt>.Conflict("operation-intent-mismatch", null);
            if (staged.Receipt is { } prior)
                return new Outcome<PlaylistSavedReceipt>.Success(prior);
            if (staged.Status != PendingPlaylistSaveStatus.Pending || staged.QueueSource is { ExpectedRevisionPinned: false } ||
                staged.QueueSource is not null && staged.BasePlaylist is null)
                return new Outcome<PlaylistSavedReceipt>.Invalid([new("invalid-playlist-save")]);

            var planned = PlanRegisteredLocalPlaylist(scope, staged.BasePlaylist, staged.Name, staged.Entries);
            if (planned is not Outcome<RegisteredNativePlaylistChange>.Success { Value: var change })
                return NativeBaselineFailure<RegisteredNativePlaylistChange, PlaylistSavedReceipt>(planned);
            var published = CommitRegisteredLocalPlaylists(authority!, staged.Key.OperationId, [change]);
            if (published is not Outcome<long>.Success { Value: var revision })
                return NativeBaselineFailure<long, PlaylistSavedReceipt>(published);
            var receipt = new PlaylistSavedReceipt(staged.DraftId, change.Accepted.PlaylistId, change.Accepted.Revision,
                QueueSessionId: staged.QueueSource?.SessionId) { FeedRevision = revision };
            if (staged.QueueSource is null)
                return PlaylistWorkspaceHandlers.CompleteNamedSave(repositories, staged, receipt);
            var recorded = RecordQueueSave(staged with { Status = PendingPlaylistSaveStatus.Accepted, Receipt = receipt }, registered: scope);
            return recorded is Outcome<PendingPlaylistSave>.Success ? new Outcome<PlaylistSavedReceipt>.Success(receipt)
                : NativeBaselineFailure<PendingPlaylistSave, PlaylistSavedReceipt>(recorded);
        }), token);

    private Outcome<RegisteredNativePlaylistChange> PlanRegisteredLocalPlaylist(RegisteredNativePlaylistScope scope, PlaylistVersion? expected,
        string name, ImmutableArray<PlaylistEntry> entries, Guid? allocatedPlaylist = null)
    {
        if (!ValidLocalPlaylist(name, entries) || !RegisteredOccurrencesResolve(scope, entries))
            return new Outcome<RegisteredNativePlaylistChange>.Invalid([new("native-playlist-occurrence-unavailable")]);
        var playlist = expected?.PlaylistId ?? allocatedPlaylist ?? Guid.NewGuid();
        var previous = ReadNativePlaylistEdition(scope.LibraryId, playlist);
        if (previous?.Version != expected || expected?.Revision == long.MaxValue)
            return new Outcome<RegisteredNativePlaylistChange>.Conflict("stale-saved-playlist", previous?.Version.Revision);
        var accepted = new RegisteredNativePlaylistEdition(playlist, (expected?.Revision ?? 0) + 1, name,
            [.. entries.Select(entry => new PlaylistEntryData(entry.EntryId, entry.TrackId, entry.AlbumContextId))]);
        return new Outcome<RegisteredNativePlaylistChange>.Success(new(accepted,
            previous is null ? null : RegisteredNativePlaylistProtocol.Digest(ToRegisteredPlaylistEdition(previous))));
    }

    private static RegisteredNativePlaylistEdition ToRegisteredPlaylistEdition(PublishedPlaylist playlist) =>
        new(playlist.Version.PlaylistId, playlist.Version.Revision, playlist.Name,
            [.. playlist.Entries.Select(entry => new PlaylistEntryData(entry.EntryId, entry.TrackId, entry.AlbumContextId))]);

    private bool RegisteredOccurrencesResolve(RegisteredNativePlaylistScope scope, ImmutableArray<PlaylistEntry> entries)
    {
        var keys = database.GetCollection<BsonDocument>(NativeEntityKeys);
        HashSet<Guid>? retired = null;
        return entries.All(entry => (HasKey(NativeEntityKind.Item, entry.TrackId) ||
                (retired ??= ReadInheritedRetiredPlaylistReferences(database, scope.LibraryId, scope.LocalCatalogId)).Contains(entry.TrackId)) &&
            (entry.AlbumContextId is not { } album || HasKey(NativeEntityKind.Album, album)));

        bool HasKey(NativeEntityKind kind, Guid stable) =>
            keys.FindById(NativeEntityKeyId(scope.LibraryId, kind, stable)) is { } row && ReadNativeKey(row)?.LocalCatalogId == scope.LocalCatalogId;
    }
}
