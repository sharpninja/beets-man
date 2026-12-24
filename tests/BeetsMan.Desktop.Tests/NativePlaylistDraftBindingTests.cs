using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using Xunit;
using static BeetsMan.Testing.NativeReplicaMappingAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Binds the approved private draft migration and Album context fixture to Desktop LiteDB.</summary>
/// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities reopens the exact catalog pair and keeps unresolved legacy occurrences untouched.</remarks>
public sealed class NativePlaylistDraftBindingTests
{
    private static readonly Guid Library = Guid.NewGuid();
    private static readonly Guid OtherLibrary = Guid.NewGuid();
    private static readonly Guid Catalog = Guid.NewGuid();
    private static readonly Guid OtherCatalog = Guid.NewGuid();
    private static readonly Guid Item = Guid.Parse("e6c620e8-22e1-4c9f-8a46-468f4b7304d0");
    private static readonly Guid Album = Guid.Parse("c451d0db-6baf-4cbf-894d-f8fcb6511609");
    private static readonly Occurrence[] Occurrences =
    [
        new(Guid.Parse("6e9d56c7-e924-4c1d-bc8b-b1416c7104d8"), Item, Album),
        new(Guid.Parse("1e85c17c-31eb-4fd6-b9c6-c7eb29646ef9"), Item, null)
    ];

