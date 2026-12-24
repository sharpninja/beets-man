using System.Text.Json;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Adapters.Persistence;
using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using Xunit;
using static BeetsMan.Testing.NativeReplicaMappingAssertions;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Host.IntegrationTests;

/// <summary>Binds the approved scoped native rating transaction and authorization to both real database owners.</summary>
/// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories and TEST-NATIVELIBRARY-001#ac-mock-then-bind retain the ownership and independent readback checks established before implementation.</remarks>
public sealed partial class NativeTrackRatingRepositoryIntegrationTests
{
    private static readonly Guid Library = Guid.Parse("7e56302a-3591-482e-8bbf-db92eb642a02");
    private static readonly Guid Desktop = Guid.Parse("79c4c638-ca0f-4212-a3ac-8c81b80c5e76");
    private static readonly Guid Host = Guid.Parse("551aced2-e1a1-40ac-b91c-259b13f0c31e");
    private static readonly Guid Track = Guid.Parse("e6c620e8-22e1-4c9f-8a46-468f4b7304d0");
    private static readonly Guid OtherTrack = Guid.Parse("4aaddb50-1aa0-499b-86b7-99047d841569");
    private static readonly Guid Origin = Guid.Parse("26904a75-d645-4cfb-9cf3-d52448e07ea4");
    private static readonly Guid Agreement = Guid.Parse("0bfa3448-ed0c-43ac-97f5-6e80a21e2dc6");
    private static readonly Guid SetOperation = Guid.Parse("ab4e8db5-63e5-4e25-a322-7a0d93a499f0");
    private static readonly Guid ClearOperation = Guid.Parse("09694a3e-21d8-418c-9d37-cf15cc435a37");
    private static readonly Guid OtherOperation = Guid.Parse("7d7adf11-9b50-4806-af7b-7aaca7290aa3");
    private static readonly Guid OtherLibrary = Guid.Parse("9fe081ee-2ee5-40b7-a7f8-deccbf08910b");
    private static readonly Guid[] EligiblePeers = [Guid.Parse("93683b4d-28e4-42a5-a0be-802c791d913a"),
        Guid.Parse("dba9a328-941b-4ff4-bfa3-67dd5eea2de8")];
    private static readonly Guid InactivePeer = Guid.Parse("acfc144b-055b-43c9-934f-57ccebee4303");
    private static readonly Guid ForeignPeer = Guid.Parse("b78d8049-90d6-459d-a84c-bb2b5dcf462f");
    private const string Digest = "14E24475DF5BB55FB80C91F970F4EE4D8190DA4B8527ACF8563C6B389455DA0B";

