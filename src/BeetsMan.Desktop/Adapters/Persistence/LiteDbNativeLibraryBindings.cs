using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Owns desktop native catalog bindings and identity observations on the existing LiteDB transaction lane.</summary>
/// <remarks>2026-12-05: TR-NATIVELIBRARY-ARCH-001#ac-contract and TR-RECORDS-ARCH-001#ac-litedb-repositories persist scoped identity without copying beets metadata.</remarks>
public sealed partial class LiteDbDesktopPlaylistStore : INativeLibraryBindingStore
{
    private const string NativeLibraryBindings = "native_library_bindings";
    private const string NativeEntityKeys = "native_entity_keys";
    private static readonly StringComparison NativePathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Indexes reverse native key lookup for whole catalog observations.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories protects one native key assignment per scope without scanning the catalog.</remarks>
    private static void EnsureNativeLibraryIndexes(ILiteDatabase store)
    {
        store.GetCollection<BsonDocument>(NativeLibraryBindings).EnsureIndex("LocalCatalogId");
        var keys = store.GetCollection<BsonDocument>(NativeEntityKeys);
        keys.EnsureIndex("LibraryId");
        keys.EnsureIndex("NativeKey");
    }

    /// <inheritdoc />
    Task<Outcome<NativeLibraryBinding?>> INativeLibraryBindingStore.ReadNativeLibraryBindingAsync(Guid profileId,
        CancellationToken cancellationToken) => OnLaneAsync<NativeLibraryBinding?>(() =>
    {
        if (profileId == Guid.Empty)
            return new Outcome<NativeLibraryBinding?>.Invalid([new("invalid-native-profile", nameof(profileId))]);
        var row = database.GetCollection<BsonDocument>(NativeLibraryBindings).FindById(profileId);
        var binding = row is null ? null : ReadNativeBinding(row);
        return row is null || binding is not null
            ? new Outcome<NativeLibraryBinding?>.Success(binding)
            : new Outcome<NativeLibraryBinding?>.DependencyFailure("native-library-binding-invalid", false);
    }, cancellationToken);

    /// <inheritdoc />
    Task<Outcome<NativeLibraryBinding>> INativeLibraryBindingStore.SaveNativeLibraryBindingAsync(NativeLibraryBinding proposed,
        long expectedRevision, CancellationToken cancellationToken) => OnLaneAsync(
        () => Transact(() => SaveNativeBinding(proposed, expectedRevision), cancellationToken), cancellationToken);

    /// <summary>Validates the local paths and compares the stored binding before saving a single next revision.</summary>
    /// <remarks>2026-12-05: TR-NATIVELIBRARY-ARCH-001#ac-contract rejects stale or reassigned owners before the profile can point to a different catalog.</remarks>
    private Outcome<NativeLibraryBinding> SaveNativeBinding(NativeLibraryBinding proposed, long expectedRevision)
    {
        if (expectedRevision < 0 || NormalizeNativeBinding(proposed) is not { } next)
            return new Outcome<NativeLibraryBinding>.Invalid([new("invalid-native-library-binding")]);

        var bindings = database.GetCollection<BsonDocument>(NativeLibraryBindings);
        var row = bindings.FindById(next.ProfileId);
        var current = row is null ? null : ReadNativeBinding(row);
        if (row is not null && current is null)
            return new Outcome<NativeLibraryBinding>.DependencyFailure("native-library-binding-invalid", false);
        var currentRevision = current?.Revision ?? 0;
        if (currentRevision != expectedRevision)
            return new Outcome<NativeLibraryBinding>.Conflict("stale-native-library-binding", currentRevision);
        if (current is not null && (current.LibraryId != next.LibraryId || current.LocalCatalogId != next.LocalCatalogId ||
            !string.Equals(current.CatalogPath, next.CatalogPath, NativePathComparison)))
            return new Outcome<NativeLibraryBinding>.Conflict("native-library-binding-identity-conflict", currentRevision);
        if (current is null && bindings.FindAll().Any(bound =>
                bound["LibraryId"] == new BsonValue(next.LibraryId) ||
                bound["LocalCatalogId"] == new BsonValue(next.LocalCatalogId) ||
                (bound["CatalogPath"].IsString && string.Equals(bound["CatalogPath"].AsString, next.CatalogPath, NativePathComparison))))
            return new Outcome<NativeLibraryBinding>.Conflict("native-library-already-bound", null);
        if (currentRevision == long.MaxValue)
            return new Outcome<NativeLibraryBinding>.Conflict("native-library-binding-revision-exhausted", currentRevision);

        var accepted = next with { Revision = currentRevision + 1 };
        bindings.Upsert(WriteNativeBinding(accepted));
        return new Outcome<NativeLibraryBinding>.Success(accepted);
    }

