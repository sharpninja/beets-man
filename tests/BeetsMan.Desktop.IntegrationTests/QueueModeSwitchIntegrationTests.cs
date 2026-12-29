using System.Collections.Immutable;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class PLAYERAcceptanceTests
{
    /// <summary>Exercises distinct manual and saved playlist order and check lifetimes over an actual reopen.</summary>
    /// <remarks>2026-12-29: Bind the mode order and playlist reload witnesses for TEST-PLAYQUEUE-001#ac-mock-then-bind.</remarks>
    [Fact]
    public async Task ManualOrderAndChecksSurvivePlaylistLoadsAndRestart()
    {
        var host = Fixture();
        var savedOrder = host.Entries.Select(entry => entry.EntryId).ToArray();
        var firstTrack = host.Entries[0].TrackId;
        var nextTrack = host.Entries[1].TrackId;
        ImmutableArray<QueueEntry> originalManual;
        using (var store = LiteDbDesktopPlaylistStore.Open(DatabasePath, true))
        {
            var (_, dispatcher) = Open(store, host, initialAutoSave: true);
            var start = await Send(dispatcher, new EnqueueTracks(session, [nextTrack, firstTrack, firstTrack], EnqueueMode.Append));
            var marked = await Send(dispatcher,
                new SetQueueOccurrenceCheck(session, start.Queue.Entries[1].EntryId, start.Queue.QueueRevision, false));
            originalManual = marked.Queue.Entries;

            var loaded = await Send(dispatcher, new LoadPlaylistQueue(session, host.Version.PlaylistId, host.Version.Revision));
            Assert.Equal(savedOrder, loaded.Queue.Entries.Select(entry => entry.EntryId));
            var edited = await Send(dispatcher,
                new SetQueueOccurrenceCheck(session, savedOrder[0], loaded.Queue.QueueRevision, false));
            Assert.False(edited.Queue.Entries[0].IsChecked);
            Assert.Equal(TransportStatus.Stopped, edited.Status);
            Assert.Equal(0, host.Writes);
        }

        using var reopened = LiteDbDesktopPlaylistStore.Open(DatabasePath, false);
        var (_, next) = Open(reopened, host, initialAutoSave: true);
        var restored = Assert.IsType<Outcome<PlaybackState>.Success>(
            await next.QueryAsync(new GetPlaybackState(session), new(Guid.NewGuid(), origin), Token)).Value;
        Assert.Equal(savedOrder, restored.Queue.Entries.Select(entry => entry.EntryId));
        Assert.All(restored.Queue.Entries, entry => Assert.True(entry.IsChecked));
        var manual = await Send(next, new ReturnToManualQueue(session, restored.Queue.QueueRevision));
        Assert.Null(manual.Queue.BackingPlaylist);
        Assert.Equal(originalManual.AsEnumerable(), manual.Queue.Entries.AsEnumerable());
        Assert.Equal(TransportStatus.Stopped, manual.Status);

        var playlist = await Send(next, new LoadPlaylistQueue(session, host.Version.PlaylistId, host.Version.Revision));
        Assert.Equal(savedOrder, playlist.Queue.Entries.Select(entry => entry.EntryId));
        Assert.All(playlist.Queue.Entries, entry => Assert.True(entry.IsChecked));
        Assert.Equal(0, host.Writes);
        Assert.Equal(savedOrder, host.Entries.Select(entry => entry.EntryId));
    }

    /// <summary>Exercises exact album order, durable member checks and library isolation through the real session.</summary>
    /// <remarks>2026-12-29: Bind album isolation and repeated membership for TEST-PLAYQUEUE-001#ac-mock-then-bind.</remarks>
    [Fact]
    public async Task AlbumOrdersByDiscAndTrackAndRestoresExactMemberChecks()
    {
        var host = Fixture();
        var track = host.Entries[0].TrackId;
        var first = new NativeAlbumQueueMember(Guid.NewGuid(), track, 1, 2);
        var repeat = new NativeAlbumQueueMember(Guid.NewGuid(), track, 2, 1);
        var last = new NativeAlbumQueueMember(Guid.NewGuid(), host.Entries[1].TrackId, 2, 2);
        var album = new NativeAlbumQueueIdentity(new(Guid.NewGuid(), Guid.NewGuid()), Guid.NewGuid(), "Concert", null);
        var source = new NativeAlbumQueueSource(album, [last, repeat, first]);
        var order = new[] { first.MemberId, repeat.MemberId, last.MemberId };
        using (var store = LiteDbDesktopPlaylistStore.Open(DatabasePath, true))
        {
            var (_, dispatcher) = Open(store, host, initialAutoSave: true);
            var manual = await Send(dispatcher, new EnqueueTracks(session, [track], EnqueueMode.Append));
            var invalid = new LoadNativeAlbumQueue(session, manual.Queue.QueueRevision, source with { Members = [first, first] });
            Assert.IsType<Outcome<PlaybackState>.Invalid>(
                await dispatcher.SendAsync(invalid, new(new(Guid.NewGuid(), origin), Guid.NewGuid()), Token));
            var loaded = await Send(dispatcher, new LoadNativeAlbumQueue(session, manual.Queue.QueueRevision, source));
            Assert.Equal(order, loaded.Queue.Entries.Select(entry => entry.EntryId));
            Assert.Equal(album, loaded.Queue.NativeAlbum);
            Assert.Equal(TransportStatus.Stopped, loaded.Status);
            var marked = await Send(dispatcher, new SetQueueOccurrenceCheck(session, repeat.MemberId, loaded.Queue.QueueRevision, false));
            Assert.Equal([true, false, true], marked.Queue.Entries.Select(entry => entry.IsChecked));
            await Send(dispatcher, new LoadPlaylistQueue(session, host.Version.PlaylistId, host.Version.Revision));
        }

        using var reopened = LiteDbDesktopPlaylistStore.Open(DatabasePath, false);
        var (_, next) = Open(reopened, host, initialAutoSave: true);
        var playlist = Assert.IsType<Outcome<PlaybackState>.Success>(
            await next.QueryAsync(new GetPlaybackState(session), new(Guid.NewGuid(), origin), Token)).Value;
        var shadow = album with { Catalog = album.Catalog with { LocalCatalogId = Guid.NewGuid() } };
        var restored = await Send(next, new LoadNativeAlbumQueue(session, playlist.Queue.QueueRevision, source with { Identity = shadow }));
        Assert.Equal(order, restored.Queue.Entries.Select(entry => entry.EntryId));
        Assert.Equal([true, false, true], restored.Queue.Entries.Select(entry => entry.IsChecked));
        var foreign = shadow with { Catalog = new(Guid.NewGuid(), Guid.NewGuid()) };
        var unrelated = await Send(next, new LoadNativeAlbumQueue(session, restored.Queue.QueueRevision, source with { Identity = foreign }));
        Assert.All(unrelated.Queue.Entries, entry => Assert.True(entry.IsChecked));
        var manualAgain = await Send(next, new ReturnToManualQueue(session, unrelated.Queue.QueueRevision));
        Assert.Equal(track, Assert.Single(manualAgain.Queue.Entries).TrackId);
        Assert.Null(manualAgain.Queue.NativeAlbum);
        Assert.Equal(0, host.Writes);
    }

    /// <summary>Reads a complete admitted album independently of the Library browse page size.</summary>
    /// <remarks>2026-12-29: Bind the native catalog provider input for TEST-PLAYQUEUE-001#ac-mock-then-bind.</remarks>
    [Fact]
    public async Task NativeAlbumSourceReadsAllDiscsAndExcludesOtherAlbums()
    {
        using var store = LiteDbDesktopPlaylistStore.Open(DatabasePath, true);
        var library = Guid.NewGuid();
        var catalog = Guid.NewGuid();
        var album = Guid.NewGuid();
        var otherAlbum = Guid.NewGuid();
        var first = Guid.NewGuid();
        var last = Guid.NewGuid();
        var other = Guid.NewGuid();
        var binding = new NativeLibraryBinding(store.StoreId, library, catalog, Path.Combine(folder.FullName, "beets.yaml"),
            Path.Combine(folder.FullName, "catalog.db"), folder.FullName, new string('A', 64), null, 1);
        var reader = new LiteDbCatalogReader(store, library, folder.FullName, () => false, pageSize: 1);
        reader.ActivateNativeCatalog(new(binding, new LocalCatalogMedia(folder.FullName), [],
            new Dictionary<Guid, BsonDocument> { [album] = new() { ["_id"] = album, ["Title"] = "Concert" } },
            new Dictionary<Guid, BsonDocument>
            {
                [last] = NativeItem(last, album, 2, 1),
                [other] = NativeItem(other, otherAlbum, 1, 1),
                [first] = NativeItem(first, album, 1, 4)
            }, new Dictionary<Guid, NativeTrackRatingTarget>(), []));
        var result = Assert.IsType<Outcome<NativeAlbumQueueSource>.Success>(
            await reader.HandleAsync(new ReadNativeAlbumQueue(album), new(Guid.NewGuid(), origin), Token)).Value;
        Assert.Equal(new RecordingCatalogScope(library, catalog), result.Identity.Catalog);
        Assert.Equal(album, result.Identity.AlbumId);
        Assert.Equal(new[] { new NativeAlbumQueueMember(first, first, 1, 4), new NativeAlbumQueueMember(last, last, 2, 1) },
            result.Members.OrderBy(member => member.DiscNumber));

        static BsonDocument NativeItem(Guid id, Guid owner, int disc, int track) =>
            new() { ["_id"] = id, ["AlbumId"] = owner, ["DiscNumber"] = disc, ["TrackNumber"] = track };
    }
}
