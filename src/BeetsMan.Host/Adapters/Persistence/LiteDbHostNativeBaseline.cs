using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Host.Adapters.Persistence;

/// <summary>Captures authorized native metadata and accepted listener state under the current Host feed checkpoint.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume assigns stable owning identities and pins immutable receipts without duplicating the native catalog.</remarks>
public sealed partial class LiteDbHostPlaylistStore : IHostNativeReplicaBaselineStore
{
    private const string RegisteredNativeBaselineReceipt = "RegisteredNativeReplicaBaseline";

    /// <inheritdoc />
    Task<HostOutcome<HostNativeBaselinePin?>> IHostNativeReplicaBaselineStore.ReadNativeBaselinePinAsync(NativeReplicaEnrollmentAccess access,
        Guid snapshotId, AuthenticatedHostInstance caller, CancellationToken token) =>
        OnLaneAsync(() => ReadNativeBaselinePin(access, snapshotId, caller), token);

    /// <inheritdoc />
    Task<HostOutcome<HostNativeBaselineFence>> IHostNativeReplicaBaselineStore.ReadNativeBaselineFenceAsync(NativeReplicaEnrollmentAccess access,
        AuthenticatedHostInstance caller, CancellationToken token) => OnLaneAsync(() => ReadNativeBaselineFence(access, caller), token);

    /// <inheritdoc />
    Task<HostOutcome<NativeReplicaBaselineManifest>> IHostNativeReplicaBaselineStore.CaptureNativeBaselineAsync(NativeReplicaEnrollmentAccess access,
        Guid snapshotId, AuthenticatedHostInstance caller, HostNativeBaselineFence fence, NativeCatalogInspection catalog, CancellationToken token) =>
        ExecuteAsync(_ => CaptureNativeBaseline(access, snapshotId, caller, fence, catalog, token), token);

    /// <inheritdoc />
    Task<HostOutcome<HostNativeBaselinePin>> IHostNativeReplicaBaselineStore.SaveNativeBaselinePinAsync(NativeReplicaEnrollmentAccess access,
        AuthenticatedHostInstance caller, HostNativeBaselinePin pin, CancellationToken token) =>
        ExecuteAsync(_ => SaveNativeBaselinePin(access, caller, pin), token);

    /// <summary>Fences source-native observations against concurrent writes and the exact still-active approval.</summary>
    private HostOutcome<HostNativeBaselineFence> ReadNativeBaselineFence(NativeReplicaEnrollmentAccess access, AuthenticatedHostInstance caller)
    {
        var authorized = CheckNativeReplicaAccess(access, caller);
        if (authorized is not HostOutcome<NativeReplicaEnrollmentSnapshot>.Success { Value: var enrollment })
            return ForwardBaselineOutcome<NativeReplicaEnrollmentSnapshot, HostNativeBaselineFence>(authorized);
        var unsettled = database.GetCollection<BsonDocument>("native_apply_journal").Find(Query.EQ("LibraryId", access.LibraryId)).Any(row =>
            !string.Equals(Text(row, "State"), nameof(NativeApplyState.Applied), StringComparison.Ordinal));
        if (unsettled)
            return new HostOutcome<HostNativeBaselineFence>.Unavailable("native-replica-source-recovery-pending");
        var head = ReadFeedHead(database, access.LibraryId)["CurrentRevision"];
        return !head.IsInt64 || head.AsInt64 < 0
            ? new HostOutcome<HostNativeBaselineFence>.Unavailable("native-replica-source-checkpoint-invalid")
            : new HostOutcome<HostNativeBaselineFence>.Success(new(enrollment, head.AsInt64));
    }

