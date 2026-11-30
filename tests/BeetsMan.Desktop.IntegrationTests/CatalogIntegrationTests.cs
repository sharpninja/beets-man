using System.Collections.Immutable;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using LiteDB;
using Xunit;
using Xunit.Sdk;
using static BeetsMan.Desktop.Tests.CatalogAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Checks the library catalog against a populated LiteDB projection and real offline files.</summary>
/// <remarks>2026-11-24: Bind TEST-LIBRARY-001/002 for FR-LIBRARY-001#ac-browse and ac-offline.</remarks>
/// <remarks>2026-11-26: Trace real local media resolution and pending files to FR-LIBRARY-001#ac-offline.</remarks>
public sealed partial class LIBRARYAcceptanceTests : IDisposable
{
    private static readonly Guid Library = Guid.Parse("60000000-0000-0000-0000-000000000001");
    private static readonly Guid OtherLibrary = Guid.Parse("60000000-0000-0000-0000-000000000002");
    private static readonly Guid[] PlaylistOccurrences =
    [
        Guid.Parse("64010000-0000-0000-0000-000000000001"),
        Guid.Parse("64010000-0000-0000-0000-000000000002"),
        Guid.Parse("64010000-0000-0000-0000-000000000003")
    ];
    private readonly string root = Path.Combine(Path.GetTempPath(), $"beets-man-catalog-{Guid.NewGuid():N}");
    private string DatabasePath => Path.Combine(root, "catalog.db");
    private string Music => Path.Combine(root, "Music");
    private CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly RequestContext context = new(Guid.NewGuid(), null);

    /// <summary>Proves saved playlist selection checks the saved revision and preserves repeated tracks in order.</summary>
    /// <remarks>2026-11-26: Verify the selection input needed for STB03 and FR-LIBRARY-001#ac-browse before exposing it in the catalog row.</remarks>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("catalog revision", "saved playlist revision")]
    [InlineData("distinct only", "ordered track occurrences")]
    public void SavedPlaylistSelectionMockGate(string fixture, string? rejection)
    {
        var version = new PlaylistVersion(Playlist, fixture == "catalog revision" ? Revision : 3);
        ImmutableArray<Guid> tracks = fixture == "distinct only" ? [Pending, Downloaded] : [Pending, Downloaded, Downloaded];
        if (rejection is null)
            VerifySavedPlaylistSelection(version, tracks);
        else
        {
            var error = Assert.ThrowsAny<XunitException>(() => VerifySavedPlaylistSelection(version, tracks));
            Assert.Contains(rejection, error.Message, StringComparison.Ordinal);
        }
    }

    /// <summary>Proves the playlist Details check distinguishes stored occurrence order from sorting by track or ID.</summary>
    /// <remarks>2026-11-26: Establish the missing saved playlist Details case for FR-LIBRARY-001#ac-browse.</remarks>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("sorted tracks", "stored playlist order")]
    [InlineData("reused entry ID", "distinct occurrence IDs")]
    public void SavedPlaylistDetailsMockGate(string fixture, string? rejection)
    {
        Guid[] tracks = fixture == "sorted tracks" ? [Downloaded, Downloaded, Pending] : [Pending, Downloaded, Downloaded];
        Guid[] occurrences = fixture == "reused entry ID"
            ? [PlaylistOccurrences[0], PlaylistOccurrences[1], PlaylistOccurrences[1]] : PlaylistOccurrences;
        void Verify() => VerifyOrderedDetails(tracks, occurrences);
        if (rejection is null)
            Verify();
        else
        {
            var failed = Assert.ThrowsAny<XunitException>(Verify);
            Assert.Contains(rejection, failed.Message, StringComparison.Ordinal);
        }
    }

    private static void VerifyOrderedDetails(IEnumerable<Guid> tracks, IEnumerable<Guid> occurrences)
    {
        Assert.True(tracks.SequenceEqual([Pending, Downloaded, Downloaded]), "The grid must use the stored playlist order.");
        Assert.True(occurrences.SequenceEqual(PlaylistOccurrences), "The grid must keep distinct occurrence IDs for repeats.");
    }

