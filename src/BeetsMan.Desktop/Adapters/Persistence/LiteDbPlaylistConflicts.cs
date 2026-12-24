using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Projects and resolves offline named playlist conflicts inside the local outbox transaction.</summary>
/// <remarks>2026-11-27: Preserve the original draft and the reviewed order under FR-RECORDS-001#ac-offline and TEST-RECORDS-002.</remarks>
public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Reads pending named-playlist conflicts and the corresponding confirmed catalog versions.</summary>
    /// <remarks>2026-11-27: Supply both original revision and scoped cached titles for SCR46 and FR-RECORDS-001#ac-offline.</remarks>
    private ImmutableArray<ReplicaConflict> ReadPlaylistConflicts(Guid library, Guid origin)
    {
        var result = ImmutableArray.CreateBuilder<ReplicaConflict>();
        foreach (var row in PendingRecords().Find(Query.And(Query.EQ("OriginInstanceId", origin), Query.EQ("State", nameof(PendingPlaylistSaveStatus.Conflicted)),
                     Query.EQ("CommandType", nameof(SavePlaylist)), Query.EQ("DirectAgreementId", BsonValue.Null))))
        {
            if (ReadNamedPlaylistConflict(row, library) is not { } saved)
                continue;
            var host = ReadPlaylistConflictHost(library, saved.BasePlaylist!.PlaylistId);
            var revision = Math.Max(saved.ActualHostRevision ?? 0, host?.Version.Revision ?? 0);
            var ready = host is not null && host.Version.Revision == revision;
            result.Add(new(saved.Key.OperationId, saved.BasePlaylist.PlaylistId, revision,
                ready ? host!.Name : $"Host revision {revision}", saved.Name)
            {
                PlaylistBaseRevision = saved.BasePlaylist.Revision,
                Playlist = ready ? new(saved.DraftId, host!.Entries, saved.Entries)
                {
                    Captions = ReadReplicaTrackCaptions(library, host.Entries.Concat(saved.Entries).Select(entry => entry.TrackId))
                } : null
            });
        }
        return result.ToImmutable();
    }

    /// <summary>Reads visible titles only from the committed catalog for the same library.</summary>
    /// <remarks>2026-11-27: Preserve unknown entries by ID when their titles are absent for FR-RECORDS-001#ac-offline.</remarks>
    private ImmutableArray<ReplicaTrackCaption> ReadReplicaTrackCaptions(Guid library, IEnumerable<Guid> ids)
    {
        var tracks = CatalogProjectionTable(CatalogEntityKind.Track);
        var titles = ImmutableArray.CreateBuilder<ReplicaTrackCaption>();
        foreach (var id in ids.Distinct())
        {
            if (tracks.FindById(id) is { } row && row["LibraryId"].IsGuid && row["LibraryId"].AsGuid == library && row["Title"].IsString)
                titles.Add(new(id, row["Title"].AsString));
        }
        return titles.ToImmutable();
    }

    /// <summary>Settles the exact reviewed proposal and optionally queues the original ordered payload at the displayed host revision.</summary>
    private Outcome<ReplicaConflictReceipt> ResolvePlaylistConflict(LibraryRecordScope scope, Guid operation, ResolveReplicaConflict request,
        BsonDocument row, string resolutionIntent)
    {
        if (ReadNamedPlaylistConflict(row, scope.LibraryId) is not { } saved)
            return new Outcome<ReplicaConflictReceipt>.Invalid([new("library-record-conflict-unavailable")]);
        var host = ReadPlaylistConflictHost(scope.LibraryId, saved.BasePlaylist!.PlaylistId);
        var revision = Math.Max(saved.ActualHostRevision ?? 0, host?.Version.Revision ?? 0);
        if (revision != request.ExpectedHostRevision)
            return RecordConflict<ReplicaConflictReceipt>("stale-replica-conflict", revision);
        if (host is null || host.Version.Revision != revision)
            return RecordConflict<ReplicaConflictReceipt>("replica-host-playlist-unavailable", revision);

        var operations = PendingRecords();
        if (request.Resolution == ReplicaResolution.KeepHost)
        {
            operations.Insert(new BsonDocument
            {
                ["_id"] = ListenerKey(scope, operation), ["LibraryId"] = scope.LibraryId, ["OriginInstanceId"] = scope.OriginInstanceId,
                ["OperationId"] = operation, ["CommandType"] = nameof(ResolveReplicaConflict), ["State"] = "Accepted",
                ["ResolutionIntent"] = resolutionIntent
            });
        }
        else
        {
            var drafts = new Drafts(database);
            if (drafts.Find(saved.DraftId) is not { CanModify: true } draft)
                return new Outcome<ReplicaConflictReceipt>.Invalid([new("playlist-conflict-draft-unavailable")]);
            var version = saved.DraftRevision;
            if (draft.BasePlaylist == saved.BasePlaylist && draft.Name == saved.Name && draft.Entries.SequenceEqual(saved.Entries))
            {
                version = checked(draft.Revision + 1);
                if (!drafts.TryReplace(draft with { BasePlaylist = host.Version, Revision = version }, draft.Revision))
                    return RecordConflict<ReplicaConflictReceipt>("stale-playlist-draft");
            }
            var reapplied = new PendingPlaylistSave(new(scope.OriginInstanceId, operation), saved.DraftId, version, host.Version,
                saved.Name, saved.Entries, PendingPlaylistSaveStatus.Pending) { ResolutionIntent = request, ResolutionLibraryId = scope.LibraryId };
            operations.Insert(WriteOperation(reapplied));
        }
        row["State"] = nameof(PendingPlaylistSaveStatus.Resolved);
        row["LibraryId"] = scope.LibraryId;
        row["ResolutionOperationId"] = operation;
        if (!operations.Update(row))
            return RecordConflict<ReplicaConflictReceipt>("playlist-operation-state-changed");
        return SuccessRecord(new ReplicaConflictReceipt(request.ConflictId, request.Resolution, null)
            { ReplayOperationId = request.Resolution == ReplicaResolution.ReapplyLocal ? operation : null });
    }

    /// <summary>Reads the linked reapply receipt inside the matching outbox scope.</summary>
    /// <remarks>2026-11-27: Confirm only the selected playlist's replay for STB09 and FR-RECORDS-001#ac-offline.</remarks>
    public Task<Outcome<ReplicaPlaylistReplay>> ReadPlaylistReplayAsync(LibraryRecordScope scope, GetReplicaPlaylistReplay request, CancellationToken token) =>
        OnLaneAsync<ReplicaPlaylistReplay>(() =>
        {
            var row = PendingRecords().FindById(ListenerKey(scope, request.OperationId));
            if (row is null || !row["LibraryId"].IsGuid || row["LibraryId"].AsGuid != scope.LibraryId ||
                row["CommandType"].AsString != nameof(SavePlaylist) || !row["ResolutionIntent"].IsString)
                return new Outcome<ReplicaPlaylistReplay>.Invalid([new("replica-playlist-replay-unavailable")]);
            var save = ReadOperation(row);
            if (save.ResolutionIntent is not { Resolution: ReplicaResolution.ReapplyLocal } intent || intent.ConflictId != request.ConflictId ||
                save.Key.OriginInstanceId != scope.OriginInstanceId || save.Key.OperationId != request.OperationId)
                return new Outcome<ReplicaPlaylistReplay>.Invalid([new("replica-playlist-replay-unavailable")]);
            return SuccessRecord(new ReplicaPlaylistReplay(intent.ConflictId, request.OperationId, save.Status, save.Receipt,
                save.ConflictCode ?? save.Issues.FirstOrDefault()?.Code));
        }, token);

    /// <summary>Matches the host's stale saved playlist result and excludes queue saves and other libraries.</summary>
    private static PendingPlaylistSave? ReadNamedPlaylistConflict(BsonDocument row, Guid library)
    {
        if (row["State"].AsString != nameof(PendingPlaylistSaveStatus.Conflicted) ||
            row["LibraryId"].IsGuid && row["LibraryId"].AsGuid != library || row["QueueSessionId"].IsGuid)
            return null;
        var saved = ReadOperation(row);
        return saved is { DraftId: var draft, BasePlaylist: not null, ActualHostRevision: > 0, ConflictCode: "stale-saved-playlist" } &&
            draft != Guid.Empty ? saved : null;
    }

    /// <summary>Reads the scoped host order and revision from the committed catalog projection.</summary>
    private PublishedPlaylist? ReadPlaylistConflictHost(Guid library, Guid playlistId) =>
        CatalogProjectionTable(CatalogEntityKind.Playlist).FindById(playlistId) is { } row &&
        row["LibraryId"].IsGuid && row["LibraryId"].AsGuid == library && row["PlaylistRevision"].IsNumber &&
        row["Name"].IsString && row["Entries"].IsArray
            ? new(new(playlistId, row["PlaylistRevision"].AsInt64), row["Name"].AsString, ReadEntries(row["Entries"].AsArray)) : null;
}
