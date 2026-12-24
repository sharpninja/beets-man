using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using Xunit;
using static BeetsMan.Testing.NativeLibraryEntryAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Exercises the approved legacy migration fixture against the real desktop transaction and CQRS binding.</summary>
/// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-legacy-selection and TEST-NATIVELIBRARY-001#ac-mock-then-bind use the same source and destination observations as LegacyProfileRequiresNativeSelection.</remarks>
public sealed class NativeReferenceMigrationBindingTests
{
    private static readonly Guid Library = Id(901);
    private static readonly Guid Catalog = Id(902);
    private static readonly Guid Profile = Id(903);
    private static readonly Guid LegacyPlaylist = Id(904);
    private static readonly Guid ForeignLibrary = Id(905);
    private static readonly Guid LegacySingle = Id(101);
    private static readonly Guid LegacyAlbumTrack = Id(102);
    private static readonly Guid LegacyAmbiguous = Id(103);
    private static readonly Guid NativeAlbumTrack = Id(201);
    private static readonly Guid NativeSingle = Id(202);
    private static readonly Guid StableAlbum = Id(203);
    private static readonly CatalogIdentity Destination = new(Library, Catalog);
    private static readonly RequestContext Request = new(Id(920), Profile);

    private static readonly LegacyReference[] Original =
    [
        new("playlist occurrence", 7, null, null, "held"),
        new("queue occurrence", 8, null, null, "held"),
        new("rating", 9, null, 4, "held"),
        new("history", 10, null, null, "held"),
        new("history", 11, null, null, "ambiguous")
    ];

    private static readonly LegacyReference[] Expected =
    [
        new("playlist occurrence", 7, 31, null, "mapped"),
        new("queue occurrence", 8, 31, null, "mapped"),
        new("rating", 9, 32, 4, "mapped"),
        new("history", 10, 32, null, "mapped")
    ];