    /// <summary>Retains the stored order and repeated identities across separate Details pages.</summary>
    /// <remarks>2026-11-26: Bind the saved playlist occurrence gate to LiteDB for FR-LIBRARY-001#ac-browse.</remarks>
    [Fact]
    public async Task SavedPlaylistDetailsRetainOccurrencesAcrossPages()
    {
        Seed();
        using var store = LiteDbDesktopPlaylistStore.Open(DatabasePath, allowCreate: false);
        var reader = new LiteDbCatalogReader(store, Library, Music, () => true, pageSize: 2);
        var query = new BrowseCatalog(CatalogCategory.Tracks, new(PlaylistId: Playlist), new(CatalogSortKey.PlaylistOrder));
        var first = Assert.IsType<Outcome<CatalogPage>.Success>(await reader.HandleAsync(query, context, Token)).Value;
        Assert.NotNull(first.NextPage);
        var last = Assert.IsType<Outcome<CatalogPage>.Success>(await reader.HandleAsync(query with { Page = first.NextPage }, context, Token)).Value;
        Assert.Null(last.NextPage);
        var rows = first.Rows.AddRange(last.Rows);
        VerifyOrderedDetails(rows.Select(row => row.Id), rows.Select(row => row.PlaylistEntryId ?? Guid.Empty));
        Assert.IsType<Outcome<CatalogPage>.Invalid>(await reader.HandleAsync(query with { Category = CatalogCategory.Search }, context, Token));

        var alphabetical = query with { Sort = new(CatalogSortKey.Title) { PreservePlaylistOccurrences = true } };
        var sortedFirst = Assert.IsType<Outcome<CatalogPage>.Success>(await reader.HandleAsync(alphabetical, context, Token)).Value;
        Assert.NotNull(sortedFirst.NextPage);
        var sortedLast = Assert.IsType<Outcome<CatalogPage>.Success>(
            await reader.HandleAsync(alphabetical with { Page = sortedFirst.NextPage }, context, Token)).Value;
        Assert.Null(sortedLast.NextPage);
        Assert.Equal([PlaylistOccurrences[1], PlaylistOccurrences[2], PlaylistOccurrences[0]],
            sortedFirst.Rows.AddRange(sortedLast.Rows).Select(row => row.PlaylistEntryId!.Value));
    }

    /// <summary>Checks the playlist selection can safely open the displayed version and retain the listed order.</summary>
    /// <remarks>2026-11-26: Share the projection verification between mock and physical LiteDB for TEST-LIBRARY-002.</remarks>
    private static void VerifySavedPlaylistSelection(PlaylistVersion? version, ImmutableArray<Guid> tracks)
    {
        Assert.True(version == new PlaylistVersion(Playlist, 3), "The row must carry the saved playlist revision and identity.");
        Assert.True(tracks.SequenceEqual([Pending, Downloaded, Downloaded]), "The row must keep ordered track occurrences, including repeats.");
    }

    /// <summary>Returns the matching artists, albums, track, playlist and search pages from the scoped repository.</summary>
    /// <remarks>2026-11-26: Bind the named production browse case for FR-LIBRARY-001#ac-browse.</remarks>
    [Fact]
    public async Task Browse_MatchesContract()
    {
        Seed();
        using var store = LiteDbDesktopPlaylistStore.Open(DatabasePath, allowCreate: false);
        var reader = new LiteDbCatalogReader(store, Library, Music, () => true);
        var pages = ImmutableArray.CreateBuilder<CatalogPage>();
        foreach (var query in Queries)
            pages.Add(Assert.IsType<Outcome<CatalogPage>.Success>(await reader.HandleAsync(query, context, Token)).Value);
        var result = pages.ToImmutable();
        VerifyPages(result);
        var row = Assert.Single(result.Single(page => page.Category == CatalogCategory.Playlists).Rows);
        VerifySavedPlaylistSelection(row.SavedPlaylist, row.TrackIds);
        var playlist = Assert.IsType<Outcome<PublishedPlaylist>.Success>(await reader.ReadAsync(Playlist, Token)).Value;
        Assert.Equal(3, playlist.Version.Revision);
        Assert.Equal([Pending, Downloaded, Downloaded], playlist.Entries.Select(entry => entry.TrackId));
    }

    /// <summary>Resolves downloaded media from the private music root and excludes pending and foreign files.</summary>
    /// <remarks>2026-11-26: Bind the named production offline case for FR-LIBRARY-001#ac-offline.</remarks>
    [Fact]
    public async Task Offline_MatchesContract()
    {
        Seed();
        using var store = LiteDbDesktopPlaylistStore.Open(DatabasePath, allowCreate: false);
        var reader = new LiteDbCatalogReader(store, Library, Music, () => true);
        var statuses = await reader.HandleAsync(new GetTrackAvailability([Downloaded, Pending]), context, Token);
        VerifyAvailability(Assert.IsType<Outcome<TrackAvailabilitySnapshot>.Success>(statuses).Value);

        var file = Assert.IsType<Outcome<(TrackAvailability, string?)>.Success>(await reader.ResolveTrackAsync(Downloaded, Token)).Value;
        Assert.Equal(TrackAvailability.Downloaded, file.Item1);
        Assert.Equal(Path.Combine(Music, "Set", "first.flac"), file.Item2);
        var pending = Assert.IsType<Outcome<(TrackAvailability, string?)>.Success>(await reader.ResolveTrackAsync(Pending, Token)).Value;
        Assert.Equal((TrackAvailability.Pending, (string?)null), pending);
        var foreign = Assert.IsType<Outcome<(TrackAvailability, string?)>.Success>(await reader.ResolveTrackAsync(OtherLibrary, Token)).Value;
        Assert.Equal((TrackAvailability.Unknown, (string?)null), foreign);
    }