    /// <summary>Reserves exact native keys and captures accepted app records on the same Host transaction.</summary>
    private HostOutcome<NativeReplicaBaselineManifest> CaptureNativeBaseline(NativeReplicaEnrollmentAccess access, Guid snapshotId,
        AuthenticatedHostInstance caller, HostNativeBaselineFence expected, NativeCatalogInspection catalog, CancellationToken token)
    {
        var fenced = ReadNativeBaselineFence(access, caller);
        if (fenced is not HostOutcome<HostNativeBaselineFence>.Success { Value: var current })
            return ForwardBaselineOutcome<HostNativeBaselineFence, NativeReplicaBaselineManifest>(fenced);
        if (current != expected)
            return new HostOutcome<NativeReplicaBaselineManifest>.Rejected("native-replica-source-changed", current.StartingCheckpoint, Conflict: true);

        var mapped = MapNativeBaselineRecords(access.LibraryId, catalog, token);
        if (mapped is not HostOutcome<NativeReplicaBaselineEntry[]>.Success { Value: var records })
            return ForwardBaselineOutcome<NativeReplicaBaselineEntry[], NativeReplicaBaselineManifest>(mapped);

        var retired = ReadHostRetiredPlaylistReferences(access.LibraryId, current.StartingCheckpoint, records, token);
        var listeners = ReadNativeBaselineListeners(access.LibraryId, current.StartingCheckpoint, records, retired, token);
        var scope = new NativeReplicaOperationKey(access.LibraryId, access.AgreementId, current.Enrollment.Terms.OperatorInstanceId, snapshotId);
        var manifest = new NativeReplicaBaselineManifest(1, scope, caller.InstanceId, access.AgreementRevision,
            access.ScopeDigest, current.StartingCheckpoint, records, listeners, NativeReplicaBaselineProtocol.UsedRetiredItemIds(listeners, retired));
        return NativeReplicaBaselineProtocol.IsValid(manifest)
            ? new HostOutcome<NativeReplicaBaselineManifest>.Success(manifest)
            : new HostOutcome<NativeReplicaBaselineManifest>.Unavailable("native-replica-source-manifest-invalid");
    }

    /// <summary>Keeps an existing exact native identity and refuses to attach a recycled key to its old stable ID.</summary>
    private HostOutcome<NativeReplicaBaselineEntry[]> MapNativeBaselineRecords(Guid library, NativeCatalogInspection catalog, CancellationToken token)
    {
        if (catalog.Albums is null || catalog.Items is null ||
            catalog.Albums.Any(album => album is not { Kind: NativeEntityKind.Album }) ||
            catalog.Items.Any(item => item is not { Kind: NativeEntityKind.Item }))
            return new HostOutcome<NativeReplicaBaselineEntry[]>.Unavailable("native-replica-source-native-kind-invalid");

        var keys = database.GetCollection<BsonDocument>(NativeRatingKeyCollection);
        var stableKeys = new HashSet<Guid>();
        var reservations = new Dictionary<(NativeEntityKind Kind, long NativeKey), (Guid StableId, string Digest)>();
        foreach (var row in keys.Find(Query.EQ("LibraryId", library)))
        {
            token.ThrowIfCancellationRequested();
            if (!TryReadBaselineMapping(row, library, out var kind, out var native, out var stable, out var digest) ||
                !stableKeys.Add(stable) || !reservations.TryAdd((kind, native), (stable, digest)))
                return new HostOutcome<NativeReplicaBaselineEntry[]>.Unavailable("native-replica-source-mapping-invalid");
        }

        var records = new List<NativeReplicaBaselineEntry>();
        var nativeAlbums = new Dictionary<long, Guid>();
        var observedKeys = new HashSet<(NativeEntityKind Kind, long Native)>();
        foreach (var observed in catalog.Albums.OrderBy(record => record.NativeKey).Concat(catalog.Items.OrderBy(record => record.NativeKey)))
        {
            token.ThrowIfCancellationRequested();
            var identity = (observed.Kind, observed.NativeKey);
            if (observed.Kind is not (NativeEntityKind.Album or NativeEntityKind.Item) || observed.NativeKey <= 0 ||
                !NativeReplicaEnrollmentProtocol.IsScopeDigest(observed.IdentityDigest) || !observedKeys.Add(identity))
                return new HostOutcome<NativeReplicaBaselineEntry[]>.Unavailable("native-replica-source-native-key-invalid");
            if (reservations.TryGetValue(identity, out var prior))
            {
                if (!string.Equals(prior.Digest, observed.IdentityDigest, StringComparison.Ordinal))
                    return new HostOutcome<NativeReplicaBaselineEntry[]>.Rejected("native-replica-source-native-key-replaced", Conflict: true);
            }
            else
            {
                prior = (NativeBaselineStableId(library, observed), observed.IdentityDigest);
                if (!stableKeys.Add(prior.StableId))
                    return new HostOutcome<NativeReplicaBaselineEntry[]>.Rejected("native-replica-source-stable-key-conflict", Conflict: true);
                keys.Insert(new BsonDocument
                {
                    ["_id"] = NativeBaselineMappingKey(library, observed.Kind, prior.StableId),
                    ["LibraryId"] = library, ["EntityKind"] = observed.Kind.ToString(), ["StableEntityId"] = prior.StableId,
                    ["NativeKey"] = observed.NativeKey, ["PublishedRevision"] = 1L, ["NativeIdentityDigest"] = prior.Digest
                });
            }

            Guid? album = null;
            if (observed.Kind == NativeEntityKind.Album)
                nativeAlbums.Add(observed.NativeKey, prior.StableId);
            else if (observed.AlbumNativeKey is { } albumKey)
            {
                if (!nativeAlbums.TryGetValue(albumKey, out var found))
                    return new HostOutcome<NativeReplicaBaselineEntry[]>.Unavailable("native-replica-source-album-unavailable");
                album = found;
            }
            records.Add(new(prior.StableId, album, observed));
        }
        return new HostOutcome<NativeReplicaBaselineEntry[]>.Success([.. records]);
    }

