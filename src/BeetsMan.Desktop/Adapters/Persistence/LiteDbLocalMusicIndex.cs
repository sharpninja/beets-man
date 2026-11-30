using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Reads paths already present in the standalone catalog without scanning media.</summary>
    /// <remarks>2026-11-26: Preserve existing catalog records for FR-STARTUP-001#ac-local-index.</remarks>
    internal Task<Outcome<HashSet<string>?>> ReadIndexedPathsAsync(LibraryBatchScope scope, CancellationToken token) =>
        ReadAsync(db => new Outcome<HashSet<string>?>.Success(BatchActive(scope) ? null : db.GetCollection<BsonDocument>("catalog_tracks")
            .Find(Query.EQ("LibraryId", scope.LibraryId)).Where(row => row["RelativePath"].IsString)
            .Select(row => row["RelativePath"].AsString)
            .ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)), token);

    /// <summary>Appends discovered catalog entities and advances the local revision without changing a host checkpoint.</summary>
    /// <remarks>2026-11-26: Commit standalone indexing atomically for FR-STARTUP-001#ac-local-index.</remarks>
    internal Task<Outcome<int>> AddIndexedMusicAsync(LibraryBatchScope scope, CatalogFeedChange[] changes, CancellationToken token) =>
        OnLaneAsync(() => Transact<int>(() =>
        {
            if (BatchActive(scope))
                return new Outcome<int>.Success(0);
            var library = scope.LibraryId;
            var checkpoints = database.GetCollection<BsonDocument>("sync_checkpoints");
            var key = $"{library:N}/local-catalog";
            var previous = checkpoints.FindById(key);
            var revision = checked((previous?["AppliedRevision"].AsInt64 ?? 0) + 1);
            var count = 0;
            foreach (var change in changes)
            {
                token.ThrowIfCancellationRequested();
                if (CatalogProjectionTable(change.Kind).FindById(change.RecordId) is not null)
                    continue;
                if (!ApplyCatalogChange(library, revision, change))
                    return new Outcome<int>.Conflict("catalog-record-scope-conflict", revision - 1);
                if (change.Kind == CatalogEntityKind.Track)
                    count++;
            }
            if (count > 0)
                checkpoints.Upsert(new BsonDocument { ["_id"] = key, ["LibraryId"] = library, ["AppliedRevision"] = revision });
            return new Outcome<int>.Success(count);
        }, token), token);

    /// <summary>Defers discovery while an edit batch owns local writes.</summary>
    /// <remarks>2026-11-26: Keep FR-LIBRARY-002#ac-batch-local on the existing write boundary.</remarks>
    private bool BatchActive(LibraryBatchScope scope) => WithBatchRepository(repository => repository.Read(scope).BatchId.HasValue);
}