    /// <inheritdoc />
    Task<Outcome<NativeEntityKey?>> INativeLibraryBindingStore.ReadNativeEntityKeyAsync(Guid libraryId, Guid localCatalogId,
        NativeEntityKind entityKind, Guid stableEntityId, CancellationToken cancellationToken) => OnLaneAsync<NativeEntityKey?>(() =>
    {
        if (libraryId == Guid.Empty || localCatalogId == Guid.Empty || stableEntityId == Guid.Empty || !IsNativeKind(entityKind))
            return new Outcome<NativeEntityKey?>.Invalid([new("invalid-native-entity-key")]);
        var row = database.GetCollection<BsonDocument>(NativeEntityKeys).FindById(NativeEntityKeyId(libraryId, entityKind, stableEntityId));
        if (row is null)
            return new Outcome<NativeEntityKey?>.Success(null);
        if (ReadNativeKey(row) is not { } key)
            return new Outcome<NativeEntityKey?>.DependencyFailure("native-entity-key-invalid", false);
        if (key.LocalCatalogId != localCatalogId)
            return new Outcome<NativeEntityKey?>.Success(null);
        var owner = database.GetCollection<BsonDocument>(NativeLibraryBindings)
            .FindOne(Query.EQ("LocalCatalogId", localCatalogId));
        return owner is not null && ReadNativeBinding(owner)?.LibraryId == libraryId
            ? new Outcome<NativeEntityKey?>.Success(key)
            : new Outcome<NativeEntityKey?>.DependencyFailure("native-entity-key-owner-invalid", false);
    }, cancellationToken);

    /// <inheritdoc />
    Task<Outcome<ImmutableArray<NativeEntityKey>>> INativeLibraryBindingStore.ReadNativeEntityKeysAsync(Guid libraryId,
        Guid localCatalogId, CancellationToken cancellationToken) => OnLaneAsync(
            () => ReadNativeEntityKeys(libraryId, localCatalogId, cancellationToken), cancellationToken);

    /// <summary>Reads the already-scoped key reservations while the caller owns the LiteDB lane.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories permits catalog repair to recheck all reservations atomically with the binding.</remarks>
    private Outcome<ImmutableArray<NativeEntityKey>> ReadNativeEntityKeys(Guid libraryId, Guid localCatalogId, CancellationToken cancellationToken)
    {
        if (libraryId == Guid.Empty || localCatalogId == Guid.Empty)
            return new Outcome<ImmutableArray<NativeEntityKey>>.Invalid([new("invalid-native-entity-key-scope")]);
        var owner = database.GetCollection<BsonDocument>(NativeLibraryBindings)
            .FindOne(Query.EQ("LocalCatalogId", localCatalogId));
        if (owner is null)
            return new Outcome<ImmutableArray<NativeEntityKey>>.Conflict("native-library-binding-missing", null);
        if (ReadNativeBinding(owner) is not { } binding)
            return new Outcome<ImmutableArray<NativeEntityKey>>.DependencyFailure("native-library-binding-invalid", false);
        if (binding.LibraryId != libraryId)
            return new Outcome<ImmutableArray<NativeEntityKey>>.Conflict("native-library-binding-identity-conflict", binding.Revision);

        var keys = database.GetCollection<BsonDocument>(NativeEntityKeys);
        var found = ImmutableArray.CreateBuilder<NativeEntityKey>();
        foreach (var row in keys.Find(Query.EQ("LibraryId", libraryId)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ReadNativeKey(row) is not { } key || key.LocalCatalogId != localCatalogId)
                return new Outcome<ImmutableArray<NativeEntityKey>>.DependencyFailure("native-entity-key-owner-invalid", false);
            found.Add(key);
        }
        return new Outcome<ImmutableArray<NativeEntityKey>>.Success(
            [.. found.OrderBy(key => key.EntityKind).ThenBy(key => key.StableEntityId)]);
    }

