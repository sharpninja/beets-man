using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Testing;
using LiteDB;
using Xunit;
using static BeetsMan.Testing.NativeLibraryEntryAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeLibraryRetainedBindingTests
{
    /// <summary>Preserves a choice on one of two native Item rows carrying the same recording bytes, independently of the playback checkpoint.</summary>
    /// <remarks>2026-12-29: Bind native Album source persistence and isolation to admitted stock beets Items for TEST-PLAYQUEUE-001#ac-mock-then-bind.</remarks>
    [Fact]
    public async Task NativeAlbumRepeatedFileChecksReopenInIndependentSession()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new RetainedCatalogFixture();
        await fixture.SeedRepeatAlbumAsync(token);
        var album = Key(21);
        var otherAlbum = Key(41);
        var expectedOrder = new[] { Key(31), Key(34) };
        var origin = Guid.NewGuid();
        var firstSession = Guid.NewGuid();

        NativeAlbumQueueSource? captured = null;
        await WithNativeOwner(Primary, firstSession, async (store, routes, _) =>
        {
            captured = Accepted(await routes.QueryAsync(new ReadNativeAlbumQueue(album), new(Guid.NewGuid(), origin), token));
            var ordered = await Send(routes, new LoadNativeAlbumQueue(firstSession, 0, captured));
            Assert.Equal(expectedOrder, ordered.Queue.Entries.Select(entry => entry.EntryId));
            Assert.All(ordered.Queue.Entries, entry => Assert.True(entry.IsChecked));
            var marked = await Send(routes, new SetQueueOccurrenceCheck(firstSession, expectedOrder[1], ordered.Queue.QueueRevision, false));
            Assert.Equal(new[] { true, false }, marked.Queue.Entries.Select(entry => entry.IsChecked));
            Assert.NotNull(Accepted(await store.ReadCheckpointAsync(firstSession, token)));
        });

        using (var raw = new LiteDatabase(fixture.AppStore))
        {
            var choices = raw.GetCollection<BsonDocument>("album_source_checks");
            var document = Assert.Single(choices.FindAll());
            Assert.Equal($"native:{Primary.Library:N}:{album:N}", document["_id"].AsString);
            var choice = Assert.Single(document["Choices"].AsArray).AsDocument;
            Assert.Equal($"{expectedOrder[1]:N}:{expectedOrder[1]:N}", choice["Key"].AsString);
            Assert.False(choice["IsChecked"].AsBoolean);
        }

        var independent = Guid.NewGuid();
        await WithNativeOwner(Primary, independent, async (store, routes, _) =>
        {
            Assert.Null(Accepted(await store.ReadCheckpointAsync(independent, token)));
            var other = await Load(routes, independent, otherAlbum, 0);
            Assert.Equal(Key(42), Assert.Single(other.Queue.Entries).TrackId);
            Assert.All(other.Queue.Entries, entry => Assert.True(entry.IsChecked));
            var restored = await Load(routes, independent, album, other.Queue.QueueRevision);
            Assert.Equal(expectedOrder, restored.Queue.Entries.Select(entry => entry.EntryId));
            Assert.Equal(new[] { true, false }, restored.Queue.Entries.Select(entry => entry.IsChecked));
            Assert.Equal(TransportStatus.Stopped, restored.Status);
        });

        await WithNativeOwner(Foreign, firstSession, async (store, routes, lookup) =>
        {
            var expected = Assert.IsType<NativeAlbumQueueSource>(captured);
            var before = Assert.IsType<PlaybackCheckpoint>(Accepted(await store.ReadCheckpointAsync(firstSession, token)));
            var old = Accepted(await routes.QueryAsync(new GetPlaybackState(firstSession), new(Guid.NewGuid(), origin), token));
            Assert.Equal(expected.Identity, old.Queue.NativeAlbum);
            var attempted = await routes.SendAsync(new Transport(firstSession, TransportAction.Play),
                new(new(Guid.NewGuid(), origin), Guid.NewGuid()), token);
            var denied = Assert.IsType<Outcome<PlaybackState>.Conflict>(attempted);
            NativeAlbumPlaybackAssertions.VerifyStaleOwner(denied.Code, lookup.Count, lookup.TransportStarts);
            var capturedLoad = await routes.SendAsync(new LoadNativeAlbumQueue(firstSession, old.Queue.QueueRevision, expected),
                new(new(Guid.NewGuid(), origin), Guid.NewGuid()), token);
            Assert.Equal(denied.Code, Assert.IsType<Outcome<PlaybackState>.Conflict>(capturedLoad).Code);
            Assert.Equal(before.CheckpointRevision, Accepted(await store.ReadCheckpointAsync(firstSession, token))!.CheckpointRevision);
        });

        var foreignSession = Guid.NewGuid();
        await WithNativeOwner(Foreign, foreignSession, async (store, routes, _) =>
        {
            Assert.Null(Accepted(await store.ReadCheckpointAsync(foreignSession, token)));
            var collision = await Load(routes, foreignSession, album, 0);
            Assert.Equal(expectedOrder, collision.Queue.Entries.Select(entry => entry.EntryId));
            Assert.All(collision.Queue.Entries, entry => Assert.True(entry.IsChecked));
        });
        fixture.VerifyReadOnly();

        async Task WithNativeOwner(CatalogIdentity identity, Guid session,
            Func<LiteDbDesktopPlaylistStore, IRequestDispatcher, AlbumLookupWitness, Task> use)
        {
            using var store = LiteDbDesktopPlaylistStore.Open(fixture.AppStore, false);
            var selected = Assert.IsType<NativeLibraryBinding>(Accepted(await ((INativeLibraryBindingStore)store)
                .ReadNativeLibraryBindingAsync(identity.LocalCatalog, token)));
            var reader = new LiteDbCatalogReader(store, selected.LibraryId, selected.MusicRoot, () => false, pageSize: 1);
            using var configuration = new NativeDesktopConfiguration(new(selected.ProfileId, selected.LibraryId, store.StoreId, selected.MusicRoot),
                store, fixture, reader, origin);
            var active = Accepted(await configuration.OpenAsync(token));
            Assert.True(active.Active);
            Assert.Equal(new RecordingCatalogScope(identity.Library, identity.LocalCatalog), reader.ActiveCatalog);
            using var audio = new PLAYERAcceptanceTests.AudioClock();
            var lookup = new AlbumLookupWitness(reader, audio);
            var state = new PlaybackState(session, 0, new(0, [], false), PlaybackCapabilities.Transport, TransportStatus.Stopped);
            var handlers = new PlaybackSessionHandlers(state, DeckId.A, audio, store, recordingSources: lookup);
            var routes = new RequestDispatcher.Builder().RegisterQuery<ReadNativeAlbumQueue, NativeAlbumQueueSource>(reader);
            await use(store, handlers.Register(routes).Build(), lookup);
            Assert.Empty(audio.Events);
        }

        async Task<PlaybackState> Load(IRequestDispatcher routes, Guid session, Guid albumId, long revision)
        {
            var source = Accepted(await routes.QueryAsync(new ReadNativeAlbumQueue(albumId), new(Guid.NewGuid(), origin), token));
            return await Send(routes, new LoadNativeAlbumQueue(session, revision, source));
        }

        async Task<PlaybackState> Send(IRequestDispatcher routes, ICommand<PlaybackState> command) =>
            Accepted(await routes.SendAsync(command, new(new(Guid.NewGuid(), origin), Guid.NewGuid()), token));
    }

    /// <summary>Records attempts to resolve a recording through the actual configured native catalog.</summary>
    /// <remarks>2026-12-29: Prove that a stale Album cannot initiate a foreign lookup under FR-TRACKVERSION-001#ac-album-precedence.</remarks>
    private sealed class AlbumLookupWitness(LiteDbCatalogReader catalog, PLAYERAcceptanceTests.AudioClock audio) : IRecordingPlaybackSource
    {
        internal int Count { get; private set; }
        internal int TransportStarts => audio.Events.Count(item => item == "A:Playing");
        public RecordingCatalogScope? ActiveCatalog => catalog.ActiveCatalog;

        /// <inheritdoc />
        public Task<Outcome<RecordingVersionDecision?>> ResolveOccurrenceAsync(QueueEntry occurrence, RecordingSelectionMode mode,
            Guid? explicitTrack, CancellationToken token)
        {
            Count++;
            return catalog.ResolveOccurrenceAsync(occurrence, mode, explicitTrack, token);
        }

        /// <inheritdoc />
        public Task<Outcome<RecordingVersionDecision?>> ResolveBoundOccurrenceAsync(RecordingCatalogScope expected, QueueEntry occurrence,
            RecordingSelectionMode mode, Guid? explicitTrack, CancellationToken token)
        {
            Count++;
            return catalog.ResolveBoundOccurrenceAsync(expected, occurrence, mode, explicitTrack, token);
        }
    }

    private sealed partial class RetainedCatalogFixture
    {
        /// <summary>Provisions two real catalogs with colliding stable keys and two Item files with identical bytes.</summary>
        /// <remarks>2026-12-29: Supply isolated native Album sources for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
        internal async Task SeedRepeatAlbumAsync(CancellationToken token)
        {
            using var store = LiteDbDesktopPlaylistStore.Open(AppStore, true);
            var first = Track(31, 21, "album/first.flac", "Cedar", "First Arrival", "Rock", 1);
            var second = Track(34, 21, "album/encore.flac", "Cedar", "First Arrival", "Rock", 2);
            var album = Album(21, "At the station", "Cedar");
            await SeedOwnerAsync(store, Primary, "album-home",
                [album, first, second, Album(41, "Second stop", "Cedar"), Track(42, 41, "other/item.flac", "Cedar", "Second Stop", "Rock", 1)], token);
            await SeedOwnerAsync(store, Foreign, "album-foreign", [album, first, second], token);
            byte[] repeated = [3, 6, 9];
            foreach (var owner in new[] { bindings[Primary], bindings[Foreign] })
            {
                await MediaAsync(owner.MusicRoot, "album/first.flac", repeated, token);
                await MediaAsync(owner.MusicRoot, "album/encore.flac", repeated, token);
            }
            await MediaAsync(bindings[Primary].MusicRoot, "other/item.flac", [9, 6, 3], token);
            initialFiles = Fingerprints();
        }
    }
}
