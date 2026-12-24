using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Publishes standalone playlist saves through the same port used for hosted saves.</summary>
/// <remarks>2026-11-30: Commit saved playlists and queue auto-save for FR-PEERSYNC-001#ac-committed-records and FR-PLAYER-001#ac-queue-autosave.</remarks>
internal sealed class StandalonePlaylistPublication(LiteDbDesktopPlaylistStore store, LibraryBatchScope scope) : IPlaylistPublicationHost
{
    /// <inheritdoc />
    public Task<Outcome<PlaylistSavedReceipt>> SaveAsync(PendingPlaylistSave operation, RequestContext request, CancellationToken cancellationToken) =>
        operation.Key.OriginInstanceId != scope.OriginInstanceId || request.OriginInstanceId is { } origin && origin != scope.OriginInstanceId
            ? Task.FromResult<Outcome<PlaylistSavedReceipt>>(new Outcome<PlaylistSavedReceipt>.Invalid([new("playlist-origin-mismatch")]))
            : store.PublishStandalonePlaylistAsync(scope.LibraryId, operation, cancellationToken);
}

public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Commits the playlist, peer journal entry and operation receipt together on the local write lane.</summary>
    /// <param name="library">The standalone library owning the saved playlist.</param>
    /// <param name="operation">A previously staged named or pinned queue save.</param>
    /// <param name="token">Cancels the operation before commit.</param>
    /// <returns>The durable playlist receipt, or a failure leaving the local catalog unchanged.</returns>
    /// <remarks>2026-11-30: Use the existing operation and draft records for FR-RECORDS-001#ac-offline and FR-PEERSYNC-001#ac-committed-records.</remarks>
    internal Task<Outcome<PlaylistSavedReceipt>> PublishStandalonePlaylistAsync(Guid library, PendingPlaylistSave operation, CancellationToken token) =>
        OnLaneAsync(() => Transact<PlaylistSavedReceipt>(repositories =>
        {
            if (repositories.Operations.Find(operation.Key) is not { } staged || staged.DraftId != operation.DraftId ||
                staged.DraftRevision != operation.DraftRevision || staged.BasePlaylist != operation.BasePlaylist || staged.QueueSource != operation.QueueSource ||
                !string.Equals(staged.Name, operation.Name, StringComparison.Ordinal) || !staged.Entries.SequenceEqual(operation.Entries) ||
                staged.ResolutionLibraryId is { } stagedLibrary && stagedLibrary != library)
                return new Outcome<PlaylistSavedReceipt>.Conflict("operation-intent-mismatch", null);
            if (staged.Receipt is { } recorded)
                return new Outcome<PlaylistSavedReceipt>.Success(recorded);
            if (staged.Status != PendingPlaylistSaveStatus.Pending)
                return new Outcome<PlaylistSavedReceipt>.Conflict("playlist-operation-state-changed", null);
            if (!ValidLocalPlaylist(staged.Name, staged.Entries) || staged.QueueSource is { ExpectedRevisionPinned: false })
                return new Outcome<PlaylistSavedReceipt>.Invalid([new("invalid-playlist-save")]);

            var current = staged.BasePlaylist is { } backing ? ReadLocalPlaylist(library, backing.PlaylistId) : null;
            if (staged.BasePlaylist is { } expected && expected.Revision != current?["PlaylistRevision"].AsInt64)
                return new Outcome<PlaylistSavedReceipt>.Conflict("stale-saved-playlist", current?["PlaylistRevision"].AsInt64);

            var version = new PlaylistVersion(staged.BasePlaylist?.PlaylistId ?? Guid.NewGuid(), checked((staged.BasePlaylist?.Revision ?? 0) + 1));
            var revision = AdvanceLocalCatalogRevision(library, current?["SourceRevision"].AsInt64 ?? 0);
            if (WriteLocalPlaylist<PlaylistSavedReceipt>(library, staged.Key.OperationId, revision, version, staged.Name, staged.Entries) is { } failure)
                return failure;
            var receipt = new PlaylistSavedReceipt(staged.DraftId, version.PlaylistId, version.Revision, QueueSessionId: staged.QueueSource?.SessionId)
                { FeedRevision = revision };
            if (staged.QueueSource is null)
                return PlaylistWorkspaceHandlers.CompleteNamedSave(repositories, staged, receipt);

            var recordedQueue = RecordQueueSave(staged with { Status = PendingPlaylistSaveStatus.Accepted, Receipt = receipt });
            return recordedQueue switch
            {
                Outcome<PendingPlaylistSave>.Success => new Outcome<PlaylistSavedReceipt>.Success(receipt),
                Outcome<PendingPlaylistSave>.Invalid invalid => new Outcome<PlaylistSavedReceipt>.Invalid(invalid.Issues),
                Outcome<PendingPlaylistSave>.Conflict conflict => new Outcome<PlaylistSavedReceipt>.Conflict(conflict.Code, conflict.ActualRevision),
                _ => new Outcome<PlaylistSavedReceipt>.DependencyFailure("queue-save-local-receipt-unavailable", true)
            };
        }, token), token);

    /// <summary>Reads the committed playlist version from the owning standalone catalog.</summary>
    /// <remarks>2026-11-30: Check the exact saved version before publication for FR-LIBRARY-002#ac-batch-commit.</remarks>
    private BsonDocument? ReadLocalPlaylist(Guid library, Guid id) =>
        CatalogProjectionTable(CatalogEntityKind.Playlist).FindById(id) is { } row && row["LibraryId"].IsGuid && row["LibraryId"].AsGuid == library
            ? row : null;

    /// <summary>Checks the ordered playlist payload while allowing repeated tracks with distinct occurrence identities.</summary>
    /// <remarks>2026-11-30: Preserve shared playlist occurrence identities for FR-PEERSYNC-001#ac-committed-records.</remarks>
    private static bool ValidLocalPlaylist(string name, ImmutableArray<PlaylistEntry> entries) =>
        !string.IsNullOrWhiteSpace(name) && !entries.IsDefault &&
        entries.All(entry => entry is not null && entry.EntryId != Guid.Empty && entry.TrackId != Guid.Empty &&
            entry.AlbumContextId != Guid.Empty) &&
        entries.Select(entry => entry.EntryId).Distinct().Count() == entries.Length;

    /// <summary>Applies a committed playlist version and appends it to its approved direct sync stream.</summary>
    /// <remarks>2026-11-30: Keep local and peer playlist projections together for FR-PEERSYNC-001#ac-committed-records.</remarks>
    private Outcome<T>? WriteLocalPlaylist<T>(Guid library, Guid operation, long catalogRevision, PlaylistVersion version,
        string name, ImmutableArray<PlaylistEntry> entries)
    {
        if (!DesktopPlaylistOccurrencesResolve(library, null, entries))
            return new Outcome<T>.Invalid([new("playlist-album-context-unavailable")]);
        var change = new CatalogFeedChange(CatalogEntityKind.Playlist, CatalogEntityOperation.Upsert, version.PlaylistId,
            new ReplicaPlaylist(name, version.Revision, [.. entries.Select(entry =>
                new PlaylistEntryData(entry.EntryId, entry.TrackId, entry.AlbumContextId))]));
        return ApplyCatalogChange(library, catalogRevision, change) ? RecordDirectCatalogCommit<T>(library, operation, change) :
            new Outcome<T>.Conflict("playlist-catalog-scope-mismatch", null);
    }
}
