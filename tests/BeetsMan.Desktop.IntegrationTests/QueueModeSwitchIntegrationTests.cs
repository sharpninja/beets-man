using System.Collections.Immutable;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Adapters.Playback;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using SoundFlow.Components;
using SoundFlow.Structs;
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

    /// <summary>Restores independent checks for colliding recordings only in the Manual queue's recorded native owner.</summary>
    /// <remarks>2026-12-29: Bind FR-PLAYQUEUE-001#ac-check-persistence to real checkpoint persistence and scoped lookup.</remarks>
    [Fact]
    public async Task ManualQueueRestoresOnlyItsRecordedNativeCatalog()
    {
        var owner = new RecordingCatalogScope(Guid.NewGuid(), Guid.NewGuid());
        var foreign = new RecordingCatalogScope(Guid.NewGuid(), Guid.NewGuid());
        var collision = Guid.NewGuid();
        ImmutableArray<QueueEntry> occurrences;
        using (var store = LiteDbDesktopPlaylistStore.Open(DatabasePath, true))
        using (var audio = new AudioClock())
        {
            var dispatcher = BindManual(store, audio, new ManualRecordingOwner(owner, collision));
            var queued = await Send(dispatcher, new EnqueueTracks(session, [collision, collision], EnqueueMode.Append));
            var checkedState = await Send(dispatcher,
                new SetQueueOccurrenceCheck(session, queued.Queue.Entries[1].EntryId, queued.Queue.QueueRevision, false));
            occurrences = checkedState.Queue.Entries;
            Assert.Equal(2, occurrences.Select(entry => entry.EntryId).Distinct().Count());
            Assert.Equal(owner, Value(await store.ReadCheckpointAsync(session, Token))?.ManualCatalog);
        }

        using var reopened = LiteDbDesktopPlaylistStore.Open(DatabasePath, false);
        using var reopenedAudio = new AudioClock();
        var wrongOwner = new ManualRecordingOwner(foreign, collision);
        var wrong = BindManual(reopened, reopenedAudio, wrongOwner);
        var rejected = await wrong.SendAsync(new Transport(session, TransportAction.Play), new(new(Guid.NewGuid(), origin), Guid.NewGuid()), Token);
        Assert.Equal("playback-manual-catalog-unresolved", Assert.IsType<Outcome<PlaybackState>.Conflict>(rejected).Code);
        Assert.Empty(wrongOwner.Lookups);
        Assert.Empty(reopenedAudio.Events);
        Assert.Equal(occurrences.AsEnumerable(), Value(await reopened.ReadCheckpointAsync(session, Token))!.Queue.AsEnumerable());

        var correctOwner = new ManualRecordingOwner(owner, collision);
        var correct = BindManual(reopened, reopenedAudio, correctOwner);
        var restored = Value(await correct.QueryAsync(new GetPlaybackState(session), new(Guid.NewGuid(), origin), Token));
        Assert.Equal(occurrences.AsEnumerable(), restored.Queue.Entries.AsEnumerable());
        Assert.Equal(new[] { true, false }, restored.Queue.Entries.Select(entry => entry.IsChecked));
        Assert.Equal(TransportStatus.Stopped, restored.Status);
        Assert.Empty(correctOwner.Lookups);
        var played = await Send(correct, new Transport(session, TransportAction.Play));
        Assert.Equal(occurrences[0].EntryId, played.ActiveQueueEntryId);
        Assert.Equal(occurrences[0], Assert.Single(correctOwner.Lookups));
    }

    /// <summary>Resolves a legacy checkpoint through its original profile and leaves ambiguous rows unmodified.</summary>
    /// <remarks>2026-12-29: Bind the legacy original-profile, check-default and album context criteria for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LegacyManualQueueRequiresItsUniqueOriginalProfile(bool originalProfileExists)
    {
        using var store = LiteDbDesktopPlaylistStore.Open(DatabasePath, true);
        var owner = new RecordingCatalogScope(Guid.NewGuid(), Guid.NewGuid());
        var foreign = new RecordingCatalogScope(Guid.NewGuid(), Guid.NewGuid());
        var track = Guid.NewGuid();
        var first = new QueueEntry(Guid.NewGuid(), track, Guid.NewGuid());
        var second = new QueueEntry(Guid.NewGuid(), track) { IsChecked = false };
        var bindings = (INativeLibraryBindingStore)store;
        await AddBinding(Guid.NewGuid(), foreign, "foreign");
        await AddBinding(originalProfileExists ? session : Guid.NewGuid(), owner, "owner");
        var legacy = new PlaybackCheckpoint(session, 1, 1, [first, second], null, TimeSpan.Zero, false, RepeatMode.Off);
        _ = Value(await store.SaveCheckpointAsync(legacy, 0, Token));

        using var audio = new AudioClock();
        var recordings = new ManualRecordingOwner(owner, track);
        var dispatcher = BindManual(store, audio, recordings);
        var result = await dispatcher.QueryAsync(new GetPlaybackState(session), new(Guid.NewGuid(), origin), Token);
        if (originalProfileExists)
        {
            var restored = Value(result);
            Assert.Equal(first, restored.Queue.Entries[0]);
            Assert.Equal(second, restored.Queue.Entries[1]);
            Assert.True(restored.Queue.Entries[0].IsChecked);
            Assert.Null(restored.Queue.Entries[1].AlbumContextId);
            Assert.Equal(TransportStatus.Stopped, restored.Status);
        }
        else
        {
            Assert.Equal("playback-manual-catalog-unresolved", Assert.IsType<Outcome<PlaybackState>.Conflict>(result).Code);
        }
        Assert.Empty(recordings.Lookups);
        Assert.Empty(audio.Events);
        var readback = Value(await store.ReadCheckpointAsync(session, Token));
        Assert.NotNull(readback);
        Assert.Equal(legacy.CheckpointRevision, readback.CheckpointRevision);
        Assert.Equal(legacy.Queue.AsEnumerable(), readback.Queue.AsEnumerable());

        async Task AddBinding(Guid profile, RecordingCatalogScope scope, string name)
        {
            var binding = new NativeLibraryBinding(profile, scope.LibraryId, scope.LocalCatalogId,
                Path.Combine(folder.FullName, name + ".yaml"), Path.Combine(folder.FullName, name + ".db"),
                folder.FullName, new string('A', 64), null, 0);
            _ = Value(await bindings.SaveNativeLibraryBindingAsync(binding, 0, Token));
        }
    }

    /// <summary>Uses the real session and detached checkpoint store with an independently selected audio owner.</summary>
    /// <remarks>2026-12-29: Expose lookup and playback effects for TEST-PLAYQUEUE-001#ac-mock-then-bind.</remarks>
    private IRequestDispatcher BindManual(LiteDbDesktopPlaylistStore store, AudioClock audio, ManualRecordingOwner owner)
    {
        var initial = new PlaybackState(session, 0, new(0, [], false), PlaybackCapabilities.Transport, TransportStatus.Stopped);
        return new PlaybackSessionHandlers(initial, DeckId.A, audio, store, recordingSources: owner).Register(new()).Build();
    }

    /// <summary>Provides the same recording ID in each test catalog and records which occurrence is resolved.</summary>
    /// <remarks>2026-12-29: Distinguish the owning catalog from a collision for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
    private sealed class ManualRecordingOwner(RecordingCatalogScope scope, Guid collision) : IRecordingPlaybackSource
    {
        public RecordingCatalogScope? ActiveCatalog => scope;
        public List<QueueEntry> Lookups { get; } = [];

        /// <inheritdoc />
        public Task<Outcome<RecordingVersionDecision?>> ResolveOccurrenceAsync(QueueEntry occurrence, RecordingSelectionMode mode,
            Guid? explicitTrack, CancellationToken token)
        {
            Lookups.Add(occurrence);
            Assert.Equal(collision, occurrence.TrackId);
            return Task.FromResult<Outcome<RecordingVersionDecision?>>(new Outcome<RecordingVersionDecision?>.Success(null));
        }
    }

    /// <summary>Plays a selected disc from a loaded Playlist and retains the exact saved list across reopen.</summary>
    /// <remarks>2026-12-29: Bind FR-PLAYQUEUE-001#ac-cd-album-mode and ac-check-persistence through the dispatcher and LiteDB.</remarks>
    [Fact]
    public async Task DiscFromLoadedPlaylistStartsAlbumAndPreservesSavedPlaylist()
    {
        var playlist = Fixture();
        var savedVersion = playlist.Version;
        var savedOrder = playlist.Entries;
        var disc = new OpticalAlbumQueueIntegrationTests.PortableAudioDisc();
        using var store = LiteDbDesktopPlaylistStore.Open(DatabasePath, true);
        using var engine = SoundFlowDecks.CreateEngine();
        var format = AudioFormat.Dvd;
        using var mixer = new Mixer(engine, format);
        using (var decks = new SoundFlowDecks(engine, mixer, format, () => { }))
        {
            var routes = Bind(session, decks);
            var loaded = await Send(routes, new LoadPlaylistQueue(session, savedVersion.PlaylistId, savedVersion.Revision));
            Assert.Equal(savedOrder.Select(entry => entry.EntryId), loaded.Queue.Entries.Select(entry => entry.EntryId));
            var transient = await Send(routes, new SetQueueOccurrenceCheck(session, savedOrder[1].EntryId, loaded.Queue.QueueRevision, false));
            Assert.False(transient.Queue.Entries[1].IsChecked);

            var album = await Send(routes, new PlayAudioDisc(session, transient.Queue.QueueRevision, "drive-one", disc.Original.LayoutDigest));
            Assert.Null(album.Queue.BackingPlaylist);
            var optical = Assert.IsType<OpticalAlbumQueue>(album.Queue.OpticalAlbum);
            Assert.Equal(new[] { 1, 2, 3 }, optical.Tracks.Select(track => track.Number));
            Assert.Equal(TransportStatus.Playing, album.Status);
            Assert.Equal(optical.Tracks[0].EntryId, album.ActiveQueueEntryId);
            Assert.True(disc.Reads > 0);

            var savedCheckpoint = Value(await store.ReadCheckpointAsync(session, Token));
            Assert.NotNull(savedCheckpoint);
            Assert.Null(savedCheckpoint.PlaylistBacking);
            Assert.Equal(disc.Original.LayoutDigest, savedCheckpoint.OpticalLayoutDigest);
            Assert.Equal(savedVersion, playlist.Version);
            Assert.Equal(savedOrder.AsEnumerable(), playlist.Entries.AsEnumerable());
            Assert.Equal(0, playlist.TotalAttempts);
        }

        var reopenedSession = Guid.NewGuid();
        Assert.Null(Value(await store.ReadCheckpointAsync(reopenedSession, Token)));
        using var reopenedDecks = new SoundFlowDecks(engine, mixer, format, () => { });
        var reopened = await Send(Bind(reopenedSession, reopenedDecks),
            new LoadPlaylistQueue(reopenedSession, savedVersion.PlaylistId, savedVersion.Revision));
        Assert.Equal(savedVersion, reopened.Queue.BackingPlaylist);
        Assert.Equal(savedOrder.Select(entry => (entry.EntryId, entry.TrackId, entry.AlbumContextId)),
            reopened.Queue.Entries.Select(entry => (entry.EntryId, entry.TrackId, entry.AlbumContextId)));
        Assert.All(reopened.Queue.Entries, entry => Assert.True(entry.IsChecked));
        Assert.Equal(TransportStatus.Stopped, reopened.Status);
        Assert.Equal(0, playlist.TotalAttempts);

        IRequestDispatcher Bind(Guid id, SoundFlowDecks decks)
        {
            var initial = new PlaybackState(id, 0, new(0, [], false), PlaybackCapabilities.Transport, TransportStatus.Stopped);
            var output = new SoundFlowPlaybackTransport(new LiteDbCatalogReader(store, Guid.NewGuid(), folder.FullName, () => false), decks);
            return new PlaybackSessionHandlers(initial, DeckId.A, output, store, queuePlaylists: new(playlist, playlist, store, origin),
                opticalReader: disc).Register(new()).Build();
        }
    }

    /// <summary>Stops the outgoing Album and plays only a checked Manual occurrence after switching sources.</summary>
    /// <remarks>2026-12-29: Bind FR-PLAYQUEUE-001#ac-mode-order and ac-checked-occurrence for eligible and exhausted Manual queues.</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReturnToManualPlayUsesOnlyCheckedManualOccurrences(bool eligible)
    {
        var track = Guid.NewGuid();
        var unrelatedAlbumTrack = Guid.NewGuid();
        var member = new NativeAlbumQueueMember(Guid.NewGuid(), unrelatedAlbumTrack, 1, 1);
        var album = new NativeAlbumQueueIdentity(new(Guid.NewGuid(), Guid.NewGuid()), Guid.NewGuid(), "Concert", null);
        var source = new NativeAlbumQueueSource(album, [member]);
        using var store = LiteDbDesktopPlaylistStore.Open(DatabasePath, true);
        using var audio = new AudioClock();
        var recordings = new FadeRecordingSource(new(album.Catalog, unrelatedAlbumTrack, album.AlbumId,
            Path.Combine(folder.FullName, "album-recording.wav"), RecordingClassification.LivePerformance, true), shouldPlay: true);
        var initial = new PlaybackState(session, 0, new(0, [], false), PlaybackCapabilities.Transport, TransportStatus.Stopped);
        var dispatcher = new PlaybackSessionHandlers(initial, DeckId.A, audio, store, recordingSources: recordings).Register(new()).Build();
        var manual = await Send(dispatcher, new EnqueueTracks(session, [track], EnqueueMode.Append));
        var occurrence = Assert.Single(manual.Queue.Entries).EntryId;
        if (!eligible)
            manual = await Send(dispatcher, new SetQueueOccurrenceCheck(session, occurrence, manual.Queue.QueueRevision, false));
        var loaded = await Send(dispatcher, new LoadNativeAlbumQueue(session, manual.Queue.QueueRevision, source));
        recordings.Incoming = Assert.Single(loaded.Queue.Entries);
        var playing = await Send(dispatcher, new Transport(session, TransportAction.Play));
        Assert.Equal(member.MemberId, playing.ActiveQueueEntryId);
        Assert.Equal(unrelatedAlbumTrack, playing.ActiveTrackId);
        _ = await Send(dispatcher, new Transport(session, TransportAction.Pause));

        var restored = await Send(dispatcher, new ReturnToManualQueue(session, loaded.Queue.QueueRevision));
        Assert.Equal(TransportStatus.Stopped, restored.Status);
        Assert.Null(restored.ActiveQueueEntryId);
        Assert.Null(restored.ActiveTrackId);
        Assert.Equal(manual.Queue.Entries.AsEnumerable(), restored.Queue.Entries.AsEnumerable());
        Assert.Equal(new[] { "A:Playing", "A:Paused", "A:Stopped" }, audio.Events);
        var context = new CommandContext(new(Guid.NewGuid(), origin), Guid.NewGuid());
        var result = await dispatcher.SendAsync(new Transport(session, TransportAction.Play), context, Token);
        if (eligible)
        {
            var current = Assert.IsType<Outcome<PlaybackState>.Success>(result).Value;
            Assert.Equal(TransportStatus.Playing, current.Status);
            Assert.Equal(occurrence, current.ActiveQueueEntryId);
            Assert.Equal(track, current.ActiveTrackId);
            Assert.Equal(new[] { "A:Playing", "A:Paused", "A:Stopped", "A:Playing" }, audio.Events);
        }
        else
        {
            var inactive = Assert.IsType<Outcome<PlaybackState>.Invalid>(result);
            Assert.Contains(inactive.Issues, error => error.Code == "playback-queue-empty");
            Assert.Equal(new[] { "A:Playing", "A:Paused", "A:Stopped" }, audio.Events);
        }
    }

    /// <summary>Exercises exact album order, durable member checks and library isolation through the real session.</summary>
    /// <remarks>2026-12-29: Bind album isolation and repeated membership for TEST-PLAYQUEUE-001#ac-mock-then-bind.</remarks>
    /// <remarks>2026-12-29: Reopen the repeated track in a fresh session that cannot recover from a checkpoint fallback.</remarks>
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
        var independent = Guid.NewGuid();
        Assert.Null(Value(await reopened.ReadCheckpointAsync(independent, Token)));
        var initial = new PlaybackState(independent, 0, new(0, [], false), PlaybackCapabilities.None, TransportStatus.Stopped);
        var independentRoutes = new PlaybackSessionHandlers(initial, DeckId.A, new SilentDeck(), reopened).Register(new()).Build();
        var exact = await Send(independentRoutes, new LoadNativeAlbumQueue(independent, 0, source));
        Assert.Equal(order, exact.Queue.Entries.Select(entry => entry.EntryId));
        Assert.Equal(new[] { track, track, last.TrackId }, exact.Queue.Entries.Select(entry => entry.TrackId));
        Assert.Equal([true, false, true], exact.Queue.Entries.Select(entry => entry.IsChecked));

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