    [Fact]
    public async Task PagesInStableOrderAndRejectsChangedProjectionOrCriteria()
    {
        Seed();
        var query = Queries[2];
        string nextPage;
        using (var store = LiteDbDesktopPlaylistStore.Open(DatabasePath, allowCreate: false))
        {
            var reader = new LiteDbCatalogReader(store, Library, Music, () => true, pageSize: 1);
            var first = Assert.IsType<Outcome<CatalogPage>.Success>(await reader.HandleAsync(query, context, Token)).Value;
            Assert.Equal(Downloaded, Assert.Single(first.Rows).Id);
            Assert.NotNull(first.NextPage);
            nextPage = first.NextPage;
            var second = Assert.IsType<Outcome<CatalogPage>.Success>(await reader.HandleAsync(query with { Page = nextPage }, context, Token)).Value;
            Assert.Equal(Pending, Assert.Single(second.Rows).Id);
            Assert.Null(second.NextPage);
            Assert.IsType<Outcome<CatalogPage>.Invalid>(await reader.HandleAsync(query with
            {
                Page = nextPage, Sort = new(CatalogSortKey.Title)
            }, context, Token));
        }

        using (var database = new LiteDatabase(DatabasePath))
            WriteCheckpoint(database, Revision + 1);
        using var reopened = LiteDbDesktopPlaylistStore.Open(DatabasePath, allowCreate: false);
        var resumed = new LiteDbCatalogReader(reopened, Library, Music, () => true, pageSize: 1);
        VerifyCursorConflict(await resumed.HandleAsync(query with { Page = nextPage }, context, Token), Revision + 1);
    }

    private void Seed()
    {
        Directory.CreateDirectory(Path.Combine(Music, "Set"));
        File.WriteAllText(Path.Combine(Music, "Set", "first.flac"), "local");
        using (LiteDbDesktopPlaylistStore.Open(DatabasePath, allowCreate: true)) { }
        using var database = new LiteDatabase(DatabasePath);
        database.GetCollection<BsonDocument>("catalog_artists").Insert(
            new BsonDocument { ["_id"] = Artist, ["LibraryId"] = Library, ["Name"] = "Violet", ["SortName"] = "Violet" });
        database.GetCollection<BsonDocument>("catalog_albums").Insert(
            new BsonDocument { ["_id"] = Album, ["LibraryId"] = Library, ["AlbumArtistId"] = Artist, ["Title"] = "Set", ["SortTitle"] = "Set" });
        var tracks = database.GetCollection<BsonDocument>("catalog_tracks");
        tracks.Insert(Track(Downloaded, Library, "First", 1, "Set/first.flac"));
        tracks.Insert(Track(Pending, Library, "Second", 2, "Set/missing.flac"));
        tracks.Insert(Track(OtherLibrary, OtherLibrary, "Violet", 0, "../outside.flac"));
        database.GetCollection<BsonDocument>("catalog_playlists").Insert(
            new BsonDocument { ["_id"] = Playlist, ["LibraryId"] = Library, ["Name"] = "Evening", ["PlaylistRevision"] = 3L,
                ["Entries"] = new BsonArray(new[] { Pending, Downloaded, Downloaded }.Select((id, index) => (BsonValue)new BsonDocument
                {
                    ["EntryId"] = PlaylistOccurrences[index], ["TrackId"] = id
                })) });
        WriteCheckpoint(database, Revision);
    }

    private static BsonDocument Track(Guid id, Guid library, string title, int number, string relativePath) =>
        new() { ["_id"] = id, ["LibraryId"] = library, ["ArtistId"] = Artist, ["AlbumId"] = Album,
            ["Title"] = title, ["TrackNumber"] = number, ["RelativePath"] = relativePath };

    private static void WriteCheckpoint(ILiteDatabase database, long revision) =>
        database.GetCollection<BsonDocument>("sync_checkpoints").Upsert(
            new BsonDocument { ["_id"] = $"{Library:N}/catalog", ["LibraryId"] = Library, ["Feed"] = "catalog", ["AppliedRevision"] = revision });

    /// <inheritdoc />
    public void Dispose()
    {
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }
}
