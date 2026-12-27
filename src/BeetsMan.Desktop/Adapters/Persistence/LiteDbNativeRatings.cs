using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Transacts app-owned ratings against the current Desktop native Item mapping.</summary>
/// <remarks>2026-12-05: FR-LIBRARY-003#ac-track-rating and TR-RECORDS-ARCH-001#ac-litedb-repositories retain exact rating and replay independently of beets metadata.</remarks>
public sealed partial class LiteDbDesktopPlaylistStore : INativeTrackRatingStore
{
    private const string NativeRatingCollection = "accepted_track_ratings";
    private const string NativeRatingCommand = "SetNativeTrackRating";

    /// <inheritdoc />
    /// <remarks>2026-12-05: FR-LIBRARY-003#ac-track-rating joins one exact native Item to its accepted app-owned value.</remarks>
    Task<Outcome<NativeTrackRatingSnapshot>> INativeTrackRatingStore.ReadNativeTrackRatingAsync(NativeTrackRatingTarget target,
        CancellationToken cancellationToken) => OnLaneAsync<NativeTrackRatingSnapshot>(() =>
    {
        if (target is null || !target.IsValid())
            return new Outcome<NativeTrackRatingSnapshot>.Invalid([new("invalid-native-track-rating-target")]);
        if (!OwnsNativeCatalog(target.LibraryId, target.LocalCatalogId) || FindExactNativeRatedItem(target) is not { } mapping)
            return MissingRating<NativeTrackRatingSnapshot>();
        return new Outcome<NativeTrackRatingSnapshot>.Success(ReadNativeRatingSnapshot(target, mapping));
    }, cancellationToken);

    /// <inheritdoc />
    /// <remarks>2026-12-05: FR-LIBRARY-003#ac-track-rating uses the same scoped mapping and rating view for a complete browse read.</remarks>
    Task<Outcome<ImmutableArray<NativeTrackRatingSnapshot>>> INativeTrackRatingStore.ReadNativeTrackRatingsAsync(Guid libraryId,
        Guid localCatalogId, ImmutableArray<NativeTrackRatingTarget> targets, CancellationToken cancellationToken) =>
        OnLaneAsync<ImmutableArray<NativeTrackRatingSnapshot>>(() =>
    {
        if (libraryId == Guid.Empty || localCatalogId == Guid.Empty || targets.IsDefault || targets.Any(target =>
                target is null || !target.IsValid() || target.LibraryId != libraryId || target.LocalCatalogId != localCatalogId))
            return new Outcome<ImmutableArray<NativeTrackRatingSnapshot>>.Invalid([new("invalid-native-track-rating-scope")]);
        if (!OwnsNativeCatalog(libraryId, localCatalogId))
            return MissingRating<ImmutableArray<NativeTrackRatingSnapshot>>();

        var snapshots = ImmutableArray.CreateBuilder<NativeTrackRatingSnapshot>();
        foreach (var target in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (FindExactNativeRatedItem(target) is { } mapping)
                snapshots.Add(ReadNativeRatingSnapshot(target, mapping));
        }
        return new Outcome<ImmutableArray<NativeTrackRatingSnapshot>>.Success(snapshots.ToImmutable());
    }, cancellationToken);

    /// <inheritdoc />
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories commits the exact accepted native rating on the existing Desktop transaction lane.</remarks>
    Task<Outcome<NativeTrackRatingReceipt>> INativeTrackRatingStore.SetNativeTrackRatingAsync(NativeTrackRatingMutation mutation,
        CancellationToken cancellationToken) => OnLaneAsync(() => Transact(() => SetNativeRating(mutation), cancellationToken), cancellationToken);

    /// <summary>Compares the pinned Item and its current revision, then commits the scoped rating and receipt.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-003#ac-track-rating rejects stale or reused Item keys and TR-RECORDS-ARCH-001#ac-litedb-repositories commits every effect within one owning transaction.</remarks>
    private Outcome<NativeTrackRatingReceipt> SetNativeRating(NativeTrackRatingMutation mutation)
    {
        if (mutation is null || !mutation.IsValid())
            return new Outcome<NativeTrackRatingReceipt>.Invalid([new("invalid-native-track-rating")]);
        var target = mutation.Target with { NativeIdentityDigest = mutation.Target.NativeIdentityDigest.ToUpperInvariant() };
        if (!OwnsNativeCatalog(target.LibraryId, target.LocalCatalogId))
            return MissingRating<NativeTrackRatingReceipt>();

        var scope = new LibraryBatchScope(target.LibraryId, mutation.OriginInstanceId);
        var operations = database.GetCollection<BsonDocument>("pending_operations");
        var intent = JsonSerializer.Serialize(mutation with { Target = target });
        if (operations.FindById(OperationId(new(scope.OriginInstanceId, mutation.OperationId))) is { } prior)
        {
            try { return ReadRatingReceipt<NativeTrackRatingReceipt>(prior, scope, NativeRatingCommand, intent); }
            catch (System.Text.Json.JsonException)
            {
                return new Outcome<NativeTrackRatingReceipt>.DependencyFailure("native-track-rating-receipt-invalid", false);
            }
        }

        if (FindExactNativeRatedItem(target) is not { } mapping)
            return MissingRating<NativeTrackRatingReceipt>();
        if (mapping.LastObservedRevision != mutation.ExpectedTrackRevision)
            return new Outcome<NativeTrackRatingReceipt>.Conflict("stale-track-rating", mapping.LastObservedRevision);
        _ = ReadNativeRatingSnapshot(target, mapping);

        long revision;
        try { revision = AdvanceLocalCatalogRevision(target.LibraryId, mapping.LastObservedRevision); }
        catch (OverflowException)
        {
            return new Outcome<NativeTrackRatingReceipt>.Conflict("track-rating-revision-exhausted", mapping.LastObservedRevision);
        }
        var accepted = new NativeAcceptedTrackRating(mutation.Rating, revision);
        var receipt = new NativeTrackRatingReceipt(target, scope.OriginInstanceId, mutation.OperationId, accepted, HostFeedRevision: null);
        SaveAcceptedNativeTrackRating(target.LibraryId, target.StableTrackId, accepted);
        if (!database.GetCollection<BsonDocument>(NativeEntityKeys).Update(WriteNativeKey(mapping with { LastObservedRevision = revision })))
            return new Outcome<NativeTrackRatingReceipt>.DependencyFailure("native-track-rating-mapping-unavailable", false);
        SaveRatingReceipt(operations, scope, mutation.OperationId, NativeRatingCommand, intent, receipt);
        return new Outcome<NativeTrackRatingReceipt>.Success(receipt);
    }

