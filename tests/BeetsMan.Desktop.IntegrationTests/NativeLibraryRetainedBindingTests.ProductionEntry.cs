using System.Security.Cryptography;
using JsonSerializer = System.Text.Json.JsonSerializer;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using Xunit;
using static BeetsMan.Testing.NativeLibraryEntryAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeLibraryRetainedBindingTests
{
    /// <summary>Opens existing stock beets rows at the real desktop activation boundary and independently reads both stores.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-native-readonly-open reuses the pre-code fixture identities and exact assertions.</remarks>
    [Fact]
    public async Task NativeLibraryOpensWithoutWrites()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new RetainedCatalogFixture();
        await fixture.SeedAsync(albumPlayable: true, token, seedPlaylists: false);
        var before = fixture.CapturePrimaryFiles();
        NativeWorkspaceRows opened;
        using (var store = LiteDbDesktopPlaylistStore.Open(fixture.AppStore, false))
        {
            var owner = fixture.PrimaryOwner;
            var reader = new LiteDbCatalogReader(store, owner.LibraryId, owner.MusicRoot, () => false);
            using var configuration = new NativeDesktopConfiguration(new(owner.ProfileId, owner.LibraryId, store.StoreId, owner.MusicRoot),
                store, fixture, reader, Guid.NewGuid());
            var active = Accepted(await configuration.OpenAsync(token));
            Assert.True(active.Active);
            Assert.False(active.RequiresMigration);
            Assert.Equal((2, 1), (active.ItemCount, active.AlbumCount));
            var binding = Assert.IsType<NativeLibraryBinding>(active.Binding);
            opened = Accepted(await new NativeWorkspaceCatalog(store, fixture).ReadAsync(binding, token, allowNewMappings: false));
        }

        var items = opened.NativeRecords.Where(entry => entry.Record.Kind == NativeEntityKind.Item)
            .OrderBy(entry => Number(entry.StableEntityId))
            .Select(entry => new NativeItem(Number(entry.StableEntityId), entry.StableAlbumId is { } album ? Number(album) : null,
                Assert.IsType<string>(entry.Record.RelativeAudioPath), entry.Record.Artist, entry.Record.Title, entry.Record.Genre))
            .ToArray();
        var albums = opened.Albums.Keys.Select(Number).Order().ToArray();
        var identity = new CatalogIdentity(opened.Binding.LibraryId, opened.Binding.LocalCatalogId);
        using var independent = new LiteDatabase(fixture.AppStore);
        var duplicateRows = new[] { "catalog_artists", "catalog_albums", "catalog_tracks" }
            .SelectMany(collection => independent.GetCollection<BsonDocument>(collection).FindAll().Select(row => $"{collection}/{row["_id"]}"))
            .ToArray();
        OpensWithoutWrites(new(identity, albums, items, before, fixture.CapturePrimaryFiles(),
                [.. fixture.NativeWriteOperations.Select(operation => operation.ToString())], duplicateRows),
            Primary, [21], [new(31, 21, "album/first.flac", "Cedar", "First Arrival", "Rock"),
                new(32, null, "single.flac", "Juniper", "Evening Arrival", "Jazz")]);
        fixture.VerifyReadOnly();
    }

    /// <summary>Reads real merged native options and rejects stale or canceled selection reviews.</summary>
    /// <remarks>2026-12-05: Read-side evidence for FR-NATIVELIBRARY-001#ac-effective-config and TEST-NATIVELIBRARY-001#ac-mock-then-bind.</remarks>
    [Theory]
    [InlineData(false, "artist-rules.yaml", "album/$track", "copy")]
    [InlineData(true, "host-library.yaml", "releases/$track", "inplace")]
    public async Task EffectiveBeetsConfigurationReadsSelectedOwnerAndRejectsStaleSelection(bool registered, string includes,
        string expectedRule, string expectedImportMode)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new RetainedCatalogFixture();
        if (registered)
            await fixture.SeedRegisteredAsync(token);
        else
            await fixture.SeedAsync(albumPlayable: true, token);
        var selected = fixture.PrimaryOwner;
        var include = await fixture.WriteEffectiveConfigAsync(includes, expectedRule, copy: !registered, token);
        var before = fixture.CapturePrimaryFiles();

        using var store = LiteDbDesktopPlaylistStore.Open(fixture.AppStore, false);
        var reader = new LiteDbCatalogReader(store, selected.LibraryId, selected.MusicRoot, () => false);
        var recipient = fixture.RegisteredDesktopInstance ?? Guid.NewGuid();
        var profileId = registered ? store.StoreId : selected.ProfileId;
        using var configuration = new NativeDesktopConfiguration(new(profileId, selected.LibraryId, store.StoreId, selected.MusicRoot),
            store, fixture, reader, recipient);
        var builder = new RequestDispatcher.Builder();
        configuration.Register(builder);
        var query = builder.Build();
        var context = new RequestContext(Guid.NewGuid(), recipient);
        var owner = Assert.IsType<NativeLibraryBinding>(Accepted(await query.QueryAsync(new GetNativeLibraryBinding(), context, token)));
        Assert.Equal((Primary.Library, Primary.LocalCatalog), (owner.LibraryId, owner.LocalCatalogId));
        var options = Accepted(await query.QueryAsync(new GetNativeLibraryEffectiveSettings(), context, token));

        Assert.Equal([selected.ConfigPath, include], options.ConfigurationSources);
        Assert.Equal(selected.MusicRoot, options.MusicRoot);
        Assert.Equal(expectedRule, Assert.Single(options.PathRules, rule => rule.Name == "default").Expression);
        Assert.Equal(expectedImportMode, options.ImportMode);
        Assert.Equal("embedded", options.MetadataProvider);
        Assert.True(options.Capabilities.ReadCatalog);

        using var selection = new NativeLibraryHandlers(Guid.NewGuid(), selected.LibraryId, store, fixture);
        var routes = selection.Register(new RequestDispatcher.Builder()).Build();
        var locations = new NativeLibraryLocations(selected.ConfigPath, selected.CatalogPath, selected.MusicRoot);
        var canceled = Accepted(await routes.SendAsync(new PreviewNativeLibrarySelection(locations), new(context, Guid.NewGuid()), token));
        Assert.True(Accepted(await routes.SendAsync(new CancelNativeLibrarySelection(canceled.ReviewId), new(context, Guid.NewGuid()), token)));
        Assert.IsType<Outcome<NativeLibraryBinding>.Conflict>(
            await routes.SendAsync(new SelectNativeLibrary(canceled.ReviewId), new(context, Guid.NewGuid()), token));

        var stale = Accepted(await routes.SendAsync(new PreviewNativeLibrarySelection(locations), new(context, Guid.NewGuid()), token));
        Assert.Equal(expectedRule, Assert.Single(stale.Settings.PathRules, rule => rule.Name == "default").Expression);
        await fixture.WriteEffectiveConfigAsync(includes, "changed/$title", copy: !registered, token);
        var conflict = Assert.IsType<Outcome<NativeLibraryBinding>.Conflict>(
            await routes.SendAsync(new SelectNativeLibrary(stale.ReviewId), new(context, Guid.NewGuid()), token));
        Assert.Equal("native-selection-settings-changed", conflict.Code);
        Assert.Null(Accepted(await routes.QueryAsync(new GetNativeLibraryBinding(), context, token)));

        var after = fixture.CapturePrimaryFiles();
        Assert.Equal(before.Configuration, after.Configuration);
        Assert.Equal(before.Database, after.Database);
        Assert.Equal(before.Media, after.Media);
        Assert.Empty(fixture.NativeWriteOperations);
    }

    private sealed partial class RetainedCatalogFixture
    {
        internal NativeLibraryBinding PrimaryOwner => bindings[Primary];
        internal Guid? RegisteredDesktopInstance => registered?.Enrollment.Terms.DesktopInstanceId;

        internal CatalogFiles CapturePrimaryFiles()
        {
            return new(Fingerprint(PrimaryOwner.ConfigPath), Fingerprint(PrimaryOwner.CatalogPath),
                [.. Directory.EnumerateFiles(PrimaryOwner.MusicRoot, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
                    .Select(path => $"{Path.GetRelativePath(PrimaryOwner.MusicRoot, path)}:{Fingerprint(path)}")]);

            static string Fingerprint(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        }

        internal async Task<string> WriteEffectiveConfigAsync(string filename, string expression, bool copy, CancellationToken token)
        {
            var include = Path.Combine(Path.GetDirectoryName(PrimaryOwner.ConfigPath)!, filename);
            await File.WriteAllTextAsync(PrimaryOwner.ConfigPath, JsonSerializer.Serialize(new
            {
                directory = PrimaryOwner.MusicRoot, library = PrimaryOwner.CatalogPath, plugins = Array.Empty<string>(),
                include = new[] { include }, paths = new { @default = "defaults/$title" },
                import = new { copy = true, move = false, link = false, hardlink = false, reflink = false, autotag = true }
            }), token);
            await File.WriteAllTextAsync(include, JsonSerializer.Serialize(new
            {
                paths = new { @default = expression },
                import = new { copy, autotag = false }
            }), token);
            return include;
        }
    }
}
