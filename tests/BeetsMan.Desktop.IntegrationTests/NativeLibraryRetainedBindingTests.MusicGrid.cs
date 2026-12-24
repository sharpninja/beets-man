using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeLibraryRetainedBindingTests
{
    [Theory]
    [InlineData("local")]
    [InlineData("registered")]
    [InlineData("direct")]
    public async Task NativeMusicGridPreservesRetainedRangeAndSelection(string owner)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new RetainedCatalogFixture();
        var occurrences = Enumerable.Range(0, 145).Select(index => (Entry: 3000 + index, Track: index % 2 == 0 ? 31 : 32)).ToArray();
        switch (owner)
        {
            case "local":
                await fixture.SeedAsync(albumPlayable: false, token, occurrences: occurrences);
                break;
            case "registered":
                await fixture.SeedRegisteredAsync(token, occurrences);
                break;
            case "direct":
                await fixture.SeedDirectAsync(token, occurrences);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(owner));
        }

        using var store = LiteDbDesktopPlaylistStore.Open(fixture.AppStore, false);
        var actor = Guid.NewGuid();
        await RateNativeItemAsync(store, 31, 4, actor, token);
        await RateNativeItemAsync(store, 32, 5, actor, token);
        var attached = owner switch
        {
            "local" => await fixture.AttachPrimaryAsync(store, offline: true, token),
            "registered" => await fixture.AttachRegisteredAsync(store, token),
            _ => await fixture.AttachDirectAsync(store, token)
        };
        var routes = attached.Routes;
        var caller = attached.Context;
        var surface = Guid.NewGuid();
        Assert.Equal(Primary, attached.Catalog);
        var request = new OpenMusicGrid(surface, CatalogCategory.Tracks, new("Arrival", PlaylistId: Key(301)),
            new(CatalogSortKey.PlaylistOrder), InitialCount: 12);
        var opened = Accepted(await routes.QueryAsync(request, caller, token));
        Assert.Equal(owner != "direct", opened.IsOffline);
        Assert.Equal(145, opened.Count);
        Assert.Equal(occurrences[..12].Select(item => Key(item.Entry)), opened.Initial.Rows.Select(row => row.Key.OccurrenceId!.Value));
        var queryTail = new ReadMusicGridRange(surface, opened.ResultId, 132, 13);
        var tail = Accepted(await routes.QueryAsync(queryTail, caller, token));
        Assert.Equal(Enumerable.Range(132, 13), tail.Rows.Select(row => row.Offset));
        Assert.Equal(occurrences[132..].Select(item => new MusicGridRowKey(Key(item.Track), Key(item.Entry))), tail.Rows.Select(row => row.Key));
        Assert.All(tail.Rows, row =>
        {
            var pending = row.Key.CatalogId == Key(31);
            Assert.Equal(pending ? 4 : 5, row.Record.Rating);
            Assert.Equal(pending ? TrackAvailability.Pending : TrackAvailability.Downloaded, row.Record.Availability);
        });

        foreach (var grouping in new[] { CatalogGrouping.Artist, CatalogGrouping.Album, CatalogGrouping.Genre, CatalogGrouping.Year })
        {
            var grouped = Accepted(await routes.QueryAsync(request with { Sort = request.Sort with { Grouping = grouping } }, caller, token));
            var selectedGroup = grouping switch
            {
                CatalogGrouping.Artist => "Cedar",
                CatalogGrouping.Album => "At the station",
                CatalogGrouping.Genre => "Rock",
                _ => "Unknown"
            };
            var group = Assert.Single(grouped.Groups, item => item.Title == selectedGroup);
            var expected = grouping == CatalogGrouping.Year ? occurrences : occurrences.Where(item => item.Track == 31);
            var selection = new ResolveMusicGridSelection(surface, grouped.ResultId, [], [group.Id]);
            var selected = Accepted(await routes.QueryAsync(selection, caller, token));
            Assert.Equal(expected.Count(), group.Count);
            Assert.Equal(expected.Select(item => new MusicGridRowKey(Key(item.Track), Key(item.Entry))), selected.Rows.Select(row => row.Key));
            Assert.Equal(Enumerable.Range(group.Start, group.Count), selected.Rows.Select(row => row.Offset));
            Assert.Contains(selected.Rows, row => row.Offset >= grouped.Initial.Rows.Length);
        }

        var current = Accepted(await routes.QueryAsync(request, caller, token));
        var read = queryTail with { ResultId = current.ResultId };
        var selectedPair = new ResolveMusicGridSelection(surface, current.ResultId, [tail.Rows[0].Key, tail.Rows[2].Key], []);
        var repeated = Accepted(await routes.QueryAsync(selectedPair, caller, token));
        Assert.Equal(new[] { tail.Rows[0].Key, tail.Rows[2].Key }, repeated.Rows.Select(row => row.Key));
        Assert.Equal(repeated.Rows[0].Key.CatalogId, repeated.Rows[1].Key.CatalogId);
        Assert.IsType<Outcome<MusicGridRange>.Conflict>(await routes.QueryAsync(read with { SurfaceId = Guid.NewGuid() }, caller, token));
        if (owner == "local")
        {
            Assert.IsType<Outcome<MusicGridSelection>.Conflict>(await routes.QueryAsync(selectedPair,
                new RequestContext(Guid.NewGuid(), Guid.NewGuid()), token));
            await RateNativeItemAsync(store, 31, 3, actor, token);
            Assert.Equal("stale-music-grid-result", Assert.IsType<Outcome<MusicGridRange>.Conflict>(
                await routes.QueryAsync(read, caller, token)).Code);
            var newer = Accepted(await routes.QueryAsync(request, caller, token));
            Assert.True(newer.Revision > current.Revision);
            read = read with { ResultId = newer.ResultId };
            selectedPair = selectedPair with { ResultId = newer.ResultId };
        }

        var filtered = Accepted(await routes.QueryAsync(request with { Filter = request.Filter with { Text = "Evening" } }, caller, token));
        Assert.Equal(72, filtered.Count);
        Assert.All(filtered.Initial.Rows, row => Assert.Equal(Key(32), row.Key.CatalogId));
        Assert.Equal("stale-music-grid-result", Assert.IsType<Outcome<MusicGridRange>.Conflict>(
            await routes.QueryAsync(read, caller, token)).Code);
        Assert.Equal("stale-music-grid-result", Assert.IsType<Outcome<MusicGridSelection>.Conflict>(
            await routes.QueryAsync(selectedPair, caller, token)).Code);
        fixture.VerifyReadOnly();
    }

    private static async Task RateNativeItemAsync(LiteDbDesktopPlaylistStore store, int track, int rating, Guid actor, CancellationToken token)
    {
        var mapping = Assert.IsType<NativeEntityKey>(Accepted(await ((INativeLibraryBindingStore)store)
            .ReadNativeEntityKeyAsync(Primary.Library, Primary.LocalCatalog, NativeEntityKind.Item, Key(track), token)));
        var target = new NativeTrackRatingTarget(mapping.LibraryId, mapping.LocalCatalogId, mapping.StableEntityId,
            mapping.NativeKey, mapping.NativeIdentityDigest);
        var ratings = (INativeTrackRatingStore)store;
        var prior = Accepted(await ratings.ReadNativeTrackRatingAsync(target, token));
        var receipt = Accepted(await ratings.SetNativeTrackRatingAsync(new(target, actor, Guid.NewGuid(), prior.CurrentTrackRevision, rating), token));
        Assert.Equal(rating, receipt.Accepted.Rating);
    }
}
