using System.Collections.Immutable;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using Xunit;
using static BeetsMan.Testing.NativeLibraryEntryAssertions;
using static BeetsMan.Testing.NativeReplicaMappingAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Binds the approved native identity observations to the production desktop LiteDB repository.</summary>
/// <remarks>2026-12-05: TEST-NATIVELIBRARY-001#ac-mock-then-bind and TR-RECORDS-ARCH-001#ac-litedb-c4-entities verify the binding and mapping without duplicating native rows.</remarks>
public sealed class NativeLibraryBindingStoreTests
{
    private static readonly CatalogIdentity Local = new(Guid.Parse("20dcaeae-02ee-48bd-a491-026bacf079f9"),
        Guid.Parse("acacbce6-9b27-4f7c-881d-cc09174c8167"));
    private static readonly CatalogIdentity Foreign = new(Guid.Parse("5f5cdc24-e7b3-4f50-a86b-a26d194f7ec7"),
        Guid.Parse("f11f3438-c15d-4dfc-abe6-39c3258255c4"));
    private static readonly Guid Profile = Guid.Parse("63b1ed9d-32fe-4374-aa94-2247d9f21d01");
    private static readonly Guid First = Guid.Parse("63b1ed9d-32fe-4374-aa94-2247d9f21d05");
    private static readonly Guid Second = Guid.Parse("77c38426-9417-4cb1-a5f9-600e0dd8bd96");
    private const string Capability = "A177406A9E8C553F5E84E43FC9A271B376BC65E1A7E4C79E9865C42E668947A6";
    private const string NativeIdentity = "14E24475DF5BB55FB80C91F970F4EE4D8190DA4B8527ACF8563C6B389455DA0B";

    /// <summary>Writes and reopens the approved binding and exact native Item and Album keys.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-native-readonly-open and TR-RECORDS-ARCH-001#ac-litedb-c4-entities preserve native bytes while exercising the C4 keys and typed fields.</remarks>
    [Fact]
    public async Task ReopensBindingAndKeysWithoutCopyingNativeCatalog()
    {
        var token = TestContext.Current.CancellationToken;
        using var native = new NativeCatalogWorkflowFixture(Local, Foreign);
        native.MakeAlbumTrackPlayable(Local);
        var catalog = native.Attach("local-profile", "");
        var before = catalog.Fingerprint(Local);
        var external = catalog.Open(Local);
        var music = Path.GetDirectoryName(native.ResolvedFile(Local, "single.flac"))!;
        var nativeRoot = Path.GetDirectoryName(music)!;
        var appRoot = Directory.CreateTempSubdirectory("beets-bound-native-library-");
        try
        {
            var path = Path.Combine(appRoot.FullName, "desktop.db");
            var config = Path.Combine(nativeRoot, "config.yaml");
            var database = Path.Combine(nativeRoot, "native.json");
            var reviewed = Guid.Parse("2df3978b-81c3-470e-ac56-0cd06757cbf3");
            var expected = new NativeLibraryBinding(Profile, Local.Library, Local.LocalCatalog, config, database, music, Capability, reviewed, 1);
            var track = Key(First, NativeEntityKind.Item, 31, 16);
            var singleton = Key(Second, NativeEntityKind.Item, 32, 16);
            var album = Key(First, NativeEntityKind.Album, 21, 16);

            using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: true))
            {
                var repository = (INativeLibraryBindingStore)store;
                Assert.Null(Accepted(await repository.ReadNativeLibraryBindingAsync(Profile, token)));
                var entered = expected with { ConfigPath = Path.Combine(nativeRoot, ".", "config.yaml"),
                    MusicRoot = music + Path.DirectorySeparatorChar, CapabilityDigest = Capability.ToLowerInvariant(), Revision = 0 };
                Assert.Equal(expected, Accepted(await repository.SaveNativeLibraryBindingAsync(entered, 0, token)));
                Assert.Equal(new[] { track, singleton, album }, Accepted(await repository.SaveNativeEntityKeysAsync(Profile, 1,
                    [new(track, null), new(singleton, null), new(album, null)], token)).ToArray());
            }