    private static bool TryReadBaselineMapping(BsonDocument row, Guid library, out NativeEntityKind kind,
        out long native, out Guid stable, out string digest)
    {
        native = 0;
        stable = default;
        digest = string.Empty;
        if (!Enum.TryParse(Text(row, "EntityKind"), out kind) || kind is not (NativeEntityKind.Item or NativeEntityKind.Album) ||
            !string.Equals(Text(row, "EntityKind"), kind.ToString(), StringComparison.Ordinal) ||
            !row["LibraryId"].IsGuid || row["LibraryId"].AsGuid != library || !row["StableEntityId"].IsGuid ||
            row["StableEntityId"].AsGuid == Guid.Empty || !row["NativeKey"].IsInt64 || row["NativeKey"].AsInt64 <= 0 ||
            !row["PublishedRevision"].IsInt64 || row["PublishedRevision"].AsInt64 <= 0 || !row["_id"].IsDocument ||
            Text(row, "NativeIdentityDigest") is not { } value || !NativeReplicaEnrollmentProtocol.IsScopeDigest(value))
            return false;
        native = row["NativeKey"].AsInt64;
        stable = row["StableEntityId"].AsGuid;
        digest = value;
        return row["_id"].AsDocument.Equals(NativeBaselineMappingKey(library, kind, stable));
    }

    private static BsonDocument NativeBaselineMappingKey(Guid library, NativeEntityKind kind, Guid stable) => new()
        { ["LibraryId"] = library, ["EntityKind"] = kind.ToString(), ["StableEntityId"] = stable };