    /// <summary>Commits a unique mapping, reuses an identical accepted rating, and retains conflicting or ambiguous values.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-legacy-selection pins cutover to the reviewed destination, leaves native assets intact, and returns one durable receipt after reopen.</remarks>
    [Theory]
    [InlineData(null, 16)]
    [InlineData(4, 16)]
    [InlineData(4, 15)]
    [InlineData(5, 16)]
    public async Task AppliesReviewedReferencesThroughOwningStoreAndRecoversAfterReopen(int? destinationRating, long acceptedRatingRevision)
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-native-legacy-binding-");
        try
        {
            var path = Path.Combine(root.FullName, "desktop.db");
            var music = Directory.CreateDirectory(Path.Combine(root.FullName, "music")).FullName;
            var config = Path.Combine(root.FullName, "native.yaml");
            var native = Path.Combine(root.FullName, "native.db");
            var audio = Path.Combine(music, "single.flac");
            File.WriteAllText(config, "effective-beets-config");
            File.WriteAllText(native, "existing-native-catalog");
            File.WriteAllText(audio, "existing-audio-bytes");
            var assets = Fingerprint(config, native, audio);
            var matchingSnapshot = Inspection(music);
            var worker = new FixtureWorker(matchingSnapshot);
            var scope = new NativeReferenceMigrationScope(Profile, Library, Profile, music);
            using (LiteDbDesktopPlaylistStore.Open(path, allowCreate: true)) { }
            var originals = SeedLegacy(path, destinationRating, acceptedRatingRevision);
            NativeReferenceMigrationReview reviewed;
            NativeReferenceMigrationReceipt accepted;
            bool selectionRequired;
            bool staleRejected;

            using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false))
            using (var handlers = new NativeReferenceMigrationHandlers(scope, store, store, worker))
            {
                var selection = await handlers.HandleAsync(new PreviewNativeReferenceMigration(), Context(), token);
                selectionRequired = Assert.IsType<Outcome<NativeReferenceMigrationReview>.Conflict>(selection).Code ==
                    "native-migration-binding-unavailable";
                INativeLibraryBindingStore bindings = store;
                var binding = Accepted(await bindings.SaveNativeLibraryBindingAsync(new(Profile, Library, Catalog, config, native,
                    music, Digest(100), null, 0), 0, token));
                Accepted(await bindings.SaveNativeEntityKeysAsync(Profile, binding.Revision,
                    [new(Key(NativeAlbumTrack, 31), null), new(Key(NativeSingle, 32), null),
                        new(Key(StableAlbum, 21, NativeEntityKind.Album), null)], token));
                Assert.True(Accepted(await handlers.HandleAsync(new GetNativeReferenceMigrationStatus(), Request, token)).RequiresReview);

                var abandoned = Accepted(await handlers.HandleAsync(new PreviewNativeReferenceMigration(), Context(), token));
                Assert.True(Accepted(await handlers.HandleAsync(new CancelNativeReferenceMigration(abandoned.ReviewId), Context(), token)));
                Assert.IsType<Outcome<NativeReferenceMigrationReceipt>.Conflict>(
                    await handlers.HandleAsync(new ApproveNativeReferenceMigration(abandoned.ReviewId, abandoned.ComputeDigest()), Context(), token));
                Assert.Null(Accepted(await store.ReadNativeReferenceMigrationReceiptAsync(Profile, abandoned.ReviewId, token)));

                var previous = Accepted(await handlers.HandleAsync(new PreviewNativeReferenceMigration(), Context(), token));
                worker.Current = matchingSnapshot with { Items = [.. matchingSnapshot.Items.Select(item =>
                    item.NativeKey == 31 ? item with { IdentityDigest = Digest(999) } : item)] };
                staleRejected = Assert.IsType<Outcome<NativeReferenceMigrationReceipt>.Conflict>(await handlers.HandleAsync(
                    new ApproveNativeReferenceMigration(previous.ReviewId, previous.ComputeDigest()), Context(), token)).Code ==
                    "native-migration-evidence-changed";
                Assert.Null(Accepted(await store.ReadNativeReferenceMigrationReceiptAsync(Profile, previous.ReviewId, token)));
            }

            Assert.Equal(originals, FingerprintLegacy(path));
            using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false))
            using (var handlers = new NativeReferenceMigrationHandlers(scope, store, store, worker))
            {
                worker.Current = matchingSnapshot;
                reviewed = Accepted(await handlers.HandleAsync(new PreviewNativeReferenceMigration(), Context(), token));
                var rating = Assert.Single(reviewed.Entries, entry => entry.Source.Kind == NativeLegacyReferenceKind.Rating);
                Assert.Equal(destinationRating switch
                {
                    4 => NativeReferenceMigrationDisposition.ReuseRating,
                    5 => NativeReferenceMigrationDisposition.RatingConflict,
                    _ => NativeReferenceMigrationDisposition.Move
                }, rating.Disposition);
                var playlist = Assert.Single(reviewed.Entries, entry => entry.Source.Kind == NativeLegacyReferenceKind.Playlist);
                Assert.Equal(StableAlbum, playlist.Album?.StableEntityId);
                var queue = Assert.Single(reviewed.Entries, entry => entry.Source.Kind == NativeLegacyReferenceKind.Queue);
                Assert.Null(queue.Album);
                accepted = Accepted(await handlers.HandleAsync(new ApproveNativeReferenceMigration(reviewed.ReviewId, reviewed.ComputeDigest()),
                    Context(), token));
                Assert.Equal(destinationRating is null ? 4 : 3, accepted.Moved);
                Assert.Equal(destinationRating == 4 ? 1 : 0, accepted.Reused);
                Assert.Equal(destinationRating == 5 ? 2 : 1, accepted.Retained);
            }

            using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false))
            using (var handlers = new NativeReferenceMigrationHandlers(scope, store, store, worker))
            {
                worker.Current = matchingSnapshot with { Items = [] };
                var replay = Accepted(await handlers.HandleAsync(new ApproveNativeReferenceMigration(reviewed.ReviewId, reviewed.ComputeDigest()),
                    Context(), token));
                Assert.Equal(accepted.ReviewDigest, replay.ReviewDigest);
                Assert.Equal(accepted.BindingRevision, replay.BindingRevision);
                Assert.Equal(accepted.Review.Entries.ToArray(), replay.Review.Entries.ToArray());
                var status = Accepted(await handlers.HandleAsync(new GetNativeReferenceMigrationStatus(), Request, token));
                Assert.False(status.RequiresReview);
                Assert.Equal(accepted.ReviewDigest, status.Receipt?.ReviewDigest);
            }

            Assert.Equal(assets, Fingerprint(config, native, audio));
            Assert.Equal(0, worker.ReadsAfterCommitBoundary);
            using var database = new LiteDatabase(path);
            var rawPlaylists = database.GetCollection<BsonDocument>("catalog_playlists");
            var playlistOccurrence = rawPlaylists.FindById(LegacyPlaylist)["Entries"].AsArray[0].AsDocument;
            var queueOwner = database.GetCollection<BsonDocument>("playback_sessions").FindById(Profile);
            var queueOccurrence = queueOwner["Queue"].AsArray[0].AsDocument;
            var plays = database.GetCollection<BsonDocument>("listening_records");
            var ratings = database.GetCollection<BsonDocument>("accepted_track_ratings");
            var outbox = database.GetCollection<BsonDocument>("pending_operations");
            Assert.Equal(NativeAlbumTrack, playlistOccurrence["TrackId"].AsGuid);
            Assert.Equal(StableAlbum, playlistOccurrence["AlbumContextId"].AsGuid);
            Assert.Equal(Id(7), playlistOccurrence["EntryId"].AsGuid);
            Assert.Equal(Id(8), queueOccurrence["EntryId"].AsGuid);
            Assert.False(queueOccurrence.ContainsKey("AlbumContextId"));
            Assert.Equal(NativeAlbumTrack, queueOwner["ActivePlay"].AsDocument["TrackId"].AsGuid);
            Assert.Equal(NativeAlbumTrack, queueOccurrence["TrackId"].AsGuid);
            Assert.Equal(NativeSingle, plays.FindById(Id(10))["TrackId"].AsGuid);
            Assert.Equal(LegacyAmbiguous, plays.FindById(Id(11))["TrackId"].AsGuid);
            Assert.Equal(ForeignLibrary, plays.FindById(Id(411))["LibraryId"].AsGuid);
            Assert.Equal(4, database.GetCollection<BsonDocument>("catalog_tracks").FindById(LegacySingle)["Rating"].AsInt32);
            Assert.Equal(destinationRating ?? 4, ratings.FindById(RatingKey(Library, NativeSingle))["Rating"].AsInt32);
            Assert.Equal(acceptedRatingRevision, ratings.FindById(RatingKey(Library, NativeSingle))["AcceptedTrackRevision"].AsInt64);
            Assert.Equal(2, ratings.FindById(RatingKey(ForeignLibrary, Id(410)))["Rating"].AsInt32);
            Assert.Single(outbox.Find(Query.EQ("State", "MigrationApplied")));
            Assert.Empty(outbox.Find(Query.EQ("State", "Pending")));

            if (destinationRating is null)
            {
                var originalReferences = ReadArchivedReferences(outbox, plays.FindById(Id(11)));
                var mapped = ReadMappedReferences(playlistOccurrence, queueOccurrence, ratings.FindById(RatingKey(Library, NativeSingle)), plays.FindById(Id(10)));
                var display = new LegacyReview(reviewed.ReviewId, Destination, [.. reviewed.Entries.Where(entry => entry.CanApply)
                    .Select(ToObservation).OrderBy(entry => entry.LegacyId)], [.. reviewed.Entries.Where(entry => !entry.CanApply).Select(ToObservation)]);
                MigratesOnlyReviewedReferences(new(selectionRequired, [], mapped, [ToObservation(reviewed.Entries.Single(entry => !entry.CanApply))],
                    originalReferences, outbox.Count(Query.EQ("State", "Pending")), display, staleRejected,
                    plays.FindById(Id(411))["TrackId"].AsGuid == Id(412)), Original, Expected, [Original[4]]);
            }
        }
        finally { root.Delete(recursive: true); }
    }

    private static LegacyReference[] ReadArchivedReferences(ILiteCollection<BsonDocument> outbox, BsonDocument unresolved)
    {
        var original = outbox.Find(Query.EQ("State", "MigrationOriginal")).ToDictionary(row => row["Collection"].AsString,
            row => BsonSerializer.Deserialize(row["Original"].AsBinary));
        return
        [
            new("playlist occurrence", ObserveLegacyId(original["catalog_playlists"]["Entries"].AsArray[0].AsDocument["EntryId"].AsGuid),
                null, null, "held"),
            new("queue occurrence", ObserveLegacyId(original["playback_sessions"]["Queue"].AsArray[0].AsDocument["EntryId"].AsGuid),
                null, null, "held"),
            new("rating", 9, null, original["catalog_tracks"]["Rating"].AsInt32, "held"),
            new("history", ObserveLegacyId(original["listening_records"]["_id"].AsGuid), null, null, "held"),
            new("history", ObserveLegacyId(unresolved["_id"].AsGuid), null, null, "ambiguous")
        ];
    }

    private static LegacyReference[] ReadMappedReferences(BsonDocument playlist, BsonDocument queue, BsonDocument rating, BsonDocument history) =>
    [
        new("playlist occurrence", ObserveLegacyId(playlist["EntryId"].AsGuid), ObserveNativeKey(playlist["TrackId"].AsGuid), null, "mapped"),
        new("queue occurrence", ObserveLegacyId(queue["EntryId"].AsGuid), ObserveNativeKey(queue["TrackId"].AsGuid), null, "mapped"),
        new("rating", 9, ObserveNativeKey(rating["_id"].AsDocument["StableTrackId"].AsGuid), rating["Rating"].AsInt32, "mapped"),
        new("history", ObserveLegacyId(history["_id"].AsGuid), ObserveNativeKey(history["TrackId"].AsGuid), null, "mapped")
    ];

    private static LegacyReference ToObservation(NativeReferenceMigrationEntry entry) => entry.Source.Kind switch
    {
        NativeLegacyReferenceKind.Playlist => new("playlist occurrence", ObserveLegacyId(entry.Source.ReferenceId),
            (int?)entry.Item?.NativeKey, null, "mapped"),
        NativeLegacyReferenceKind.Queue => new("queue occurrence", ObserveLegacyId(entry.Source.ReferenceId),
            (int?)entry.Item?.NativeKey, null, "mapped"),
        NativeLegacyReferenceKind.Rating => new("rating", 9, (int?)entry.Item?.NativeKey, entry.Source.Rating, "mapped"),
        _ => new("history", ObserveLegacyId(entry.Source.ReferenceId), (int?)entry.Item?.NativeKey,
            null, entry.CanApply ? "mapped" : "ambiguous")
    };

    private static string[] SeedLegacy(string path, int? destinationRating, long acceptedRatingRevision)
    {
        using (var database = new LiteDatabase(path))
        {
            var tracks = database.GetCollection<BsonDocument>("catalog_tracks");
            tracks.Insert(Track(LegacyAlbumTrack, "album/first.flac", null));
            tracks.Insert(Track(LegacySingle, "single.flac", 4));
            tracks.Insert(Track(LegacyAmbiguous, "ambiguous.flac", null));
            database.GetCollection<BsonDocument>("catalog_playlists").Insert(new BsonDocument
            {
                ["_id"] = LegacyPlaylist, ["LibraryId"] = Library, ["Entries"] = new BsonArray
                {
                    new BsonDocument { ["EntryId"] = Id(7), ["TrackId"] = LegacyAlbumTrack, ["AlbumContextId"] = StableAlbum }
                }
            });
            database.GetCollection<BsonDocument>("playback_sessions").Insert(new BsonDocument
            {
                ["_id"] = Profile, ["ActivePlay"] = new BsonDocument { ["QueueEntryId"] = Id(8), ["TrackId"] = LegacyAlbumTrack, ["PlayId"] = Id(20) },
                ["Queue"] = new BsonArray { new BsonDocument { ["EntryId"] = Id(8), ["TrackId"] = LegacyAlbumTrack } }
            });
            var plays = database.GetCollection<BsonDocument>("listening_records");
            plays.Insert(Play(10, Library, LegacySingle));
            plays.Insert(Play(11, Library, LegacyAmbiguous));
            plays.Insert(Play(411, ForeignLibrary, Id(412)));
            var ratings = database.GetCollection<BsonDocument>("accepted_track_ratings");
            if (destinationRating is { } stars)
                ratings.Insert(Rating(Library, NativeSingle, stars, acceptedRatingRevision));
            ratings.Insert(Rating(ForeignLibrary, Id(410), 2));
        }
        return FingerprintLegacy(path);
    }

    private static string[] FingerprintLegacy(string path)
    {
        using var database = new LiteDatabase(path);
        return [.. new[] { "catalog_tracks", "catalog_playlists", "playback_sessions", "listening_records", "accepted_track_ratings", "pending_operations" }
            .SelectMany(name => database.GetCollection<BsonDocument>(name).FindAll().Select(row => Hash(BsonSerializer.Serialize(row))))];
    }

    private static BsonDocument Track(Guid id, string path, int? rating) => new()
    {
        ["_id"] = id, ["LibraryId"] = Library, ["RelativePath"] = path,
        ["Rating"] = rating is { } stars ? new BsonValue(stars) : BsonValue.Null
    };

    private static BsonDocument Play(int id, Guid library, Guid track) => new()
    {
        ["_id"] = Id(id), ["LibraryId"] = library, ["Kind"] = "Play", ["TrackId"] = track, ["PlayedAtUtcTicks"] = 620L
    };

    private static BsonDocument Rating(Guid library, Guid stable, int stars, long revision = 16) => new()
    {
        ["_id"] = RatingKey(library, stable), ["Rating"] = stars, ["AcceptedTrackRevision"] = revision
    };

    private static BsonDocument RatingKey(Guid library, Guid stable) => new() { ["LibraryId"] = library, ["StableTrackId"] = stable };

    private static NativeEntityKey Key(Guid stable, long nativeKey, NativeEntityKind kind = NativeEntityKind.Item) =>
        new(Library, kind, stable, Catalog, nativeKey, 16, Digest(nativeKey));

    private static NativeCatalogInspection Inspection(string music) => new(new("2.14.1", "3.13", Digest(100), true, true),
        new([], music, [], "copy", "MusicBrainz"), [Entity(21, null, null, NativeEntityKind.Album)],
        [Entity(31, "album/first.flac", 21), Entity(32, "single.flac", null), Entity(33, "ambiguous.flac", null), Entity(34, "ambiguous.flac", null)]);

    private static NativeEntityRecord Entity(long key, string? audio, long? album, NativeEntityKind kind = NativeEntityKind.Item) =>
        new(kind, key, "Native record", "Cedar", "First Arrival", "Cedar", album, audio, "Rock", 2026, 1, 1, 60, Digest(key), []);

    private static CommandContext Context() => new(Request, Guid.NewGuid());
    private static Guid Id(int value) => Guid.Parse($"00000000-0000-0000-0000-{value:D12}");
    private static int ObserveLegacyId(Guid value) => int.Parse(value.ToString("N").AsSpan(20), System.Globalization.CultureInfo.InvariantCulture);
    private static int ObserveNativeKey(Guid value) => value == NativeAlbumTrack ? 31 : value == NativeSingle ? 32 : -1;
    private static string Digest(long value) => value.ToString("X64", System.Globalization.CultureInfo.InvariantCulture);
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static string[] Fingerprint(params string[] paths) => [.. paths.Select(path => Hash(File.ReadAllBytes(path)))];

    private static T Accepted<T>(Outcome<T> result) => Assert.IsType<Outcome<T>.Success>(result).Value;

    private sealed class FixtureWorker(NativeCatalogInspection inspection) : INativeLibraryWorker
    {
        public NativeCatalogInspection Current { get; set; } = inspection;
        public int ReadsAfterCommitBoundary { get; private set; }

        public Task<NativeWorkerReply> ExecuteAsync(NativeWorkerRequest request, CancellationToken cancellationToken)
        {
            Assert.Equal(NativeWorkerOperation.Inspect, request.Operation);
            if (Current.Items.Length == 0)
                ReadsAfterCommitBoundary++;
            return Task.FromResult(new NativeWorkerReply(NativeWorkerStatus.Success, Inspection: Current));
        }
    }
}
