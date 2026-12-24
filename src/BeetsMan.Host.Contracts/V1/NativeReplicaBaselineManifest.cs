using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BeetsMan.Host.Contracts.V1;

/// <summary>Contains a source-pinned snapshot of native metadata and app-owned records for an enrolled recipient.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume carries complete catalog metadata before the separately verified audio transfer.</remarks>
public sealed record NativeReplicaBaselineManifest(int Version, NativeReplicaOperationKey Scope, Guid RecipientInstanceId, long AgreementRevision,
    string ApprovedScopeDigest, long StartingCheckpoint, NativeReplicaBaselineEntry[] Records, CatalogSnapshotRecord[] ListenerRecords,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid[]? RetiredItemIds = null);

/// <summary>Encodes and validates the full metadata transferred into a private replica stage.</summary>
/// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract pins native IDs, app-owned references and the starting position together.</remarks>
public static class NativeReplicaBaselineProtocol
{
    /// <summary>Provides the wire digest of the complete ordered manifest.</summary>
    public static string Digest(NativeReplicaBaselineManifest manifest) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(manifest, NativeReplicaBaselineJson.Default.NativeReplicaBaselineManifest)));

    /// <summary>Checks that every record and listener reference belongs to the exact complete native snapshot.</summary>
    public static bool IsValid(NativeReplicaBaselineManifest? manifest)
    {
        if (manifest is not { Version: 1, Scope: { } scope } || scope.LibraryId == Guid.Empty || scope.AgreementId == Guid.Empty ||
            scope.OperationId == Guid.Empty || scope.OriginInstanceId == Guid.Empty || manifest.RecipientInstanceId == Guid.Empty ||
            manifest.RecipientInstanceId == scope.OriginInstanceId || manifest.AgreementRevision <= 0 || manifest.StartingCheckpoint < 0 ||
            !DigestShape(manifest.ApprovedScopeDigest) || manifest.Records is null || manifest.ListenerRecords is null)
            return false;
        var albums = new Dictionary<Guid, long>();
        var items = new HashSet<Guid>();
        var nativeKeys = new HashSet<(NativeEntityKind, long)>();
        foreach (var entry in manifest.Records)
        {
            if (entry is not { Record: { } record } || entry.StableEntityId == Guid.Empty ||
                record.NativeKey <= 0 || !nativeKeys.Add((record.Kind, record.NativeKey)) || !DigestShape(record.IdentityDigest) || record.Fields is null)
                return false;
            if (record.Kind == NativeEntityKind.Album)
            {
                if (record.AlbumNativeKey.HasValue || entry.StableAlbumId.HasValue || !albums.TryAdd(entry.StableEntityId, record.NativeKey))
                    return false;
            }
            else if (record.Kind != NativeEntityKind.Item || !items.Add(entry.StableEntityId))
                return false;
        }
        if (albums.Keys.Any(items.Contains))
            return false;
        foreach (var entry in manifest.Records)
        {
            if (entry.Record.Kind != NativeEntityKind.Item)
                continue;
            if (entry.StableAlbumId is { } album ? !albums.TryGetValue(album, out var nativeAlbum) || entry.Record.AlbumNativeKey != nativeAlbum
                : entry.Record.AlbumNativeKey.HasValue)
                return false;
        }

        if (manifest.RetiredItemIds is { } declared && (!IsRetiredItemVector(declared) || declared.Any(id => items.Contains(id) || albums.ContainsKey(id))))
            return false;
        var retired = manifest.RetiredItemIds?.ToHashSet() ?? [];
        var listenerIds = new HashSet<(CatalogEntityKind, Guid)>();
        foreach (var record in manifest.ListenerRecords)
        {
            if (record is not { SourceRevision: > 0, Change: { Operation: CatalogEntityOperation.Upsert } change } ||
                !CatalogFeedProtocol.ValidChange(change, scope.LibraryId) || !listenerIds.Add((change.Kind, change.RecordId)) ||
                change.Entity is ReplicaNativeTrackRating rating && rating.Accepted.AcceptedTrackRevision != record.SourceRevision ||
                !Resolves(change, items, albums, retired))
                return false;
        }
        return retired.Count == 0 || UsedRetiredItemIds(manifest.ListenerRecords, retired)?.SequenceEqual(manifest.RetiredItemIds!) == true;
    }

    /// <summary>Checks canonical retired Item identifiers only when the extended baseline has retained playlist references.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume omits the field for legacy manifests so their canonical digest stays valid.</remarks>
    public static bool IsRetiredItemVector(Guid[] items) => items.Length > 0 && items.All(item => item != Guid.Empty) &&
        items.SequenceEqual(items.Distinct().Order());

    /// <summary>Projects exactly the verified retired Item identifiers referenced by exported playlists.</summary>
    public static Guid[]? UsedRetiredItemIds(IEnumerable<CatalogSnapshotRecord> listeners, IReadOnlySet<Guid> verifiedRetiredItems)
    {
        var used = listeners.Select(row => row.Change.Entity).OfType<ReplicaPlaylist>()
            .SelectMany(playlist => playlist.Entries).Select(entry => entry.TrackId).Where(verifiedRetiredItems.Contains)
            .Distinct().Order().ToArray();
        return used.Length == 0 ? null : used;
    }

    private static bool Resolves(CatalogFeedChange change, HashSet<Guid> items, Dictionary<Guid, long> albums, HashSet<Guid> retired) => change.Entity switch
    {
        ReplicaPlaylist playlist => playlist.Entries.All(entry => (items.Contains(entry.TrackId) || retired.Contains(entry.TrackId)) &&
            (entry.AlbumContextId is not { } album || albums.ContainsKey(album))),
        ReplicaFavorite favorite => items.Contains(favorite.TrackId),
        ReplicaPlay play => items.Contains(play.TrackId),
        ReplicaNativeTrackRating => items.Contains(change.RecordId),
        ReplicaSharedDefault => true,
        _ => false
    };

    private static bool DigestShape(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
}

/// <summary>Provides source-generated serialization for native metadata during complete replica enrollment.</summary>
[JsonSerializable(typeof(NativeReplicaBaselineManifest))]
[JsonSerializable(typeof(NativeReplicaBaselineEntry[]))]
public sealed partial class NativeReplicaBaselineJson : JsonSerializerContext;