    /// <inheritdoc />
    Task<Outcome<ImmutableArray<NativeEntityKey>>> INativeLibraryBindingStore.SaveNativeEntityKeysAsync(Guid profileId,
        long expectedBindingRevision, ImmutableArray<NativeEntityKeyUpdate> updates, CancellationToken cancellationToken) => OnLaneAsync(
        () => Transact(() => SaveNativeMappings(profileId, expectedBindingRevision, updates, cancellationToken), cancellationToken),
        cancellationToken);

    /// <summary>Saves the complete observation batch under the exact current owner revision.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories rolls back all accepted rows on stale scope, duplicate input or key collision.</remarks>
    private Outcome<ImmutableArray<NativeEntityKey>> SaveNativeMappings(Guid profileId, long expectedBindingRevision,
        ImmutableArray<NativeEntityKeyUpdate> updates, CancellationToken cancellationToken)
    {
        if (profileId == Guid.Empty || expectedBindingRevision <= 0 || updates.IsDefault)
            return new Outcome<ImmutableArray<NativeEntityKey>>.Invalid([new("invalid-native-entity-key-batch")]);
        var binding = database.GetCollection<BsonDocument>(NativeLibraryBindings).FindById(profileId);
        if (binding is null)
            return new Outcome<ImmutableArray<NativeEntityKey>>.Conflict("native-library-binding-missing", null);
        if (ReadNativeBinding(binding) is not { } owner)
            return new Outcome<ImmutableArray<NativeEntityKey>>.DependencyFailure("native-library-binding-invalid", false);
        if (owner.Revision != expectedBindingRevision)
            return new Outcome<ImmutableArray<NativeEntityKey>>.Conflict("stale-native-library-binding", owner.Revision);

        var keys = database.GetCollection<BsonDocument>(NativeEntityKeys);
        var accepted = ImmutableArray.CreateBuilder<NativeEntityKey>(updates.Length);
        var stableIds = new HashSet<(NativeEntityKind Kind, Guid Entity)>(updates.Length);
        foreach (var update in updates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (update?.Mapping is not { } proposed || update.ExpectedLastObservedRevision is < 0 ||
                proposed.LibraryId != owner.LibraryId || proposed.LocalCatalogId != owner.LocalCatalogId ||
                !IsValidNativeKey(proposed) || !stableIds.Add((proposed.EntityKind, proposed.StableEntityId)))
                return new Outcome<ImmutableArray<NativeEntityKey>>.Invalid([new("invalid-native-entity-key")]);

            var normalized = proposed with { NativeIdentityDigest = proposed.NativeIdentityDigest.ToUpperInvariant() };
            var row = keys.FindById(NativeEntityKeyId(proposed.LibraryId, proposed.EntityKind, proposed.StableEntityId));
            var current = row is null ? null : ReadNativeKey(row);
            if (row is not null && current is null)
                return new Outcome<ImmutableArray<NativeEntityKey>>.DependencyFailure("native-entity-key-invalid", false);
            if (current?.LastObservedRevision != update.ExpectedLastObservedRevision)
                return new Outcome<ImmutableArray<NativeEntityKey>>.Conflict("stale-native-entity-key", current?.LastObservedRevision);
            var conflict = CheckNativeMappingOwner(keys, normalized, current);
            if (conflict is not null)
                return conflict;
            if (current != normalized)
                keys.Upsert(WriteNativeKey(normalized));
            accepted.Add(normalized);
        }
        return new Outcome<ImmutableArray<NativeEntityKey>>.Success(accepted.MoveToImmutable());
    }

