using System.Globalization;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using static BeetsMan.Testing.DirectPeerBrowseAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerDesktopStartupTests
{
    /// <summary>Exercises the normal Library queries against a selected direct catalog and the same-ID private track.</summary>
    /// <remarks>2026-11-30: Bind TEST-PEERSYNC-001 to live shared browsing, scoped cursors and the local batch projection.</remarks>
    [Fact]
    public async Task SelectedCatalogUsesTheOrdinaryLibraryQuery()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(75));
        var token = deadline.Token;
        var track = Guid.NewGuid();
        var artist = Guid.NewGuid();
        var album = Guid.NewGuid();
        var playlist = Guid.NewGuid();
        var first = Guid.NewGuid();
        var repeat = Guid.NewGuid();
        var privateCatalog = Guid.NewGuid();
        var targetProfile = directory.CreateSubdirectory("shared-browse");
        var receiver = await PrepareBaselineStoreAsync(targetProfile, privateCatalog,
            [BrowseTrack(track, "Private copy", 5)], token);
        await PrepareBaselineStoreAsync(directory, library,
        [
            new(CatalogEntityKind.Artist, CatalogEntityOperation.Upsert, artist, new ReplicaArtist("Shared Artist", null)),
            new(CatalogEntityKind.Album, CatalogEntityOperation.Upsert, album, new ReplicaAlbum("Shared Album", null, artist)),
            BrowseTrack(track, "Amber Shared", 1, 2024, artist, album),
            BrowseTrack(Guid.NewGuid(), "Zebra Shared", 3, 1995, artist, album),
            new(CatalogEntityKind.Playlist, CatalogEntityOperation.Upsert, playlist, new ReplicaPlaylist("Shared playlist", 1, [new(first, track), new(repeat, track)])),
            .. Enumerable.Range(0, 101).Select(index => BrowseTrack(Guid.NewGuid(), "Shared page " + index.ToString("D3", CultureInfo.InvariantCulture), 0))
        ], token);
        Directory.CreateDirectory(Path.Combine(receiver.MusicRoot, "test"));
        await File.WriteAllBytesAsync(Path.Combine(receiver.MusicRoot, "test", "clip.flac"), [12, 24, 36], token);
        using var leftKeys = new FixtureKeyVault(useWindowsKeyForTls: true);
        using var rightKeys = new FixtureKeyVault(useWindowsKeyForTls: true);
        await using var source = CreateDesktop(leftKeys);
        await using var destination = CreateDesktop(rightKeys, targetProfile, privateCatalog);
        var left = await OpenAsync(source, token);
        var right = await OpenAsync(destination, token);
        var (agreement, _) = await StartAuthoringPairAsync(left, right, token);
        var consent = (await ReadAsync(right, token)).Agreements.Single(item => item.AgreementId == agreement);
        var selection = new DirectPeerCatalogTarget(agreement, Assert.IsType<Guid>(consent.LocalCatalogId));
        var scope = Request() with { DirectCatalog = selection };
        var command = new CommandContext(scope, Guid.NewGuid());
        var discovery = (await ReadAsync(right, token)).Discovery;
        Success(await right.SendAsync(new SetPeerDiscoveryEnabled(false, discovery.PreferenceRevision), Command(), token));

        var byTitle = new CatalogSort(CatalogSortKey.Title);
        var amber = new BrowseCatalog(CatalogCategory.Search, new(" Amber "), byTitle);
        var initialPage = Success(await right.QueryAsync(amber, scope, token));
        Assert.True(initialPage.IsOffline);
        var sharedRow = Assert.Single(initialPage.Rows);
        var personalQuery = new BrowseCatalog(CatalogCategory.Search, new("Private"), byTitle);
        var privateRow = Assert.Single(Success(await right.QueryAsync(personalQuery, Request(), token)).Rows);
        Assert.Empty(Success(await right.QueryAsync(personalQuery, scope, token)).Rows);
        var playlists = Success(await right.QueryAsync(new BrowseCatalog(CatalogCategory.Playlists, new("Shared playlist"), byTitle), scope, token));
        Assert.Equal(new PlaylistVersion(playlist, 1), Assert.Single(playlists.Rows).SavedPlaylist);
        var occurrences = Success(await right.QueryAsync(new BrowseCatalog(CatalogCategory.Tracks, new(PlaylistId: playlist),
            new(CatalogSortKey.PlaylistOrder)), scope, token));
        var grouped = Success(await right.QueryAsync(new BrowseCatalog(CatalogCategory.Tracks, new(ArtistId: artist),
            byTitle with { Grouping = CatalogGrouping.Year }), scope, token));
        var paging = new BrowseCatalog(CatalogCategory.Library, new("Shared page"), byTitle);
        var firstPage = Success(await right.QueryAsync(paging, scope, token));
        var continuation = paging with { Page = Assert.IsType<string>(firstPage.NextPage) };
        var lastPage = Success(await right.QueryAsync(continuation, scope, token));
        var mismatchedCursor = Assert.IsType<Outcome<CatalogPage>.Invalid>(await right.QueryAsync(continuation, Request(), token));
        var sourceScope = Request() with { DirectCatalog = new(agreement, library) };
        var sharedSource = Success(await left.QueryAsync(paging, sourceScope, token));
        var sameCatalogId = await left.QueryAsync(paging with { Page = Assert.IsType<string>(sharedSource.NextPage) }, Request(), token);
        Assert.Equal("invalid-catalog-cursor", Assert.Single(Assert.IsType<Outcome<CatalogPage>.Invalid>(sameCatalogId).Issues).Code);
        var wrongBinding = Assert.IsType<Outcome<CatalogPage>.Invalid>(await right.QueryAsync(amber,
            scope with { DirectCatalog = selection with { LocalCatalogId = privateCatalog } }, token));

        Success(await right.SendAsync(new SetLibraryBatchMode(true, 0), command, token));
        Success(await right.SendAsync(new SetTrackRating(track, sharedRow.TrackRevision, 4), command with { OperationId = Guid.NewGuid() }, token));
        var staged = Assert.Single(Success(await right.QueryAsync(amber, scope, token)).Rows);
        var personalWhileStaged = Assert.Single(Success(await right.QueryAsync(personalQuery, Request(), token)).Rows);
        var stalePage = Assert.IsType<Outcome<CatalogPage>.Conflict>(await right.QueryAsync(continuation, scope, token));
        var review = Success(await right.QueryAsync(new GetLibraryBatchReview(), scope, token));
        Success(await right.SendAsync(new RevertLibraryBatch(review.Version, KeepModeEnabled: false), command with { OperationId = Guid.NewGuid() }, token));
        var restored = Assert.Single(Success(await right.QueryAsync(amber, scope, token)).Rows);
        var beforeCommit = Success(await right.QueryAsync(paging, scope, token));
        var edit = Success(await right.SendAsync(new SetTrackRating(track, restored.TrackRevision, 2), command with { OperationId = Guid.NewGuid() }, token));
        var committed = Assert.Single(Success(await right.QueryAsync(amber, scope, token)).Rows);
        Assert.Equal(edit.Rating, committed.Rating);
        Assert.Equal(edit.TrackRevision, committed.TrackRevision);
        Assert.IsType<Outcome<CatalogPage>.Conflict>(await right.QueryAsync(paging with { Page = Assert.IsType<string>(beforeCommit.NextPage) }, scope, token));
        var available = Success(await right.QueryAsync(new GetTrackAvailability([track]), scope, token));
        Assert.Equal(available.Tracks[track], sharedRow.Availability);
        Success(await right.SendAsync(new RevokeDirectPeerAgreement(agreement, consent.Revision), Command(), token));
        var afterRevoke = Assert.Single(Success(await right.QueryAsync(amber, scope, token)).Rows);
        var retained = afterRevoke.Id == committed.Id && string.Equals(afterRevoke.Title, committed.Title, StringComparison.Ordinal) &&
            afterRevoke.TrackRevision == committed.TrackRevision && afterRevoke.Rating == committed.Rating;

        Verify(new(sharedRow.Title, privateRow.Title, sharedRow.Artist, sharedRow.Album, sharedRow.Genre, sharedRow.Year, sharedRow.Rating,
            staged.Rating, personalWhileStaged.Rating, restored.Rating, [.. occurrences.Rows.Select(row => row.PlaylistEntryId.GetValueOrDefault())],
            [.. grouped.Rows.Select(row => row.Title)], firstPage.Rows.Length, Assert.Single(lastPage.Rows).Title, stalePage.Code,
            Assert.Single(mismatchedCursor.Issues).Code, Assert.Single(wrongBinding.Issues).Code, available.Tracks[track], privateRow.Availability, retained), first, repeat);
    }

    private static CatalogFeedChange BrowseTrack(Guid id, string title, int rating, int? year = null, Guid? artist = null, Guid? album = null)
    {
        var track = BaselineTrack(id, title);
        return track with { Entity = ((ReplicaTrack)track.Entity!) with { Rating = rating, Year = year, ArtistId = artist, AlbumId = album, Genre = "Folk" } };
    }
}