    /// <summary>Creates an empty private draft in the selected catalog and reopens another draft under its recorded scope.</summary>
    [Fact]
    public async Task NewPrivateDraftPersistsPairAndRecordedDraftUsesItsOwnCatalog()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-native-private-draft-");
        try
        {
            var path = Path.Combine(root.FullName, "desktop.db");
            var retained = Guid.NewGuid();
            var created = Guid.NewGuid();
            using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: true))
            {
                await BindAsync(store, Binding(root.FullName, Guid.NewGuid(), Library, Catalog, Guid.NewGuid()), 19, 41, token);
                await BindAsync(store, Binding(root.FullName, store.StoreId, OtherLibrary, OtherCatalog, Guid.NewGuid()), 22, 45, token);
                Accepted(await store.ExecuteAsync<bool>(repositories =>
                {
                    repositories.Drafts.Add(new(created, 1, "", [], null));
                    return new Outcome<bool>.Success(true);
                }, token));
            }

            SeedDraft(path, retained, new(Library, Catalog));
            using (var reopened = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false))
            {
                var stored = Assert.IsType<PlaylistDraft>(Accepted(await reopened.ReadDraftAsync(retained, token)));
                RetainsDraftScope(Observe(stored), Library.ToString("N"), Catalog.ToString("N"), Occurrences, ExactLookups());
                Assert.False(stored.CanModify);
                Assert.Equal(PlaylistDraftScopeState.DifferentCatalog, stored.ScopeState);
                Assert.False(Accepted(await reopened.ExecuteAsync<bool>(repositories =>
                    new Outcome<bool>.Success(repositories.Drafts.TryReplace(stored with { Name = "Wrong catalog" }, stored.Revision)), token)));
                var empty = Assert.IsType<PlaylistDraft>(Accepted(await reopened.ReadDraftAsync(created, token)));
                Assert.Equal(new PlaylistDraftCatalogScope(OtherLibrary, OtherCatalog), empty.CatalogScope);
                Assert.True(empty.CanModify);
                Assert.Empty(empty.Entries);
                Assert.Null(empty.BasePlaylist);
            }

            using var persisted = new LiteDatabase(path);
            var row = persisted.GetCollection<BsonDocument>("playlist_drafts").FindById(created);
            Assert.Equal(OtherLibrary, row["LibraryId"].AsGuid);
            Assert.Equal(OtherCatalog, row["LocalCatalogId"].AsGuid);
            Assert.Equal("Private draft", persisted.GetCollection<BsonDocument>("playlist_drafts").FindById(retained)["ProposedName"].AsString);
        }
        finally { root.Delete(recursive: true); }
    }

    /// <summary>Scopes only a uniquely reviewed legacy draft. An inconclusive review preserves complete ordered original data.</summary>
    [Theory]
    [InlineData("legacy unique", true)]
    [InlineData("legacy ambiguous", false)]
    [InlineData("legacy unavailable", false)]
    public async Task ReviewedMigrationOnlyBindsUniqueLegacyDraft(string scenario, bool resolves)
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-legacy-private-draft-");
        try
        {
            var path = Path.Combine(root.FullName, "desktop.db");
            var draft = Guid.NewGuid();
            Guid profile;
            using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: true))
            {
                profile = store.StoreId;
                await BindAsync(store, Binding(root.FullName, profile, Library, Catalog, null), 19, 41, token);
            }
            var original = SeedDraft(path, draft, null);
            var scope = new NativeReferenceMigrationScope(profile, Library, profile, root.FullName);
            using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false))
            using (var handlers = new NativeReferenceMigrationHandlers(scope, store, store, new DraftWorker(Inspect(root.FullName, scenario))))
            {
                var context = new CommandContext(new(Guid.NewGuid(), profile), Guid.NewGuid());
                var preview = Accepted(await handlers.HandleAsync(new PreviewNativeReferenceMigration(), context, token));
                Assert.Equal(2, preview.Entries.Length);
                Assert.All(preview.Entries, entry => Assert.Equal(resolves, entry.CanApply));
                var receipt = Accepted(await handlers.HandleAsync(new ApproveNativeReferenceMigration(preview.ReviewId, preview.ComputeDigest()), context, token));
                Assert.Equal(resolves ? 2 : 0, receipt.Moved);
                Assert.Equal(resolves ? 0 : 2, receipt.Retained);
            }

            using (var reopened = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false))
            {
                var saved = Assert.IsType<PlaylistDraft>(Accepted(await reopened.ReadDraftAsync(draft, token)));
                RetainsDraftScope(Observe(saved), resolves ? Library.ToString("N") : null, resolves ? Catalog.ToString("N") : null,
                    Occurrences, resolves ? ExactLookups() : []);
                Assert.Equal(resolves, saved.CanModify);
            }

            using var persisted = new LiteDatabase(path);
            var row = persisted.GetCollection<BsonDocument>("playlist_drafts").FindById(draft);
            if (resolves)
            {
                Assert.Equal(Library, row["LibraryId"].AsGuid);
                Assert.Equal(Catalog, row["LocalCatalogId"].AsGuid);
                var preimage = Assert.Single(persisted.GetCollection<BsonDocument>("pending_operations")
                    .Find(Query.EQ("State", "MigrationOriginal")));
                Assert.Equal(original, Convert.ToHexString(SHA256.HashData(preimage["Original"].AsBinary)));
            }
            else
            {
                Assert.False(row.ContainsKey("LibraryId"));
                Assert.False(row.ContainsKey("LocalCatalogId"));
                Assert.Equal(original, Fingerprint(row));
            }
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task BindAsync(INativeLibraryBindingStore store, NativeLibraryBinding proposed,
        long nativeItem, long nativeAlbum, CancellationToken token)
    {
        var binding = Accepted(await store.SaveNativeLibraryBindingAsync(proposed, 0, token));
        Accepted(await store.SaveNativeEntityKeysAsync(binding.ProfileId, binding.Revision,
            [new(Key(binding, NativeEntityKind.Item, Item, nativeItem), null),
                new(Key(binding, NativeEntityKind.Album, Album, nativeAlbum), null),
                new(Key(binding, NativeEntityKind.Item, Album, 99), null)], token));
    }

    private static NativeLibraryBinding Binding(string root, Guid profile, Guid library, Guid catalog, Guid? review) =>
        new(profile, library, catalog, Path.Combine(root, $"native-{catalog:N}.yaml"), Path.Combine(root, $"native-{catalog:N}.db"),
            root, Digest(1), review, 0);

    private static NativeEntityKey Key(NativeLibraryBinding binding, NativeEntityKind kind, Guid stable, long native) =>
        new(binding.LibraryId, kind, stable, binding.LocalCatalogId, native, 15, Digest(native));

    private static ResolveDraftObservation Observe(PlaylistDraft draft) => new(draft.CatalogScope?.LibraryId.ToString("N"),
        draft.CatalogScope?.LocalCatalogId.ToString("N"), draft.BasePlaylist?.PlaylistId,
        [.. draft.Entries.Select(entry => new Occurrence(entry.EntryId, entry.TrackId, entry.AlbumContextId))],
        [.. draft.NativeOccurrences.SelectMany(entry => entry.Album is { } album
            ? new[] { LookupFor(entry.Item), LookupFor(album) } : [LookupFor(entry.Item)])], draft.ScopeState == PlaylistDraftScopeState.Unresolved);

    private static Lookup LookupFor(NativeEntityKey key) => new(key.LibraryId.ToString("N"), key.LocalCatalogId.ToString("N"),
        key.EntityKind.ToString(), key.StableEntityId, key.NativeKey);

    private static Lookup[] ExactLookups() =>
    [
        new(Library.ToString("N"), Catalog.ToString("N"), "Item", Item, 19),
        new(Library.ToString("N"), Catalog.ToString("N"), "Album", Album, 41),
        new(Library.ToString("N"), Catalog.ToString("N"), "Item", Item, 19)
    ];

    private static string SeedDraft(string path, Guid draft, PlaylistDraftCatalogScope? recorded)
    {
        using var persisted = new LiteDatabase(path);
        var row = new BsonDocument
        {
            ["_id"] = draft, ["PlaylistId"] = BsonValue.Null, ["ExpectedHostRevision"] = BsonValue.Null,
            ["DraftRevision"] = 1L, ["ProposedName"] = "Private draft",
            ["Entries"] = new BsonArray
            {
                new BsonDocument { ["EntryId"] = Occurrences[0].Entry, ["TrackId"] = Item, ["AlbumContextId"] = Album },
                new BsonDocument { ["EntryId"] = Occurrences[1].Entry, ["TrackId"] = Item }
            }
        };
        if (recorded is not null)
        {
            row["LibraryId"] = recorded.LibraryId;
            row["LocalCatalogId"] = recorded.LocalCatalogId;
        }
        persisted.GetCollection<BsonDocument>("playlist_drafts").Insert(row);
        persisted.GetCollection<BsonDocument>("catalog_tracks").Insert(new BsonDocument
        {
            ["_id"] = Item, ["LibraryId"] = Library, ["RelativePath"] = "playlist-audio.flac"
        });
        return Fingerprint(row);
    }

    private static NativeCatalogInspection Inspect(string music, string scenario) => new(new("2.14.1", "3.13", Digest(1), true, true),
        new([], music, [], "copy", "MusicBrainz"), [Native(41, NativeEntityKind.Album, null)],
        scenario switch
        {
            "legacy unique" => [Native(19, NativeEntityKind.Item, "playlist-audio.flac")],
            "legacy ambiguous" => [Native(19, NativeEntityKind.Item, "playlist-audio.flac"), Native(20, NativeEntityKind.Item, "playlist-audio.flac")],
            _ => []
        });

    private static NativeEntityRecord Native(long key, NativeEntityKind kind, string? path) =>
        new(kind, key, "Existing native record", "Artist", "Album", "Artist", null, path, "", 2026, 1, 1, 60, Digest(key), []);

    private static T Accepted<T>(Outcome<T> result) => Assert.IsType<Outcome<T>.Success>(result).Value;
    private static string Digest(long value) => value.ToString("X64", System.Globalization.CultureInfo.InvariantCulture);
    private static string Fingerprint(BsonDocument row) => Convert.ToHexString(SHA256.HashData(BsonSerializer.Serialize(row)));

    private sealed class DraftWorker(NativeCatalogInspection catalog) : INativeLibraryWorker
    {
        public Task<NativeWorkerReply> ExecuteAsync(NativeWorkerRequest request, CancellationToken cancellationToken)
        {
            Assert.Equal(NativeWorkerOperation.Inspect, request.Operation);
            return Task.FromResult(new NativeWorkerReply(NativeWorkerStatus.Success, Inspection: catalog));
        }
    }
}