    /// <summary>Rejects either a changed individual identity or another entity already owning the same native key.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract detects stale native observations and replaced keys without changing the original association.</remarks>
    private static Outcome<ImmutableArray<NativeEntityKey>>.Conflict? CheckNativeMappingOwner(ILiteCollection<BsonDocument> keys,
        NativeEntityKey proposed, NativeEntityKey? current)
    {
        if (current is not null)
        {
            if (current.LocalCatalogId != proposed.LocalCatalogId || current.NativeKey != proposed.NativeKey ||
                !string.Equals(current.NativeIdentityDigest, proposed.NativeIdentityDigest, StringComparison.Ordinal))
                return new("native-entity-key-identity-conflict", current.LastObservedRevision);
            if (proposed.LastObservedRevision < current.LastObservedRevision)
                return new("stale-native-entity-observation", current.LastObservedRevision);
            return null;
        }

        return keys.Find(Query.EQ("NativeKey", proposed.NativeKey)).Any(row =>
                row["LibraryId"] == new BsonValue(proposed.LibraryId) &&
                row["LocalCatalogId"] == new BsonValue(proposed.LocalCatalogId) &&
                row["EntityKind"] == new BsonValue(proposed.EntityKind.ToString()))
            ? new("native-entity-key-already-assigned", null)
            : null;
    }

    /// <summary>Reads the pinned desktop binding fields at their exact persisted types.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities rejects malformed binding records without modifying them.</remarks>
    private static NativeLibraryBinding? ReadNativeBinding(BsonDocument row)
    {
        if (!row["_id"].IsGuid || !row["LibraryId"].IsGuid || !row["LocalCatalogId"].IsGuid ||
            !row["ConfigPath"].IsString || !row["CatalogPath"].IsString || !row["MusicRoot"].IsString ||
            !row["CapabilityDigest"].IsString || (!row["MigrationReviewId"].IsNull && !row["MigrationReviewId"].IsGuid) ||
            !row["Revision"].IsInt64 || row["Revision"].AsInt64 <= 0)
            return null;
        return NormalizeNativeBinding(new(row["_id"].AsGuid, row["LibraryId"].AsGuid, row["LocalCatalogId"].AsGuid,
            row["ConfigPath"].AsString, row["CatalogPath"].AsString, row["MusicRoot"].AsString, row["CapabilityDigest"].AsString,
            row["MigrationReviewId"].IsGuid ? row["MigrationReviewId"].AsGuid : null, row["Revision"].AsInt64));
    }

    /// <summary>Encodes the binding without creating any catalog metadata rows.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities stores only the pinned profile, identity, paths, capabilities, migration review and revision.</remarks>
    private static BsonDocument WriteNativeBinding(NativeLibraryBinding binding) => new()
    {
        ["_id"] = binding.ProfileId, ["LibraryId"] = binding.LibraryId, ["LocalCatalogId"] = binding.LocalCatalogId,
        ["ConfigPath"] = binding.ConfigPath, ["CatalogPath"] = binding.CatalogPath, ["MusicRoot"] = binding.MusicRoot,
        ["CapabilityDigest"] = binding.CapabilityDigest,
        ["MigrationReviewId"] = binding.MigrationReviewId is { } review ? new BsonValue(review) : BsonValue.Null,
        ["Revision"] = binding.Revision
    };

    /// <summary>Normalizes verified paths and capability digest without opening the beets catalog or configuration.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-native-readonly-open and TR-RECORDS-ARCH-001#ac-litedb-c4-entities permit the profile to be read while native data is unavailable.</remarks>
    private static NativeLibraryBinding? NormalizeNativeBinding(NativeLibraryBinding? binding)
    {
        if (binding is null || binding.ProfileId == Guid.Empty || binding.LibraryId == Guid.Empty || binding.LocalCatalogId == Guid.Empty ||
            binding.MigrationReviewId == Guid.Empty || !IsNativeDigest(binding.CapabilityDigest))
            return null;
        if (NormalizeNativeLocalPath(binding.ConfigPath) is not { } configPath ||
            NormalizeNativeLocalPath(binding.CatalogPath) is not { } catalogPath ||
            NormalizeNativeLocalPath(binding.MusicRoot) is not { } musicRoot)
            return null;
        return binding with { ConfigPath = configPath, CatalogPath = catalogPath, MusicRoot = Path.TrimEndingDirectorySeparator(musicRoot),
            CapabilityDigest = binding.CapabilityDigest.ToUpperInvariant() };
    }