    private static Guid NativeBaselineStableId(Guid library, NativeEntityRecord record)
    {
        var value = FormattableString.Invariant($"{library:N}:{(int)record.Kind}:{record.NativeKey}:{record.IdentityDigest}");
        return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 16));
    }

    /// <summary>Includes only accepted records that resolve to the exact native Item or Album in the selected snapshot.</summary>
    private CatalogSnapshotRecord[] ReadNativeBaselineListeners(Guid library, long upper, NativeReplicaBaselineEntry[] metadata,
        HashSet<Guid> retired, CancellationToken token)
    {
        var items = metadata.Where(entry => entry.Record.Kind == NativeEntityKind.Item).Select(entry => entry.StableEntityId).ToHashSet();
        var albums = metadata.Where(entry => entry.Record.Kind == NativeEntityKind.Album).Select(entry => entry.StableEntityId).ToHashSet();
        var captured = new List<CatalogSnapshotRecord>();
        foreach (var (kind, table) in SnapshotSources.Where(source => source.Kind is CatalogEntityKind.Playlist or CatalogEntityKind.Favorite
            or CatalogEntityKind.Play or CatalogEntityKind.SharedDefault))
        {
            var rows = database.GetCollection<BsonDocument>(table).Find(Query.EQ("LibraryId", library))
                .Where(row => table != ListeningRecords || string.Equals(Text(row, "Kind"), kind.ToString(), StringComparison.Ordinal));
            foreach (var row in rows.OrderBy(row => row["_id"]))
            {
                token.ThrowIfCancellationRequested();
                if (IsLibraryRecordDeleted(row))
                    continue;
                if (!row["_id"].IsGuid || row["_id"].AsGuid == Guid.Empty || !row["Revision"].IsInt64)
                    throw new IOException("A scoped accepted listener record has an invalid identity or revision.");
                var revision = kind == CatalogEntityKind.Playlist ? upper : row["Revision"].AsInt64;
                if (revision <= 0 || revision > upper || ProjectReplicaUpsert(kind, row) is not { } change)
                    throw new IOException("A scoped accepted listener record has an invalid publication.");
                if (change.Entity switch
                    {
                        ReplicaPlaylist playlist => playlist.Entries.All(entry => (items.Contains(entry.TrackId) || retired.Contains(entry.TrackId)) &&
                            (entry.AlbumContextId is not { } album || albums.Contains(album))),
                        ReplicaFavorite favorite => items.Contains(favorite.TrackId),
                        ReplicaPlay play => items.Contains(play.TrackId),
                        _ => true
                    })
                    captured.Add(new(revision, change));
            }
        }

        captured.AddRange(ReadNativeRatingSnapshotRecords(library, upper, token, nativeBaseline: true).Where(rating => items.Contains(rating.Change.RecordId)));
        return [.. captured];
    }

    private HostOutcome<HostNativeBaselinePin?> ReadNativeBaselinePin(NativeReplicaEnrollmentAccess access, Guid snapshotId,
        AuthenticatedHostInstance caller)
    {
        var authority = CheckNativeReplicaAccess(access, caller);
        if (authority is not HostOutcome<NativeReplicaEnrollmentSnapshot>.Success { Value: var enrollment })
            return ForwardBaselineOutcome<NativeReplicaEnrollmentSnapshot, HostNativeBaselinePin?>(authority);

        var id = OperationId(new HostOperationKey(caller.InstanceId, snapshotId));
        var row = database.GetCollection<BsonDocument>("operation_receipts").FindById(id);
        if (row is null)
            return new HostOutcome<HostNativeBaselinePin?>.Success(null);
        if (!row["LibraryId"].IsGuid || row["LibraryId"].AsGuid != access.LibraryId || !row["AgreementId"].IsGuid ||
            row["AgreementId"].AsGuid != access.AgreementId || !row["OriginInstanceId"].IsGuid || row["OriginInstanceId"].AsGuid != caller.InstanceId ||
            !row["OperationId"].IsGuid || row["OperationId"].AsGuid != snapshotId || !row["Receipt"].IsDocument ||
            !string.Equals(Text(row["Receipt"].AsDocument, "Type"), RegisteredNativeBaselineReceipt, StringComparison.Ordinal))
            return new HostOutcome<HostNativeBaselinePin?>.Rejected("native-replica-snapshot-id-reused", Conflict: true);

        var receipt = row["Receipt"].AsDocument;
        if (!receipt["Version"].IsInt32 || receipt["Version"].AsInt32 != 1 || !receipt["SourceInstanceId"].IsGuid ||
            receipt["SourceInstanceId"].AsGuid != enrollment.Terms.OperatorInstanceId ||
            !receipt["AgreementRevision"].IsInt64 || receipt["AgreementRevision"].AsInt64 != access.AgreementRevision ||
            !string.Equals(Text(receipt, "ScopeDigest"), access.ScopeDigest, StringComparison.Ordinal) ||
            !receipt["StartingCheckpoint"].IsInt64 || !receipt["Length"].IsInt64 || !receipt["RangeDigests"].IsArray ||
            Text(receipt, "Digest") is not { } digest ||
            !string.Equals(Text(row, "IntentFingerprint"), digest, StringComparison.Ordinal))
            return new HostOutcome<HostNativeBaselinePin?>.Unavailable("native-replica-snapshot-receipt-invalid");
        var pin = new HostNativeBaselinePin(new(access.LibraryId, access.AgreementId, enrollment.Terms.OperatorInstanceId, snapshotId),
            caller.InstanceId, access.AgreementRevision, access.ScopeDigest, receipt["StartingCheckpoint"].AsInt64,
            receipt["Length"].AsInt64, digest, [.. receipt["RangeDigests"].AsArray.Select(value => value.IsString ? value.AsString : string.Empty)]);
        return ValidNativeBaselinePin(pin) ? new HostOutcome<HostNativeBaselinePin?>.Success(pin)
            : new HostOutcome<HostNativeBaselinePin?>.Unavailable("native-replica-snapshot-receipt-invalid");
    }

    /// <summary>Commits the private file digest only after the same receiver is still authorized.</summary>
    private HostOutcome<HostNativeBaselinePin> SaveNativeBaselinePin(NativeReplicaEnrollmentAccess access, AuthenticatedHostInstance caller,
        HostNativeBaselinePin pin)
    {
        var read = ReadNativeBaselinePin(access, pin.Scope.OperationId, caller);
        if (read is not HostOutcome<HostNativeBaselinePin?>.Success { Value: var existing })
            return ForwardBaselineOutcome<HostNativeBaselinePin?, HostNativeBaselinePin>(read);
        if (existing is not null)
            return new HostOutcome<HostNativeBaselinePin>.Success(existing);
        if (!ValidNativeBaselinePin(pin) || pin.Scope.LibraryId != access.LibraryId || pin.Scope.AgreementId != access.AgreementId ||
            pin.RecipientInstanceId != caller.InstanceId || pin.AgreementRevision != access.AgreementRevision ||
            !string.Equals(pin.ScopeDigest, access.ScopeDigest, StringComparison.Ordinal))
            return new HostOutcome<HostNativeBaselinePin>.Rejected("invalid-native-replica-snapshot-pin");
        database.GetCollection<BsonDocument>("operation_receipts").Insert(new BsonDocument
        {
            ["_id"] = OperationId(new HostOperationKey(caller.InstanceId, pin.Scope.OperationId)), ["LibraryId"] = access.LibraryId,
            ["AgreementId"] = access.AgreementId, ["OriginInstanceId"] = caller.InstanceId, ["OperationId"] = pin.Scope.OperationId,
            ["IntentFingerprint"] = pin.Digest,
            ["Receipt"] = new BsonDocument
            {
                ["Type"] = RegisteredNativeBaselineReceipt, ["Version"] = 1, ["SourceInstanceId"] = pin.Scope.OriginInstanceId,
                ["AgreementRevision"] = pin.AgreementRevision, ["ScopeDigest"] = pin.ScopeDigest, ["StartingCheckpoint"] = pin.StartingCheckpoint,
                ["Length"] = pin.Length, ["Digest"] = pin.Digest, ["RangeDigests"] = new BsonArray(pin.RangeDigests.Select(digest => new BsonValue(digest)))
            }
        });
        return ReadNativeBaselinePin(access, pin.Scope.OperationId, caller) is HostOutcome<HostNativeBaselinePin?>.Success { Value: { } accepted }
            ? new HostOutcome<HostNativeBaselinePin>.Success(accepted)
            : new HostOutcome<HostNativeBaselinePin>.Unavailable("native-replica-snapshot-receipt-readback-failed");
    }

    private static bool ValidNativeBaselinePin(HostNativeBaselinePin pin) => pin.Scope.OperationId != Guid.Empty &&
        pin.Length > 0 && pin.StartingCheckpoint >= 0 && NativeReplicaEnrollmentProtocol.IsScopeDigest(pin.Digest) &&
        pin.RangeDigests.Length == 1 + (pin.Length - 1) / RegisteredNativeReplicaBaselineRoute.MaximumChunkBytes &&
        pin.RangeDigests.All(NativeReplicaEnrollmentProtocol.IsScopeDigest);

    private static HostOutcome<TResult> ForwardBaselineOutcome<T, TResult>(HostOutcome<T> failure) => failure switch
    {
        HostOutcome<T>.Forbidden => new HostOutcome<TResult>.Forbidden(),
        HostOutcome<T>.Cancelled => new HostOutcome<TResult>.Cancelled(),
        HostOutcome<T>.Rejected rejected => new HostOutcome<TResult>.Rejected(rejected.Code, rejected.ActualRevision, rejected.Conflict),
        HostOutcome<T>.Unavailable unavailable => new HostOutcome<TResult>.Unavailable(unavailable.Code),
        _ => throw new InvalidOperationException("A successful baseline result cannot be forwarded as a failure.")
    };
}