    /// <summary>Checks that the selected local catalog still belongs to the supplied stable library.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories rejects cross-library native rating reads and effects.</remarks>
    /// <remarks>2026-12-27: Reuse the verified native binding for TR-TRACKVERSION-ARCH-001#ac-contract.</remarks>
    private bool OwnsNativeCatalog(Guid libraryId, Guid localCatalogId)
    {
        var row = database.GetCollection<BsonDocument>(NativeLibraryBindings).FindOne(Query.EQ("LocalCatalogId", localCatalogId));
        return row is not null && ReadNativeBinding(row)?.LibraryId == libraryId;
    }

    /// <summary>Resolves the latest mapped native Item and checks its native key and identity digest.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories keeps the optimistic check on the current native mapping.</remarks>
    private NativeEntityKey? FindExactNativeRatedItem(NativeTrackRatingTarget target)
    {
        var row = database.GetCollection<BsonDocument>(NativeEntityKeys)
            .FindById(NativeEntityKeyId(target.LibraryId, NativeEntityKind.Item, target.StableTrackId));
        if (row is null)
            return null;
        var key = ReadNativeKey(row) ?? throw new IOException("Invalid native Item mapping in the app database.");
        return key.LocalCatalogId == target.LocalCatalogId && key.NativeKey == target.NativeKey &&
            string.Equals(key.NativeIdentityDigest, target.NativeIdentityDigest, StringComparison.OrdinalIgnoreCase) ? key : null;
    }

    /// <summary>Joins the exact native Item and app-owned accepted rating inside the current database lane.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-003#ac-track-rating allows accepted rating revisions older than newer native observations.</remarks>
    private NativeTrackRatingSnapshot ReadNativeRatingSnapshot(NativeTrackRatingTarget target, NativeEntityKey mapping)
    {
        var accepted = ReadAcceptedNativeTrackRating(target.LibraryId, target.StableTrackId);
        if (accepted?.AcceptedTrackRevision > mapping.LastObservedRevision)
            throw new IOException("Accepted rating revision exceeds its mapped native Item revision.");
        return new(target with { NativeIdentityDigest = mapping.NativeIdentityDigest }, mapping.LastObservedRevision, accepted);
    }

    /// <summary>Reads the accepted app-owned rating on the active lane or enclosing migration transaction.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-legacy-selection and TR-RECORDS-ARCH-001#ac-litedb-c4-entities retain typed explicit clears.</remarks>
    private NativeAcceptedTrackRating? ReadAcceptedNativeTrackRating(Guid libraryId, Guid stableTrackId)
    {
        var row = database.GetCollection<BsonDocument>(NativeRatingCollection).FindById(NativeRatingId(libraryId, stableTrackId));
        if (row is null)
            return null;
        if (!row.ContainsKey("Rating") || !(row["Rating"].IsNull || row["Rating"].IsInt32) || !row["AcceptedTrackRevision"].IsInt64)
            throw new IOException("Invalid accepted rating in the app database.");
        var accepted = new NativeAcceptedTrackRating(row["Rating"].IsInt32 ? row["Rating"].AsInt32 : null,
            row["AcceptedTrackRevision"].AsInt64);
        return accepted.IsValid() ? accepted : throw new IOException("Invalid accepted rating in the app database.");
    }

    /// <summary>Writes the exact accepted rating on the active owning transaction.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-legacy-selection and TR-RECORDS-ARCH-001#ac-litedb-c4-entities store no legacy rows or native metadata.</remarks>
    private void SaveAcceptedNativeTrackRating(Guid libraryId, Guid stableTrackId, NativeAcceptedTrackRating rating) =>
        database.GetCollection<BsonDocument>(NativeRatingCollection).Upsert(new BsonDocument
        {
            ["_id"] = NativeRatingId(libraryId, stableTrackId), ["AcceptedTrackRevision"] = rating.AcceptedTrackRevision,
            ["Rating"] = rating.Rating is { } stars ? new BsonValue(stars) : BsonValue.Null
        });

    /// <summary>Builds the pinned owner key for an accepted star rating.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities scopes persistent ratings to a library and stable track.</remarks>
    private static BsonDocument NativeRatingId(Guid libraryId, Guid stableTrackId) => new()
    {
        ["LibraryId"] = libraryId, ["StableTrackId"] = stableTrackId
    };
}