    /// <summary>Reopens the Desktop native mapping, accepted value and receipt after stale, canceled, set, and clear requests.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-003#ac-track-rating and TR-RECORDS-ARCH-001#ac-litedb-repositories prove exact optimistic scope, explicit null, and unchanged native audio and legacy records.</remarks>
    [Fact]
    public async Task DesktopReopensExactCurrentNativeRatingAndOriginalReceipt()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-native-desktop-ratings-");
        var path = Path.Combine(root.FullName, "desktop.db");
        var native = Path.Combine(root.FullName, "beets.db");
        var audio = Path.Combine(root.FullName, "recording.flac");
        var profile = Guid.NewGuid();
        var target = new NativeTrackRatingTarget(Library, Desktop, Track, 31, Digest);
        var other = target with { StableTrackId = OtherTrack, NativeKey = 32 };
        var set = new NativeTrackRatingMutation(target, Origin, SetOperation, 34, 4);
        try
        {
            byte[] originalNative = [12, 13, 14];
            byte[] originalAudio = [21, 22, 23];
            File.WriteAllBytes(native, originalNative);
            File.WriteAllBytes(audio, originalAudio);
            using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: true))
            {
                var binding = (INativeLibraryBindingStore)store;
                DesktopResult(await binding.SaveNativeLibraryBindingAsync(new(profile, Library, Desktop, Path.Combine(root.FullName, "config.yaml"),
                    native, root.FullName, Digest, null, 0), 0, token));
                DesktopResult(await binding.SaveNativeEntityKeysAsync(profile, 1,
                    [new(new(Library, NativeEntityKind.Item, Track, Desktop, 31, 34, Digest), null),
                     new(new(Library, NativeEntityKind.Item, OtherTrack, Desktop, 32, 16, Digest), null)], token));
            }
            using (var db = new LiteDatabase(path))
                SeedAcceptedAndLegacyRows(db);

            using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false))
            {
                var ratings = (INativeTrackRatingStore)store;
                Assert.Equal(new NativeTrackRatingSnapshot(target, 34, null), DesktopResult(await ratings.ReadNativeTrackRatingAsync(target, token)));
                Assert.IsType<Outcome<NativeTrackRatingReceipt>.Invalid>(await ratings.SetNativeTrackRatingAsync(set with
                {
                    Target = target with { NativeKey = other.NativeKey }
                }, token));
                var stale = Assert.IsType<Outcome<NativeTrackRatingReceipt>.Conflict>(await ratings.SetNativeTrackRatingAsync(
                    set with { ExpectedTrackRevision = 16 }, token));
                Assert.Equal(("stale-track-rating", (long?)34), (stale.Code, stale.ActualRevision));
                Assert.IsType<Outcome<NativeTrackRatingReceipt>.Cancelled>(await ratings.SetNativeTrackRatingAsync(set, new CancellationToken(true)));
            }
            var interrupted = ReadOwner(path, target, 34, isHost: false);

            NativeTrackRatingReceipt accepted;
            using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false))
                accepted = DesktopResult(await ((INativeTrackRatingStore)store).SetNativeTrackRatingAsync(set, token));
            var reopened = ReadOwner(path, target, 34, isHost: false);
            AssertOwner(interrupted, reopened, path, other, 35, hostPosition: null);

            var clear = set with { OperationId = ClearOperation, ExpectedTrackRevision = 35, Rating = null };
            using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false))
            {
                var ratings = (INativeTrackRatingStore)store;
                Assert.Equal(new NativeAcceptedTrackRating(null, 36), DesktopResult(await ratings.SetNativeTrackRatingAsync(clear, token)).Accepted);
                Assert.IsType<Outcome<NativeTrackRatingReceipt>.Conflict>(await ratings.SetNativeTrackRatingAsync(set with { Rating = 3 }, token));
            }
            using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false))
            {
                var ratings = (INativeTrackRatingStore)store;
                Assert.Equal(accepted, DesktopResult(await ratings.SetNativeTrackRatingAsync(set, token)));
                var current = DesktopResult(await ratings.ReadNativeTrackRatingsAsync(Library, Desktop, [target, other], token));
                Assert.Equal(new NativeTrackRatingSnapshot(target, 36, new(null, 36)), current[0]);
                Assert.Equal(new NativeTrackRatingSnapshot(other, 16, new(2, 16)), current[1]);
                Assert.IsType<Outcome<NativeTrackRatingSnapshot>.Invalid>(await ratings.ReadNativeTrackRatingAsync(
                    target with { LocalCatalogId = Host }, token));
            }
            using (var db = new LiteDatabase(path))
            {
                var row = db.GetCollection<BsonDocument>("accepted_track_ratings").FindById(RatingId(target));
                Assert.True(row.ContainsKey("Rating") && row["Rating"].IsNull && row["AcceptedTrackRevision"].IsInt64);
                Assert.Equal(2, db.GetCollection<BsonDocument>("pending_operations").Count());
                AssertLegacyRows(db);
            }
            Assert.Equal(originalNative, File.ReadAllBytes(native));
            Assert.Equal(originalAudio, File.ReadAllBytes(audio));
        }
        finally { root.Delete(recursive: true); }
    }

    /// <summary>Reopens a registered Host after interruption and verifies the complete feed, exact deliveries, clear and replay.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories and FR-RECORDS-001#ac-replicate and ac-notify bind the ordered approved change set and exact authorized recipients.</remarks>
    [Fact]
    public async Task RegisteredHostCommitsExactlyOneRatingChangeAndAuthorizedDeliverySet()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-native-host-ratings-");
        var path = Path.Combine(root.FullName, "host.db");
        var target = new NativeTrackRatingTarget(Library, Host, Track, 31, Digest);
        var other = target with { StableTrackId = OtherTrack, NativeKey = 32 };
        var set = new NativeTrackRatingMutation(target, Origin, SetOperation, 34, 4);
        var caller = new AuthenticatedHostInstance(Library, Origin);
        var deliveryCollision = $"{Library:N}/41/{EligiblePeers[1]:N}";
        try
        {
            using (LiteDbHostPlaylistStore.Open(path, allowCreate: true)) { }
            using (var db = new LiteDatabase(path))
            {
                SeedHost(db, target, other, deliveryCollision);
                SeedAcceptedAndLegacyRows(db);
            }
            using (var store = LiteDbHostPlaylistStore.Open(path, allowCreate: false))
            {
                Assert.Equal(new NativeTrackRatingSnapshot(target, 34, null),
                    HostResult(await store.ReadNativeTrackRatingAsync(target, Agreement, 1, caller, token)));
                Assert.IsType<HostOutcome<NativeTrackRatingReceipt>.Forbidden>(await store.SetNativeTrackRatingAsync(set, Agreement, 2, caller, token));
                Assert.IsType<HostOutcome<NativeTrackRatingReceipt>.Forbidden>(await store.SetNativeTrackRatingAsync(set,
                    Agreement, 1, new(Library, EligiblePeers[0]), token));
                Assert.IsType<HostOutcome<NativeTrackRatingReceipt>.Rejected>(await store.SetNativeTrackRatingAsync(set with
                {
                    Target = target with { NativeKey = 32 }
                }, Agreement, 1, caller, token));
                var stale = Assert.IsType<HostOutcome<NativeTrackRatingReceipt>.Rejected>(
                    await store.SetNativeTrackRatingAsync(set with { ExpectedTrackRevision = 16 }, Agreement, 1, caller, token));
                Assert.Equal(("stale-track-rating", (long?)34, true), (stale.Code, stale.ActualRevision, stale.Conflict));
                Assert.IsType<HostOutcome<NativeTrackRatingReceipt>.Unavailable>(await store.SetNativeTrackRatingAsync(set, Agreement, 1, caller, token));
            }
            var interrupted = ReadOwner(path, target, 34, isHost: true);
            using (var db = new LiteDatabase(path))
            {
                Assert.Equal(40L, db.GetCollection<BsonDocument>("revision_heads").FindById(Library)["CurrentRevision"].AsInt64);
                Assert.Equal(0, db.GetCollection<BsonDocument>("revision_changes").Count());
                var deliveries = db.GetCollection<BsonDocument>("notification_deliveries");
                Assert.Equal(deliveryCollision, Assert.Single(deliveries.FindAll())["_id"].AsString);
                Assert.True(deliveries.Delete(deliveryCollision));
            }

            NativeTrackRatingReceipt accepted;
            using (var store = LiteDbHostPlaylistStore.Open(path, allowCreate: false))
                accepted = HostResult(await store.SetNativeTrackRatingAsync(set, Agreement, 1, caller, token));
            AssertOwner(interrupted, ReadOwner(path, target, 34, isHost: true), path, other, 41, 41);
            using (var store = LiteDbHostPlaylistStore.Open(path, allowCreate: false))
            {
                Assert.Equal(EligiblePeers, HostResult(await store.ReadPublicationAsync(Library, 41, token)).PendingRecipients.ToArray());
                var clear = set with { OperationId = ClearOperation, ExpectedTrackRevision = 41, Rating = null };
                Assert.Equal(new NativeAcceptedTrackRating(null, 42), HostResult(await store.SetNativeTrackRatingAsync(clear,
                    Agreement, 1, caller, token)).Accepted);
            }
            using (var store = LiteDbHostPlaylistStore.Open(path, allowCreate: false))
            {
                Assert.Equal(accepted, HostResult(await store.SetNativeTrackRatingAsync(set, Agreement, 1, caller, token)));
                Assert.Equal(new NativeTrackRatingSnapshot(target, 42, new(null, 42)),
                    HostResult(await store.ReadNativeTrackRatingAsync(target, Agreement, 1, caller, token)));
                var feed = (IHostCatalogReplication)store;
                var page = HostResult(await feed.ReadCatalogChangesAsync(Library, new(Library, EligiblePeers[0]), 40, 42, 2, token));
                Assert.Equal((40L, 42L, 42L), (page.AfterRevision, page.ThroughRevision, page.UpperRevision));
                CheckRatingRevision(page.Revisions[0], 41, SetOperation, 4);
                CheckRatingRevision(page.Revisions[1], 42, ClearOperation, null);
                var snapshot = HostResult(await feed.BeginCatalogSnapshotAsync(Library, new(Library, EligiblePeers[0]),
                    new(EligiblePeers[0], Guid.NewGuid(), 40, 10), token));
                Assert.Equal(42L, snapshot.UpperRevision);
                Assert.Equal(new[]
                {
                    new CatalogSnapshotRecord(16, new(CatalogEntityKind.TrackRating, CatalogEntityOperation.Upsert, OtherTrack,
                        new ReplicaNativeTrackRating(new(2, 16)))),
                    new CatalogSnapshotRecord(42, new(CatalogEntityKind.TrackRating, CatalogEntityOperation.Upsert, Track,
                        new ReplicaNativeTrackRating(new(null, 42))))
                }, snapshot.Records.Where(record => record.Change.Kind == CatalogEntityKind.TrackRating).ToArray());
                var notifications = HostResult(await feed.ReadCatalogNotificationsAsync(Library, new(Library, EligiblePeers[0]), 2, token));
                Assert.Equal(new long[] { 41, 42 }, notifications.PendingRevisions.ToArray());
                Assert.Empty(HostResult(await feed.ReadCatalogNotificationsAsync(Library, caller, 2, token)).PendingRevisions);
                Assert.IsType<HostOutcome<CatalogNotifications>.Forbidden>(await feed.ReadCatalogNotificationsAsync(Library,
                    new(Library, InactivePeer), 2, token));
                Assert.IsType<HostOutcome<CatalogNotifications>.Forbidden>(await feed.ReadCatalogNotificationsAsync(Library,
                    new(OtherLibrary, ForeignPeer), 2, token));
            }
            using (var db = new LiteDatabase(path))
            {
                var deliveries = db.GetCollection<BsonDocument>("notification_deliveries").FindAll().ToArray();
                foreach (var revision in new[] { 41L, 42L })
                    Assert.Equal(EligiblePeers, deliveries.Where(row => row["Revision"].AsInt64 == revision)
                        .Select(row => row["RecipientInstanceId"].AsGuid).Order().ToArray());
                Assert.Equal(4, deliveries.Length);
                Assert.Equal(90L, db.GetCollection<BsonDocument>("revision_heads").FindById(OtherLibrary)["CurrentRevision"].AsInt64);
                Assert.Equal(2, db.GetCollection<BsonDocument>("operation_receipts").Count());
                AssertLegacyRows(db);
            }
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(new ReplicaNativeTrackRating(new(null, 42))));
            Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("Accepted").GetProperty("Rating").ValueKind);
        }
        finally { root.Delete(recursive: true); }
    }

    /// <summary>Creates the exact approved active, origin, inactive and foreign host registration candidates.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories causes an independent late delivery failure after the other owning effects are staged.</remarks>
    private static void SeedHost(LiteDatabase db, NativeTrackRatingTarget target, NativeTrackRatingTarget other, string collision)
    {
        var registrations = db.GetCollection<BsonDocument>("registered_instances");
        foreach (var instance in EligiblePeers.Append(Origin).Append(InactivePeer).Append(ForeignPeer))
            registrations.Insert(new BsonDocument { ["_id"] = instance, ["LibraryId"] = instance == ForeignPeer ? OtherLibrary : Library,
                ["Status"] = instance == InactivePeer ? "Inactive" : "Active", ["Role"] = "Desktop" });
        db.GetCollection<BsonDocument>("native_replica_agreements").Insert(new BsonDocument
        {
            ["_id"] = new BsonDocument { ["LibraryId"] = Library, ["AgreementId"] = Agreement }, ["InstanceId"] = Origin,
            ["ScopeDigest"] = Digest, ["AgreementRevision"] = 1L, ["State"] = "Active"
        });
        foreach (var (record, revision) in new[] { (target, 34L), (other, 16L) })
            db.GetCollection<BsonDocument>("native_entity_keys").Insert(new BsonDocument
            {
                ["_id"] = EntityId(record), ["LibraryId"] = Library, ["EntityKind"] = "Item", ["StableEntityId"] = record.StableTrackId,
                ["NativeKey"] = record.NativeKey, ["NativeIdentityDigest"] = Digest, ["PublishedRevision"] = revision
            });
        var heads = db.GetCollection<BsonDocument>("revision_heads");
        heads.Insert(new BsonDocument { ["_id"] = Library, ["CurrentRevision"] = 40L, ["MinRetainedRevision"] = 0L });
        heads.Insert(new BsonDocument { ["_id"] = OtherLibrary, ["CurrentRevision"] = 90L, ["MinRetainedRevision"] = 0L });
        db.GetCollection<BsonDocument>("notification_deliveries").Insert(new BsonDocument { ["_id"] = collision, ["LibraryId"] = OtherLibrary });
    }

    /// <summary>Seeds an unrelated accepted rating and independent legacy catalog and favorite rows.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-legacy-selection retains unrelated app and native records.</remarks>
    private static void SeedAcceptedAndLegacyRows(LiteDatabase db)
    {
        db.GetCollection<BsonDocument>("accepted_track_ratings").Insert(new BsonDocument
        {
            ["_id"] = new BsonDocument { ["LibraryId"] = Library, ["StableTrackId"] = OtherTrack },
            ["Rating"] = 2, ["AcceptedTrackRevision"] = 16L
        });
        db.GetCollection<BsonDocument>("catalog_tracks").Insert(new BsonDocument
        {
            ["_id"] = Track, ["LibraryId"] = Library, ["Rating"] = 5, ["Revision"] = 5L, ["Title"] = "Recording", ["RelativePath"] = "recording.flac"
        });
        db.GetCollection<BsonDocument>("listening_records").Insert(new BsonDocument
        {
            ["_id"] = LibraryRecordIdentity.Favorite(Library, Track), ["LibraryId"] = Library, ["TrackId"] = Track, ["Kind"] = "Favorite", ["Revision"] = 6L
        });
    }

    /// <summary>Reopens persisted rating, mapping, receipt, and applicable feed independently of the mutation response.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories verifies each owning effect and detects partial persistence.</remarks>
    private static RatingOwnerObservation ReadOwner(string path, NativeTrackRatingTarget target, int baseline, bool isHost)
    {
        using var db = new LiteDatabase(path);
        var rating = db.GetCollection<BsonDocument>("accepted_track_ratings").FindById(RatingId(target));
        var mapping = db.GetCollection<BsonDocument>("native_entity_keys").FindById(EntityId(target));
        var operations = db.GetCollection<BsonDocument>(isHost ? "operation_receipts" : "pending_operations");
        var operation = operations.FindById($"{Origin:N}/{SetOperation:N}");
        var current = mapping[isHost ? "PublishedRevision" : "LastObservedRevision"].AsInt64;
        Assert.True(current >= baseline);
        var revision = current == baseline ? (int?)null : checked((int)current);
        var scope = new RatingScope(target.LibraryId, target.LocalCatalogId, target.StableTrackId);
        var accepted = rating is null ? null : new AcceptedRating(scope, SetOperation,
            rating["Rating"].IsInt32 ? rating["Rating"].AsInt32 : null, checked((int)rating["AcceptedTrackRevision"].AsInt64));
        var stored = operation is null ? null : JsonSerializer.Deserialize<NativeTrackRatingReceipt>(
            isHost ? operation["Receipt"].AsDocument["Result"].AsString : operation["RatingReceipt"].AsString);
        if (stored is not null)
        {
            Assert.Equal(target, stored.Target);
            Assert.Equal(Origin, stored.OriginInstanceId);
        }
        var receipt = stored is null ? null : new RatingIntent(stored.Target.StableTrackId, stored.OperationId, stored.Accepted.Rating,
            checked((int)stored.Accepted.AcceptedTrackRevision), "accepted");
        var feed = isHost ? db.GetCollection<BsonDocument>("revision_changes").FindOne(Query.EQ("OperationId", SetOperation)) : null;
        Assert.Equal(feed?["Revision"].AsInt64, stored?.HostFeedRevision);
        return new(accepted, revision, receipt, feed?["Revision"].AsInt64);
    }

    /// <summary>Uses the approved pre-code owner assertion against each independently reopened production database.</summary>
    /// <remarks>2026-12-05: TEST-NATIVELIBRARY-001#ac-mock-then-bind reuses the same scoped transaction witness against both stores.</remarks>
    private static void AssertOwner(RatingOwnerObservation interrupted, RatingOwnerObservation committed, string path,
        NativeTrackRatingTarget other, int revision, long? hostPosition)
    {
        using var db = new LiteDatabase(path);
        var otherRating = db.GetCollection<BsonDocument>("accepted_track_ratings").FindById(RatingId(other));
        var scope = new RatingScope(Library, other.LocalCatalogId, Track);
        var untouched = new AcceptedRating(scope with { Track = OtherTrack }, OtherOperation, 2, 16);
        RetainsScopedRatingTransaction(interrupted, committed,
            new(untouched.Key, OtherOperation, otherRating["Rating"].AsInt32, checked((int)otherRating["AcceptedTrackRevision"].AsInt64)), untouched,
            new(new(scope, SetOperation, 4, revision), revision, new(Track, SetOperation, 4, revision, "accepted"), hostPosition));
    }

    /// <summary>Checks the entire authenticated revision payload against the approved single rating effect.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories catches extra changes that preserve the expected first entry.</remarks>
    private static void CheckRatingRevision(CatalogFeedRevision revision, long position, Guid operation, int? rating)
    {
        Assert.Equal((position, Origin, operation), (revision.Revision, revision.OriginInstanceId, revision.OperationId));
        var expected = new CatalogFeedChange(CatalogEntityKind.TrackRating, CatalogEntityOperation.Upsert, Track,
            new ReplicaNativeTrackRating(new(rating, position)));
        Assert.Equal(expected, Assert.Single(revision.Changes));
    }

    /// <summary>Checks unrelated old catalog and favorite state after native writes.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-003#ac-track-rating preserves original ratings and favorites outside the exact native rating row.</remarks>
    private static void AssertLegacyRows(LiteDatabase db)
    {
        Assert.Equal(5, Assert.Single(db.GetCollection<BsonDocument>("catalog_tracks").FindAll())["Rating"].AsInt32);
        Assert.Equal("Favorite", Assert.Single(db.GetCollection<BsonDocument>("listening_records").FindAll())["Kind"].AsString);
    }

    /// <summary>Reconstructs the approved native Item key for independent readback.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities checks the persisted compound key.</remarks>
    private static BsonDocument EntityId(NativeTrackRatingTarget target) => new()
    {
        ["LibraryId"] = target.LibraryId, ["EntityKind"] = "Item", ["StableEntityId"] = target.StableTrackId
    };

    /// <summary>Reconstructs the approved rating key for independent readback.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities checks the persisted compound key.</remarks>
    private static BsonDocument RatingId(NativeTrackRatingTarget target) => new()
    {
        ["LibraryId"] = target.LibraryId, ["StableTrackId"] = target.StableTrackId
    };

    /// <summary>Extracts a successful independently checked desktop outcome.</summary>
    /// <remarks>2026-12-05: TEST-NATIVELIBRARY-001#ac-mock-then-bind verifies the real scoped repository.</remarks>
    private static T DesktopResult<T>(Outcome<T> result) => Assert.IsType<Outcome<T>.Success>(result).Value;

    /// <summary>Extracts a successful independently checked host outcome.</summary>
    /// <remarks>2026-12-05: TEST-NATIVELIBRARY-001#ac-mock-then-bind verifies the real registered repository.</remarks>
    private static T HostResult<T>(HostOutcome<T> result) => Assert.IsType<HostOutcome<T>.Success>(result).Value;
}