            using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false))
            {
                var repository = (INativeLibraryBindingStore)store;
                Assert.Equal(expected, Accepted(await repository.ReadNativeLibraryBindingAsync(Profile, token)));
                foreach (var key in new[] { track, singleton, album })
                    Assert.Equal(key, Accepted(await repository.ReadNativeEntityKeyAsync(key.LibraryId, key.LocalCatalogId,
                        key.EntityKind, key.StableEntityId, token)));
                Assert.Equal(new[] { track, singleton, album }, Accepted(
                    await repository.ReadNativeEntityKeysAsync(Local.Library, Local.LocalCatalog, token)).ToArray());
                Assert.Null(Accepted(await repository.ReadNativeEntityKeyAsync(Local.Library, Foreign.LocalCatalog,
                    NativeEntityKind.Item, First, token)));
                Assert.IsType<Outcome<ImmutableArray<NativeEntityKey>>.Conflict>(
                    await repository.ReadNativeEntityKeysAsync(Foreign.Library, Local.LocalCatalog, token));
            }

            string[] copied;
            using (var db = new LiteDatabase(path))
            {
                var bindings = db.GetCollection<BsonDocument>("native_library_bindings");
                var keys = db.GetCollection<BsonDocument>("native_entity_keys");
                var bindingRow = Assert.Single(bindings.FindAll());
                var row = keys.FindById(new BsonDocument { ["LibraryId"] = Local.Library,
                    ["EntityKind"] = nameof(NativeEntityKind.Item), ["StableEntityId"] = First });
                Assert.NotNull(row);
                Assert.Equal(3, keys.Count());
                VerifyC4Rows(bindings.Name, keys.Name, bindingRow, row, expected, track);
                copied = ["catalog_tracks", "catalog_albums", "catalog_artists"];
                copied = copied.Where(name => db.GetCollection<BsonDocument>(name).Count() > 0).ToArray();
            }

            NativeItem[] items =
            [
                new(31, 21, "album/first.flac", "Cedar", "First Arrival", "Rock"),
                new(32, null, "single.flac", "Juniper", "Evening Arrival", "Jazz")
            ];
            OpensWithoutWrites(new(Local, external.Albums.Select(record => record.Id).ToArray(), external.Items,
                before, catalog.Fingerprint(Local), catalog.NativeWrites.ToArray(), copied), Local, [21], items);
        }
        finally
        {
            appRoot.Delete(recursive: true);
        }
    }

    /// <summary>Exercises stale writes, replacement detection and transactional rollback against a reopened owning store.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract and TR-RECORDS-ARCH-001#ac-litedb-repositories ensure reused native row IDs cannot alias existing stable records.</remarks>
    [Fact]
    public async Task StaleAndReplacementObservationsRollBackWholeBatch()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-native-observation-transaction-");
        try
        {
            var path = Path.Combine(root.FullName, "desktop.db");
            var proposed = new NativeLibraryBinding(Profile, Local.Library, Local.LocalCatalog, Path.Combine(root.FullName, "config.yaml"),
                Path.Combine(root.FullName, "beets.db"), Path.Combine(root.FullName, "music"), Capability, null, 0);
            var first = Key(First, NativeEntityKind.Item, 31, 16);
            var future = first with { LastObservedRevision = 17 };
            var newKey = Key(Second, NativeEntityKind.Item, 32, 16);

            using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: true))
            {
                var repository = (INativeLibraryBindingStore)store;
                var binding = Accepted(await repository.SaveNativeLibraryBindingAsync(proposed, 0, token));
                Assert.Equal(1L, binding.Revision);
                Assert.Equal(first, Assert.Single(Accepted(await repository.SaveNativeEntityKeysAsync(Profile, 1, [new(first, null)], token))));
                Assert.IsType<Outcome<NativeLibraryBinding>.Conflict>(await repository.SaveNativeLibraryBindingAsync(
                    binding with { LocalCatalogId = Foreign.LocalCatalog }, 1, token));
                Assert.IsType<Outcome<NativeLibraryBinding>.Conflict>(await repository.SaveNativeLibraryBindingAsync(
                    binding with { CatalogPath = Path.Combine(root.FullName, "different.db") }, 1, token));
                Assert.IsType<Outcome<NativeLibraryBinding>.Conflict>(await repository.SaveNativeLibraryBindingAsync(
                    binding with { ProfileId = Guid.NewGuid(), Revision = 0 }, 0, token));

                var updated = Accepted(await repository.SaveNativeLibraryBindingAsync(binding, 1, token));
                Assert.Equal(2L, updated.Revision);
                Assert.Equal("stale-native-library-binding", Assert.IsType<Outcome<ImmutableArray<NativeEntityKey>>.Conflict>(
                    await repository.SaveNativeEntityKeysAsync(Profile, 1, [new(newKey, null)], token)).Code);

                // An observation with no native rows leaves prior mappings reserved for explicit recovery.
                Assert.Empty(Accepted(await repository.SaveNativeEntityKeysAsync(Profile, 2, [], token)));
                Assert.Equal(first, Assert.Single(Accepted(
                    await repository.ReadNativeEntityKeysAsync(Local.Library, Local.LocalCatalog, token))));
                var recycled = newKey with { NativeKey = first.NativeKey };
                var collision = Assert.IsType<Outcome<ImmutableArray<NativeEntityKey>>.Conflict>(
                    await repository.SaveNativeEntityKeysAsync(Profile, 2, [new(future, 16), new(recycled, null)], token));
                Assert.Equal("native-entity-key-already-assigned", collision.Code);
                var replaced = future with { NativeIdentityDigest = Capability };
                var differentIdentity = Assert.IsType<Outcome<ImmutableArray<NativeEntityKey>>.Conflict>(
                    await repository.SaveNativeEntityKeysAsync(Profile, 2, [new(newKey, null), new(replaced, 16)], token));
                Assert.Equal("native-entity-key-identity-conflict", differentIdentity.Code);
                var stale = Assert.IsType<Outcome<ImmutableArray<NativeEntityKey>>.Conflict>(
                    await repository.SaveNativeEntityKeysAsync(Profile, 2, [new(newKey, null), new(future, 15)], token));
                Assert.Equal(("stale-native-entity-key", (long?)16), (stale.Code, stale.ActualRevision));
            }

            using var reopened = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false);
            var reader = (INativeLibraryBindingStore)reopened;
            Assert.Equal(first, Accepted(await reader.ReadNativeEntityKeyAsync(Local.Library, Local.LocalCatalog, NativeEntityKind.Item, First, token)));
            Assert.Null(Accepted(await reader.ReadNativeEntityKeyAsync(Local.Library, Local.LocalCatalog, NativeEntityKind.Item, Second, token)));
            Assert.Equal(new[] { future, newKey }, Accepted(await reader.SaveNativeEntityKeysAsync(Profile, 2,
                [new(future, 16), new(newKey, null)], token)).ToArray());
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    /// <summary>Checks the exact pinned BSON layout and the lookup linking the key to its owner.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities reuses the inventory projection assertions against the real desktop collection readback.</remarks>
    private static void VerifyC4Rows(string bindingCollection, string keyCollection, BsonDocument binding, BsonDocument row,
        NativeLibraryBinding expectedBinding, NativeEntityKey expectedKey)
    {
        Assert.Equal(expectedBinding.ProfileId, binding["_id"].AsGuid);
        Assert.True(binding["Revision"].IsInt64);
        Assert.Equal(expectedBinding.Revision, binding["Revision"].AsInt64);
        Assert.Equal(expectedBinding.MigrationReviewId, binding["MigrationReviewId"].AsGuid);
        Assert.Equal(expectedBinding.CapabilityDigest, binding["CapabilityDigest"].AsString);
        Assert.Equal(expectedBinding.ConfigPath, binding["ConfigPath"].AsString);
        Assert.Equal(expectedBinding.CatalogPath, binding["CatalogPath"].AsString);
        Assert.Equal(expectedBinding.MusicRoot, binding["MusicRoot"].AsString);
        Assert.True(row["NativeKey"].IsInt64);
        Assert.True(row["LastObservedRevision"].IsInt64);
        Assert.Equal(expectedKey.NativeKey, row["NativeKey"].AsInt64);
        Assert.Equal(expectedKey.LastObservedRevision, row["LastObservedRevision"].AsInt64);
        Assert.Equal(expectedKey.NativeIdentityDigest, row["NativeIdentityDigest"].AsString);
        var links = row["LibraryId"] == binding["LibraryId"] && row["LocalCatalogId"] == binding["LocalCatalogId"]
            ? new[] { "desktopNativeBinding" } : [];
        CollectionShape[] actual =
        [
            new("desktopNativeBinding", "Desktop", bindingCollection, "ProfileId (Guid)",
                binding.Keys.Where(field => field != "_id").ToArray(), []),
            new("desktopNativeKey", "Desktop", keyCollection, $"({string.Join(", ", row["_id"].AsDocument.Keys)})",
                row.Keys.Where(field => field != "_id").ToArray(), links)
        ];
        CollectionShape[] planned =
        [
            new("desktopNativeBinding", "Desktop", "native_library_bindings", "ProfileId (Guid)",
                ["LibraryId", "LocalCatalogId", "ConfigPath", "CatalogPath", "MusicRoot", "CapabilityDigest", "MigrationReviewId", "Revision"], []),
            new("desktopNativeKey", "Desktop", "native_entity_keys", "(LibraryId, EntityKind, StableEntityId)",
                ["LibraryId", "EntityKind", "StableEntityId", "LocalCatalogId", "NativeKey", "LastObservedRevision", "NativeIdentityDigest"],
                ["desktopNativeBinding"])
        ];
        MatchesReplicaMapper(actual, planned);
    }

    private static NativeEntityKey Key(Guid stableId, NativeEntityKind kind, long nativeId, long revision) =>
        new(Local.Library, kind, stableId, Local.LocalCatalog, nativeId, revision, NativeIdentity);

    private static T Accepted<T>(Outcome<T> outcome) => Assert.IsType<Outcome<T>.Success>(outcome).Value;
}