    /// <summary>Checks a fully qualified local path without reading its file or resolving a different owner.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities keeps the stored catalog and configuration paths normalized.</remarks>
    private static string? NormalizeNativeLocalPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            return null;
        try
        {
            var absolute = Path.GetFullPath(path);
            return OperatingSystem.IsWindows() && absolute.StartsWith(@"\\", StringComparison.Ordinal) ? null : absolute;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>Reads a native key only when the typed fields and composite identity agree.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities and TR-LIBRARYREPLICA-ARCH-001#ac-contract prevent malformed or crossed owner readback.</remarks>
    private static NativeEntityKey? ReadNativeKey(BsonDocument row)
    {
        if (!row["_id"].IsDocument || !row["LibraryId"].IsGuid || !row["EntityKind"].IsString ||
            !row["StableEntityId"].IsGuid || !row["LocalCatalogId"].IsGuid || !row["NativeKey"].IsInt64 ||
            !row["LastObservedRevision"].IsInt64 || !row["NativeIdentityDigest"].IsString)
            return null;
        var kind = row["EntityKind"].AsString switch
        {
            nameof(NativeEntityKind.Item) => NativeEntityKind.Item,
            nameof(NativeEntityKind.Album) => NativeEntityKind.Album,
            _ => default
        };
        var key = new NativeEntityKey(row["LibraryId"].AsGuid, kind, row["StableEntityId"].AsGuid, row["LocalCatalogId"].AsGuid,
            row["NativeKey"].AsInt64, row["LastObservedRevision"].AsInt64, row["NativeIdentityDigest"].AsString);
        return IsValidNativeKey(key) && row["_id"].AsDocument.Equals(NativeEntityKeyId(key.LibraryId, key.EntityKind, key.StableEntityId))
            ? key with { NativeIdentityDigest = key.NativeIdentityDigest.ToUpperInvariant() }
            : null;
    }

    /// <summary>Encodes the exact native identity projection as a scoped app-owned record.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities preserves each Guid, kind, Int64 and digest field.</remarks>
    private static BsonDocument WriteNativeKey(NativeEntityKey key) => new()
    {
        ["_id"] = NativeEntityKeyId(key.LibraryId, key.EntityKind, key.StableEntityId), ["LibraryId"] = key.LibraryId,
        ["EntityKind"] = key.EntityKind.ToString(), ["StableEntityId"] = key.StableEntityId, ["LocalCatalogId"] = key.LocalCatalogId,
        ["NativeKey"] = key.NativeKey, ["LastObservedRevision"] = key.LastObservedRevision, ["NativeIdentityDigest"] = key.NativeIdentityDigest
    };

    /// <summary>Builds the pinned typed composite key and distinguishes Items from Albums with equal stable IDs.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities scopes the ordered key to library, kind and stable entity.</remarks>
    private static BsonDocument NativeEntityKeyId(Guid libraryId, NativeEntityKind kind, Guid stableEntityId) =>
        new() { ["LibraryId"] = libraryId, ["EntityKind"] = kind.ToString(), ["StableEntityId"] = stableEntityId };

    /// <summary>Validates an observed key before it can be inserted or returned from a scoped lookup.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract requires the full stable identity and native observation.</remarks>
    private static bool IsValidNativeKey(NativeEntityKey key) => key.LibraryId != Guid.Empty && key.LocalCatalogId != Guid.Empty &&
        key.StableEntityId != Guid.Empty && IsNativeKind(key.EntityKind) && key.NativeKey > 0 && key.LastObservedRevision >= 0 &&
        IsNativeDigest(key.NativeIdentityDigest);

    /// <summary>Recognizes the supported native owner pairs.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities recognizes exactly Item and Album.</remarks>
    private static bool IsNativeKind(NativeEntityKind kind) => kind is NativeEntityKind.Item or NativeEntityKind.Album;

    /// <summary>Checks the SHA-256 hexadecimal shape of a stored capability or native identity digest.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities refuses invalid digest fields.</remarks>
    private static bool IsNativeDigest(string value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
}
