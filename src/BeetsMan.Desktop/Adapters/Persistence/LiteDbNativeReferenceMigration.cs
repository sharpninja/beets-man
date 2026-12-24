using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore : INativeReferenceMigrationStore
{
    private const string NativeReferenceMigrationCommand = "ApproveNativeReferenceMigration";

    /// <inheritdoc />
    public Task<Outcome<NativeReferenceMigrationStatus>> ReadNativeReferenceMigrationStatusAsync(NativeReferenceMigrationScope scope,
        CancellationToken token) => OnLaneAsync<NativeReferenceMigrationStatus>(() =>
    {
        var row = database.GetCollection<BsonDocument>(NativeLibraryBindings).FindById(scope.ProfileId);
        if (row is null || ReadNativeBinding(row) is not { } binding)
            return new Outcome<NativeReferenceMigrationStatus>.Conflict("native-migration-binding-unavailable", null);
        if (binding.MigrationReviewId is not { } reviewId)
            return new Outcome<NativeReferenceMigrationStatus>.Success(new(!ReadLegacyReferences(scope, token).IsEmpty, null));
        if (ReadMigrationReceipt(scope.ProfileId, reviewId, token) is not { } receipt ||
            receipt.Review.Scope != scope || receipt.Review.LibraryId != binding.LibraryId ||
            receipt.Review.LocalCatalogId != binding.LocalCatalogId || receipt.BindingRevision > binding.Revision)
            return new Outcome<NativeReferenceMigrationStatus>.Conflict("native-migration-receipt-scope-mismatch", binding.Revision);
        return new Outcome<NativeReferenceMigrationStatus>.Success(new(false, receipt));
    }, token);

    /// <inheritdoc />
    public Task<Outcome<ImmutableArray<NativeLegacyReference>>> ReadLegacyReferencesAsync(NativeReferenceMigrationScope scope,
        CancellationToken token) => OnLaneAsync<ImmutableArray<NativeLegacyReference>>(
        () => new Outcome<ImmutableArray<NativeLegacyReference>>.Success(ReadLegacyReferences(scope, token)), token);

    /// <inheritdoc />
    public Task<Outcome<ImmutableArray<NativeMigrationRating>>> ReadMigrationRatingsAsync(Guid libraryId,
        ImmutableArray<Guid> trackIds, CancellationToken token) => OnLaneAsync<ImmutableArray<NativeMigrationRating>>(() =>
    {
        var ratings = ImmutableArray.CreateBuilder<NativeMigrationRating>();
        foreach (var id in trackIds)
        {
            token.ThrowIfCancellationRequested();
            if (ReadAcceptedNativeTrackRating(libraryId, id) is { } rating)
                ratings.Add(new(id, rating));
        }
        return new Outcome<ImmutableArray<NativeMigrationRating>>.Success(ratings.ToImmutable());
    }, token);

    /// <inheritdoc />
    public Task<Outcome<NativeReferenceMigrationReceipt?>> ReadNativeReferenceMigrationReceiptAsync(Guid profileId, Guid reviewId,
        CancellationToken token) => OnLaneAsync<NativeReferenceMigrationReceipt?>(
        () => new Outcome<NativeReferenceMigrationReceipt?>.Success(ReadMigrationReceipt(profileId, reviewId, token)), token);

    /// <inheritdoc />
    public Task<Outcome<NativeReferenceMigrationReceipt>> CommitNativeReferenceMigrationAsync(NativeReferenceMigrationReview review,
        CancellationToken token) => OnLaneAsync(() => Transact(() => CommitMigration(review, token), token), token);

    /// <inheritdoc />
    public Task<Outcome<NativeReferenceMigrationReceipt>> CompleteEmptyNativeReferenceMigrationAsync(NativeReferenceMigrationScope scope,
        CancellationToken token) => OnLaneAsync(() => Transact(() => CompleteEmptyMigration(scope, token), token), token);

    /// <summary>Durably confirms that this verified profile has no legacy effects requiring review.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-legacy-selection keeps native references created after setup out of a later legacy preview.</remarks>
    private Outcome<NativeReferenceMigrationReceipt> CompleteEmptyMigration(NativeReferenceMigrationScope scope, CancellationToken token)
    {
        var row = database.GetCollection<BsonDocument>(NativeLibraryBindings).FindById(scope.ProfileId);
        if (row is null || ReadNativeBinding(row) is not { } binding)
            return new Outcome<NativeReferenceMigrationReceipt>.Conflict("native-migration-binding-unavailable", null);
        if (binding.MigrationReviewId is { } reviewId)
            return ReadMigrationReceipt(scope.ProfileId, reviewId, token) is { } receipt &&
                receipt.Review.Scope == scope && receipt.Review.LibraryId == binding.LibraryId && receipt.Review.LocalCatalogId == binding.LocalCatalogId
                ? new Outcome<NativeReferenceMigrationReceipt>.Success(receipt)
                : new Outcome<NativeReferenceMigrationReceipt>.Conflict("native-migration-receipt-scope-mismatch", binding.Revision);
        if (!ReadLegacyReferences(scope, token).IsEmpty)
            return new Outcome<NativeReferenceMigrationReceipt>.Conflict("native-migration-review-required", binding.Revision);
        return CommitMigration(new(1, Guid.NewGuid(), scope, binding.LibraryId, binding.LocalCatalogId, binding.Revision, []), token);
    }

    /// <summary>Reads the scoped legacy app records in deterministic order without touching native state.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-legacy-selection pins full owner and source-track BSON before proposing any effect.</remarks>
    private ImmutableArray<NativeLegacyReference> ReadLegacyReferences(NativeReferenceMigrationScope scope, CancellationToken token)
    {
        var trackRows = MigrationTable(NativeLegacyReferenceKind.Rating).Find(Query.EQ("LibraryId", scope.LegacyLibraryId))
            .Where(row => row["_id"].IsGuid && row["Deleted"] != true)
            .ToDictionary(row => row["_id"].AsGuid, row => (Row: row, Digest: MigrationRowDigest(row)));
        var references = ImmutableArray.CreateBuilder<NativeLegacyReference>();
        foreach (var track in trackRows.Values.Where(track => track.Row["Rating"].IsInt32 && track.Row["Rating"].AsInt32 is >= 1 and <= 5))
        {
            var id = track.Row["_id"].AsGuid;
            references.Add(new(NativeLegacyReferenceKind.Rating, id.ToString("N"), id, id, null,
                ReadRelativePath(track.Row), track.Row["Rating"].AsInt32, track.Digest, track.Digest));
        }
        foreach (var row in MigrationTable(NativeLegacyReferenceKind.Playlist).Find(Query.EQ("LibraryId", scope.LegacyLibraryId)))
        {
            token.ThrowIfCancellationRequested();
            if (row["_id"].IsGuid && row["Deleted"] != true)
                AddEntries(row, NativeLegacyReferenceKind.Playlist, row["_id"].AsGuid.ToString("N"), row["Entries"]);
        }
        foreach (var row in MigrationTable(NativeLegacyReferenceKind.Draft).FindAll())
        {
            token.ThrowIfCancellationRequested();
            if (row["_id"].IsGuid && row["LibraryId"].IsNull && row["LocalCatalogId"].IsNull)
                AddEntries(row, NativeLegacyReferenceKind.Draft, row["_id"].AsGuid.ToString("N"), row["Entries"]);
        }
        if (scope.LegacySessionId != Guid.Empty &&
            MigrationTable(NativeLegacyReferenceKind.Queue).FindById(scope.LegacySessionId) is { } session)
            AddEntries(session, NativeLegacyReferenceKind.Queue, scope.LegacySessionId.ToString("N"), session["Queue"]);
        foreach (var row in MigrationTable(NativeLegacyReferenceKind.History).Find(Query.EQ("LibraryId", scope.LegacyLibraryId)))
        {
            token.ThrowIfCancellationRequested();
            if (row["_id"].IsGuid && row["Kind"].IsString && row["Kind"].AsString == nameof(CatalogEntityKind.Play) &&
                row["Deleted"] != true && row["TrackId"].IsGuid)
            {
                var id = row["_id"].AsGuid;
                AddReference(NativeLegacyReferenceKind.History, id.ToString("N"), id, row["TrackId"].AsGuid, null, MigrationRowDigest(row));
            }
        }
        foreach (var row in PendingRecords().Find(Query.EQ("OriginInstanceId", scope.ProfileId)))
        {
            token.ThrowIfCancellationRequested();
            if (row["_id"].IsString && !row["_id"].AsString.StartsWith("direct/", StringComparison.Ordinal) &&
                row["CommandType"].IsString && row["CommandType"].AsString == "SavePlaylist" &&
                row["State"].IsString && row["State"].AsString is "Pending" or "Conflicted" &&
                (row["LibraryId"].IsNull || MigrationGuidEquals(row["LibraryId"], scope.LegacyLibraryId)) && row["Payload"].IsDocument)
                AddEntries(row, NativeLegacyReferenceKind.PendingPlaylist, row["_id"].AsString, row["Payload"].AsDocument["Entries"]);
        }
        return [.. references.OrderBy(entry => entry.Kind).ThenBy(entry => entry.OwnerKey, StringComparer.Ordinal)];

        void AddEntries(BsonDocument owner, NativeLegacyReferenceKind kind, string ownerKey, BsonValue entries)
        {
            if (!entries.IsArray)
                return;
            var digest = MigrationRowDigest(owner);
            foreach (var value in entries.AsArray)
            {
                if (!value.IsDocument)
                    continue;
                var entry = value.AsDocument;
                if (entry["EntryId"].IsGuid && entry["TrackId"].IsGuid)
                    AddReference(kind, ownerKey, entry["EntryId"].AsGuid, entry["TrackId"].AsGuid,
                        entry["AlbumContextId"].IsGuid ? entry["AlbumContextId"].AsGuid : null, digest);
            }
        }

        void AddReference(NativeLegacyReferenceKind kind, string ownerKey, Guid id, Guid trackId, Guid? album, string digest)
        {
            var source = trackRows.GetValueOrDefault(trackId);
            references.Add(new(kind, ownerKey, id, trackId, album, ReadRelativePath(source.Row), null, digest, source.Digest));
        }
    }

    /// <summary>Applies one approved plan and reads back both its effects and durable receipt on the same storage transaction.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-legacy-selection retains source records on stale, cancelled, ambiguous or failed cutover.</remarks>
    private Outcome<NativeReferenceMigrationReceipt> CommitMigration(NativeReferenceMigrationReview review, CancellationToken token)
    {
        if (review.Version != 1 || review.ReviewId == Guid.Empty || review.Scope.ProfileId == Guid.Empty ||
            review.Scope.LegacyLibraryId == Guid.Empty || review.Entries.IsDefault)
            return new Outcome<NativeReferenceMigrationReceipt>.Invalid([new("invalid-native-migration-review")]);

        var digest = review.ComputeDigest();
        var scope = review.Scope;
        if (ReadMigrationReceipt(scope.ProfileId, review.ReviewId, token) is { } previous)
            return previous.ReviewDigest == digest
                ? new Outcome<NativeReferenceMigrationReceipt>.Success(previous)
                : new Outcome<NativeReferenceMigrationReceipt>.Conflict("native-migration-review-identity-reused", previous.BindingRevision);

        var bindings = database.GetCollection<BsonDocument>(NativeLibraryBindings);
        var row = bindings.FindById(scope.ProfileId);
        if (row is null || ReadNativeBinding(row) is not { } binding || binding.ProfileId != scope.ProfileId ||
            binding.LibraryId != review.LibraryId || binding.LocalCatalogId != review.LocalCatalogId ||
            binding.Revision != review.BindingRevision || binding.MigrationReviewId is not null || binding.Revision == long.MaxValue)
            return new Outcome<NativeReferenceMigrationReceipt>.Conflict("native-migration-binding-changed", null);

        var references = ReadLegacyReferences(scope, token);
        if (!references.SequenceEqual(review.Entries.Select(entry => entry.Source)))
            return new Outcome<NativeReferenceMigrationReceipt>.Conflict("native-migration-source-changed", binding.Revision);

        var eligible = review.Entries.Where(entry => entry.CanApply).ToArray();
        foreach (var entry in eligible)
        {
            token.ThrowIfCancellationRequested();
            if (!MatchesDestination(review, entry))
                return new Outcome<NativeReferenceMigrationReceipt>.Conflict("native-migration-destination-changed", binding.Revision);
        }

        var changes = eligible.GroupBy(entry => (entry.Source.Kind, entry.Source.OwnerKey));
        var archivePosition = 0;
        foreach (var group in changes)
        {
            token.ThrowIfCancellationRequested();
            if (!ApplyMigrationGroup(review, group.ToArray(), archivePosition++))
                return new Outcome<NativeReferenceMigrationReceipt>.Conflict("native-migration-effect-not-verified", binding.Revision);
        }

        row["MigrationReviewId"] = review.ReviewId;
        row["Revision"] = binding.Revision + 1;
        if (!bindings.Update(row) || bindings.FindById(scope.ProfileId) is not { } committedBinding ||
            ReadNativeBinding(committedBinding) is not { } verified || verified.Revision != binding.Revision + 1 ||
            verified.MigrationReviewId != review.ReviewId)
            return new Outcome<NativeReferenceMigrationReceipt>.DependencyFailure("native-migration-binding-readback-failed", true);

        var receipt = new NativeReferenceMigrationReceipt(review, digest, verified.Revision,
            eligible.Count(entry => entry.Disposition == NativeReferenceMigrationDisposition.Move),
            eligible.Count(entry => entry.Disposition == NativeReferenceMigrationDisposition.ReuseRating),
            review.Entries.Length - eligible.Length);
        SaveMigrationReceipt(receipt, archivePosition, token);
        return ReadMigrationReceipt(scope.ProfileId, review.ReviewId, token) is { } accepted && accepted.ReviewDigest == digest
            ? new Outcome<NativeReferenceMigrationReceipt>.Success(accepted)
            : new Outcome<NativeReferenceMigrationReceipt>.DependencyFailure("native-migration-receipt-readback-failed", true);
    }

    private bool MatchesDestination(NativeReferenceMigrationReview review, NativeReferenceMigrationEntry entry)
    {
        if (entry.Item is not { EntityKind: NativeEntityKind.Item } item || !IsSameMapping(item, review))
            return false;
        if (entry.Source.AlbumContextId is { } context)
            return entry.Album is { EntityKind: NativeEntityKind.Album } album && album.StableEntityId == context && IsSameMapping(album, review);
        return entry.Album is null;
    }

    private bool IsSameMapping(NativeEntityKey expected, NativeReferenceMigrationReview review)
    {
        if (expected.LibraryId != review.LibraryId || expected.LocalCatalogId != review.LocalCatalogId)
            return false;
        var row = database.GetCollection<BsonDocument>(NativeEntityKeys)
            .FindById(NativeEntityKeyId(expected.LibraryId, expected.EntityKind, expected.StableEntityId));
        return row is not null && ReadNativeKey(row) == expected;
    }

    /// <summary>Archives each original parent and applies only the reviewed occurrences, without altering their ordering or other fields.</summary>
    private bool ApplyMigrationGroup(NativeReferenceMigrationReview review, NativeReferenceMigrationEntry[] group, int position)
    {
        var first = group[0].Source;
        if (first.Kind == NativeLegacyReferenceKind.PendingPlaylist || !Guid.TryParseExact(first.OwnerKey, "N", out var owner))
            return false;
        var table = MigrationTable(first.Kind);
        var row = table.FindById(owner);
        if (row is null)
            return false;
        var original = BsonSerializer.Serialize(row);
        if (Convert.ToHexString(SHA256.HashData(original)) != first.OwnerDigest)
            return false;

        PendingRecords().Insert(new BsonDocument
        {
            ["_id"] = MigrationPartId(review.Scope.ProfileId, review.ReviewId, "original", position),
            ["CommandType"] = NativeReferenceMigrationCommand, ["State"] = "MigrationOriginal",
            ["Collection"] = table.Name, ["Owner"] = owner, ["Digest"] = first.OwnerDigest, ["Original"] = original
        });
        if (first.Kind == NativeLegacyReferenceKind.Rating)
            return group.Length == 1 && ApplyLegacyRating(review.LibraryId, group[0]);

        foreach (var entry in group)
        {
            if (!ApplyOccurrence(row, entry))
                return false;
        }
        if (first.Kind == NativeLegacyReferenceKind.Draft)
        {
            if (!row["LibraryId"].IsNull || !row["LocalCatalogId"].IsNull || row["Entries"].AsArray.Count != group.Length)
                return false;
            row["LibraryId"] = review.LibraryId;
            row["LocalCatalogId"] = review.LocalCatalogId;
        }
        if (first.Kind is NativeLegacyReferenceKind.Playlist or NativeLegacyReferenceKind.History &&
            review.LibraryId != review.Scope.LegacyLibraryId)
        {
            if (first.Kind == NativeLegacyReferenceKind.Playlist && group.Length != row["Entries"].AsArray.Count)
                return false;
            row["LibraryId"] = review.LibraryId;
        }
        return table.Update(row) && table.FindById(owner) is { } verified &&
            MigrationRowDigest(verified) == MigrationRowDigest(row);
    }

    private bool ApplyLegacyRating(Guid libraryId, NativeReferenceMigrationEntry entry)
    {
        var item = entry.Item!;
        var accepted = ReadAcceptedNativeTrackRating(libraryId, item.StableEntityId);
        var expected = new NativeAcceptedTrackRating(entry.Source.Rating, item.LastObservedRevision);
        if (accepted != entry.BeforeRating || !expected.IsValid())
            return false;
        if (entry.Disposition == NativeReferenceMigrationDisposition.ReuseRating)
            return accepted is not null && accepted.Rating == expected.Rating &&
                accepted.AcceptedTrackRevision <= expected.AcceptedTrackRevision;
        if (accepted is not null)
            return false;
        SaveAcceptedNativeTrackRating(libraryId, item.StableEntityId, expected);
        return ReadAcceptedNativeTrackRating(libraryId, item.StableEntityId) == expected;
    }

    private static bool ApplyOccurrence(BsonDocument row, NativeReferenceMigrationEntry entry)
    {
        var source = entry.Source;
        var target = entry.Item!.StableEntityId;
        if (source.Kind == NativeLegacyReferenceKind.History)
        {
            if (!MigrationGuidEquals(row["TrackId"], source.TrackId))
                return false;
            row["TrackId"] = target;
            return true;
        }

        var rows = row[source.Kind == NativeLegacyReferenceKind.Queue ? "Queue" : "Entries"].AsArray;
        var matches = rows.Where(value => value.IsDocument && MigrationGuidEquals(value.AsDocument["EntryId"], source.ReferenceId)).Take(2).ToArray();
        if (matches.Length != 1)
            return false;
        var occurrence = matches[0].AsDocument;
        if (!MigrationGuidEquals(occurrence["TrackId"], source.TrackId) || (source.AlbumContextId is { } album
            ? !MigrationGuidEquals(occurrence["AlbumContextId"], album) : !occurrence["AlbumContextId"].IsNull))
            return false;
        occurrence["TrackId"] = target;
        if (source.Kind == NativeLegacyReferenceKind.Queue && row["ActivePlay"].IsDocument &&
            MigrationGuidEquals(row["ActivePlay"].AsDocument["QueueEntryId"], source.ReferenceId))
        {
            var playing = row["ActivePlay"].AsDocument;
            if (!MigrationGuidEquals(playing["TrackId"], source.TrackId))
                return false;
            playing["TrackId"] = target;
        }
        return true;
    }

    /// <summary>Persists exact review entries independently so a library-wide review fits LiteDB document size limits.</summary>
    private void SaveMigrationReceipt(NativeReferenceMigrationReceipt receipt, int originalCount, CancellationToken token)
    {
        var review = receipt.Review;
        for (var index = 0; index < review.Entries.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            PendingRecords().Insert(new BsonDocument
            {
                ["_id"] = MigrationPartId(review.Scope.ProfileId, review.ReviewId, "entry", index),
                ["CommandType"] = NativeReferenceMigrationCommand, ["State"] = "MigrationEntry",
                ["Payload"] = JsonSerializer.Serialize(review.Entries[index], NativeReferenceMigrationJson.Default.NativeReferenceMigrationEntry)
            });
        }
        PendingRecords().Insert(new BsonDocument
        {
            ["_id"] = MigrationReceiptId(review.Scope.ProfileId, review.ReviewId),
            ["OriginInstanceId"] = review.Scope.ProfileId, ["OperationId"] = review.ReviewId, ["LibraryId"] = review.LibraryId,
            ["CommandType"] = NativeReferenceMigrationCommand, ["State"] = "MigrationApplied",
            ["Entries"] = review.Entries.Length, ["Originals"] = originalCount,
            ["Payload"] = JsonSerializer.Serialize(receipt with { Review = review with { Entries = [] } },
                NativeReferenceMigrationJson.Default.NativeReferenceMigrationReceipt)
        });
    }

    /// <summary>Reassembles and independently verifies the complete receipt and original row archives.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-legacy-selection recovers interrupted acknowledgments without repeating effects.</remarks>
    private NativeReferenceMigrationReceipt? ReadMigrationReceipt(Guid profileId, Guid reviewId, CancellationToken token)
    {
        var operations = PendingRecords();
        var row = operations.FindById(MigrationReceiptId(profileId, reviewId));
        if (row is null)
            return null;
        if (!IsMigrationPart(row, "MigrationApplied") || !MigrationGuidEquals(row["OriginInstanceId"], profileId) ||
            !MigrationGuidEquals(row["OperationId"], reviewId) ||
            !row["Entries"].IsInt32 || !row["Originals"].IsInt32 || !row["Payload"].IsString)
            throw new IOException("Invalid native migration receipt.");
        var receipt = DeserializeMigration(row["Payload"].AsString, NativeReferenceMigrationJson.Default.NativeReferenceMigrationReceipt);
        var review = receipt.Review;
        var count = row["Entries"].AsInt32;
        var originals = row["Originals"].AsInt32;
        if (review.Version != 1 || review.Scope.ProfileId != profileId || review.ReviewId != reviewId ||
            !MigrationGuidEquals(row["LibraryId"], review.LibraryId) || review.BindingRevision >= receipt.BindingRevision ||
            count < 0 || originals < 0 || originals > count)
            throw new IOException("Invalid native migration receipt scope.");
        var entries = ImmutableArray.CreateBuilder<NativeReferenceMigrationEntry>();
        for (var index = 0; index < count; index++)
        {
            token.ThrowIfCancellationRequested();
            var part = operations.FindById(MigrationPartId(profileId, reviewId, "entry", index));
            if (!IsMigrationPart(part, "MigrationEntry") || !part!["Payload"].IsString)
                throw new IOException("A native migration review entry is missing.");
            entries.Add(DeserializeMigration(part["Payload"].AsString, NativeReferenceMigrationJson.Default.NativeReferenceMigrationEntry));
        }
        var accepted = receipt with { Review = review with { Entries = entries.ToImmutable() } };
        if (receipt.ReviewDigest != accepted.Review.ComputeDigest() ||
            entries.Count(entry => entry.Disposition == NativeReferenceMigrationDisposition.Move) != receipt.Moved ||
            entries.Count(entry => entry.Disposition == NativeReferenceMigrationDisposition.ReuseRating) != receipt.Reused ||
            entries.Count(entry => !entry.CanApply) != receipt.Retained)
            throw new IOException("Invalid native migration receipt digest.");

        var expectedOriginals = entries.Where(entry => entry.CanApply).GroupBy(entry => (entry.Source.Kind, entry.Source.OwnerKey))
            .Select(group => group.First().Source).ToArray();
        if (expectedOriginals.Length != originals)
            throw new IOException("Invalid native migration archive count.");
        for (var index = 0; index < originals; index++)
        {
            token.ThrowIfCancellationRequested();
            var source = expectedOriginals[index];
            var part = operations.FindById(MigrationPartId(profileId, reviewId, "original", index));
            if (!IsMigrationPart(part, "MigrationOriginal") || part!["Digest"] != source.OwnerDigest || !part["Original"].IsBinary ||
                part["Collection"] != MigrationTable(source.Kind).Name || !part["Owner"].IsGuid ||
                part["Owner"].AsGuid.ToString("N") != source.OwnerKey ||
                Convert.ToHexString(SHA256.HashData(part["Original"].AsBinary)) != source.OwnerDigest)
                throw new IOException("A native migration original is missing or changed.");
        }
        return accepted;
    }

    private static TResult DeserializeMigration<TResult>(string payload, System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResult> type)
        where TResult : class
    {
        try { return JsonSerializer.Deserialize(payload, type) ?? throw new IOException("The native migration payload is empty."); }
        catch (JsonException exception) { throw new IOException("The native migration payload is invalid.", exception); }
    }

    private ILiteCollection<BsonDocument> MigrationTable(NativeLegacyReferenceKind kind) => kind switch
    {
        NativeLegacyReferenceKind.Rating => database.GetCollection<BsonDocument>("catalog_tracks"),
        NativeLegacyReferenceKind.Playlist => database.GetCollection<BsonDocument>("catalog_playlists"),
        NativeLegacyReferenceKind.Draft => database.GetCollection<BsonDocument>("playlist_drafts"),
        NativeLegacyReferenceKind.Queue => database.GetCollection<BsonDocument>("playback_sessions"),
        NativeLegacyReferenceKind.History => database.GetCollection<BsonDocument>("listening_records"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static bool MigrationGuidEquals(BsonValue observed, Guid expected) => observed.IsGuid && observed.AsGuid == expected;

    private static bool IsMigrationPart(BsonDocument? row, string state) =>
        row is not null && row["CommandType"] == NativeReferenceMigrationCommand && row["State"] == state;

    private static string MigrationReceiptId(Guid profileId, Guid reviewId) => $"native-reference-migration/{profileId:N}/{reviewId:N}";

    private static string MigrationPartId(Guid profileId, Guid reviewId, string kind, int position) =>
        $"{MigrationReceiptId(profileId, reviewId)}/{kind}/{position}";

    private static string? ReadRelativePath(BsonDocument? track) =>
        track is not null && track["RelativePath"].IsString ? track["RelativePath"].AsString : null;

    private static string MigrationRowDigest(BsonDocument row) => Convert.ToHexString(SHA256.HashData(BsonSerializer.Serialize(row)));
}
