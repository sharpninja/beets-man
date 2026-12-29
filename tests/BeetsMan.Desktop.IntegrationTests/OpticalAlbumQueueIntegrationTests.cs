using System.Buffers.Binary;
using System.Collections.Immutable;
using BeetsMan.Desktop.Adapters.MediaJobs;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Adapters.Playback;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaJobs;
using BeetsMan.Desktop.Application.Playback;
using SoundFlow.Components;
using SoundFlow.Structs;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Verifies direct optical playback through the playback dispatcher, mixer and checkpoint store.</summary>
/// <remarks>2026-12-29: Bind the disc source cases for TEST-PLAYQUEUE-001#ac-mock-then-bind.</remarks>
public sealed class OpticalAlbumQueueIntegrationTests
{
    /// <summary>Exercises disc identity, playback order, unavailable media and persistent checks across restarts.</summary>
    /// <remarks>2026-12-29: Verify FR-PLAYQUEUE-001#ac-cd-album-mode and ac-check-persistence with a native mixer and real store.</remarks>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task OpticalAlbumKeepsNativeOrderAndLayoutChecksAcrossDrives()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-optical-queue-");
        var database = Path.Combine(root.FullName, "desktop.db");
        var fixture = new PortableAudioDisc();
        var session = Guid.NewGuid();
        var manual = new QueueEntry(Guid.NewGuid(), Guid.NewGuid());
        var request = new RequestContext(Guid.NewGuid(), null);
        var initial = new PlaybackState(session, 0, new(0, [], false), PlaybackCapabilities.Transport, TransportStatus.Stopped);

        try
        {
            Guid skipped;
            using (var store = LiteDbDesktopPlaylistStore.Open(database, allowCreate: true))
            {
                _ = Success(await store.SaveCheckpointAsync(new(session, 1, 1, [manual], null, TimeSpan.Zero, false, RepeatMode.Off), 0, token));
                using var engine = SoundFlowDecks.CreateEngine();
                var format = AudioFormat.Dvd;
                using var mixer = new Mixer(engine, format);
                using var decks = new SoundFlowDecks(engine, mixer, format, () => { });
                var output = new SoundFlowPlaybackTransport(new LiteDbCatalogReader(store, Guid.NewGuid(), root.FullName, () => false), decks);
                var dispatcher = new PlaybackSessionHandlers(initial, DeckId.A, output, store, opticalReader: fixture).Register(new()).Build();

                var previous = Success(await store.ReadCheckpointAsync(session, token));
                _ = Assert.IsType<Outcome<PlaybackState>.DependencyFailure>(await Send(dispatcher, new PlayAudioDisc(session, 1, "empty", fixture.Original.LayoutDigest)));
                var afterUnavailable = Success(await store.ReadCheckpointAsync(session, token));
                Assert.Equal(previous?.CheckpointRevision, afterUnavailable?.CheckpointRevision);
                Assert.Equal(manual, Assert.Single(afterUnavailable!.Queue));
                var started = Success(await Send(dispatcher, new PlayAudioDisc(session, 1, "drive-one", fixture.Original.LayoutDigest)));
                Assert.Equal(new[] { 1, 2, 3 }, Assert.IsType<OpticalAlbumQueue>(started.Queue.OpticalAlbum).Tracks.Select(track => track.Number));
                Assert.Equal(TransportStatus.Playing, started.Status);
                Assert.Equal(started.Queue.Entries[0].EntryId, started.ActiveQueueEntryId);
                Assert.Equal(TimeSpan.FromSeconds(2), started.Duration);
                Assert.True(fixture.Reads > 0);
                _ = Assert.IsType<Outcome<PlaybackState>.Invalid>(await Send(dispatcher, new SetQueuePlaybackOptions(session, new QueuePlaybackEdit.Shuffle(true))));
                _ = Assert.IsType<Outcome<PlaybackState>.Conflict>(await Send(dispatcher, new PlayAudioDisc(session, started.Queue.QueueRevision,
                    "drive-three", fixture.Original.LayoutDigest)));
                skipped = started.Queue.Entries[1].EntryId;
                var checkedState = Success(await Send(dispatcher, new SetQueueOccurrenceCheck(session, skipped, started.Queue.QueueRevision, false)));
                Assert.Equal(started.Queue.Entries.Select(entry => entry.EntryId), checkedState.Queue.Entries.Select(entry => entry.EntryId));
                Assert.False(checkedState.Queue.Entries[1].IsChecked);
                var saved = Success(await store.ReadCheckpointAsync(session, token));
                Assert.Equal(fixture.Original.LayoutDigest, saved?.OpticalLayoutDigest);
                Assert.Equal(manual, Assert.Single(saved!.RetainedManualQueue));
                Assert.Equal(skipped, Assert.Single(saved.UncheckedOpticalEntries));
                Assert.Null(saved.ActivePlay);
            }

            using (var store = LiteDbDesktopPlaylistStore.Open(database, allowCreate: false))
            {
                using var engine = SoundFlowDecks.CreateEngine();
                var format = AudioFormat.Dvd;
                using var mixer = new Mixer(engine, format);
                using var decks = new SoundFlowDecks(engine, mixer, format, () => { });
                var output = new SoundFlowPlaybackTransport(new LiteDbCatalogReader(store, Guid.NewGuid(), root.FullName, () => false), decks);
                var dispatcher = new PlaybackSessionHandlers(initial, DeckId.A, output, store, opticalReader: fixture).Register(new()).Build();
                var reopened = Success(await dispatcher.QueryAsync(new GetPlaybackState(session), request, token));
                Assert.Equal(manual, Assert.Single(reopened.Queue.Entries));
                Assert.Null(reopened.Queue.OpticalAlbum);
                var restored = Success(await Send(dispatcher, new PlayAudioDisc(session, reopened.Queue.QueueRevision, "drive-two", fixture.Original.LayoutDigest)));
                Assert.Equal(skipped, restored.Queue.Entries[1].EntryId);
                Assert.False(restored.Queue.Entries[1].IsChecked);
                var advanced = Success(await Send(dispatcher, new Transport(session, TransportAction.Next)));
                Assert.Equal(restored.Queue.Entries[2].EntryId, advanced.ActiveQueueEntryId);
                var changed = Success(await Send(dispatcher, new PlayAudioDisc(session, advanced.Queue.QueueRevision, "drive-three", fixture.Changed.LayoutDigest)));
                Assert.All(changed.Queue.Entries, entry => Assert.True(entry.IsChecked));
                Assert.DoesNotContain(changed.Queue.Entries, entry => entry.EntryId == skipped);
                _ = Success(await Send(dispatcher, new SetQueueOccurrenceCheck(session, changed.Queue.Entries[2].EntryId,
                    changed.Queue.QueueRevision, false)));
            }

            await VerifyIndependentSession(database, root.FullName, fixture, request, token);
        }
        finally
        {
            root.Delete(recursive: true);
        }

        Task<Outcome<PlaybackState>> Send(IRequestDispatcher dispatcher, ICommand<PlaybackState> command) =>
            dispatcher.SendAsync(command, new(request, Guid.NewGuid()), token);
    }

    /// <summary>Reopens an exhausted disc stopped and starts the rechecked track only on explicit Play.</summary>
    /// <remarks>2026-12-29: Bind FR-PLAYQUEUE-001#ac-checked-occurrence, ac-check-persistence, and ac-cd-album-mode.</remarks>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task AllUncheckedDiscReopensStoppedAndAllowsRecheck()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-optical-unchecked-");
        var fixture = new PortableAudioDisc();
        var request = new RequestContext(Guid.NewGuid(), null);
        try
        {
            using var store = LiteDbDesktopPlaylistStore.Open(Path.Combine(root.FullName, "desktop.db"), allowCreate: true);
            Guid[] originalEntries;
            var session = Guid.NewGuid();
            using var engine = SoundFlowDecks.CreateEngine();
            var format = AudioFormat.Dvd;
            using var mixer = new Mixer(engine, format);
            using (var decks = new SoundFlowDecks(engine, mixer, format, () => { }))
            {
                var dispatcher = Bind(session, decks);
                var state = await Send(dispatcher, new PlayAudioDisc(session, 0, "drive-one", fixture.Original.LayoutDigest));
                originalEntries = state.Queue.Entries.Select(entry => entry.EntryId).ToArray();
                foreach (var entry in originalEntries)
                    state = await Send(dispatcher, new SetQueueOccurrenceCheck(session, entry, state.Queue.QueueRevision, false));

                Assert.Equal(TransportStatus.Stopped, state.Status);
                Assert.All(state.Queue.Entries, entry => Assert.False(entry.IsChecked));
            }

            var reopenedSession = Guid.NewGuid();
            Assert.Null(Success(await store.ReadCheckpointAsync(reopenedSession, token)));
            using var reopenedDecks = new SoundFlowDecks(engine, mixer, format, () => { });
            var reopened = Bind(reopenedSession, reopenedDecks);
            var readsBeforeReopen = fixture.Reads;
            var exhausted = await Send(reopened, new PlayAudioDisc(reopenedSession, 0, "drive-two", fixture.Original.LayoutDigest));
            Assert.Equal("drive-two", Assert.IsType<OpticalAlbumQueue>(exhausted.Queue.OpticalAlbum).DeviceId);
            Assert.Equal(originalEntries, exhausted.Queue.Entries.Select(entry => entry.EntryId));
            Assert.All(exhausted.Queue.Entries, entry => Assert.False(entry.IsChecked));
            Assert.Equal(TransportStatus.Stopped, exhausted.Status);
            Assert.Null(exhausted.ActiveQueueEntryId);
            Assert.Equal(readsBeforeReopen, fixture.Reads);

            var rechecked = await Send(reopened, new SetQueueOccurrenceCheck(reopenedSession, originalEntries[1], exhausted.Queue.QueueRevision, true));
            Assert.Equal(new[] { false, true, false }, rechecked.Queue.Entries.Select(entry => entry.IsChecked));
            Assert.Equal(TransportStatus.Stopped, rechecked.Status);
            Assert.Null(rechecked.ActiveQueueEntryId);
            Assert.Equal(readsBeforeReopen, fixture.Reads);

            var playing = await Send(reopened, new Transport(reopenedSession, TransportAction.Play));
            Assert.Equal(TransportStatus.Playing, playing.Status);
            Assert.Equal(originalEntries[1], playing.ActiveQueueEntryId);
            Assert.True(fixture.Reads > readsBeforeReopen);

            IRequestDispatcher Bind(Guid id, SoundFlowDecks decks)
            {
                var initial = new PlaybackState(id, 0, new(0, [], false), PlaybackCapabilities.Transport, TransportStatus.Stopped);
                var output = new SoundFlowPlaybackTransport(new LiteDbCatalogReader(store, Guid.NewGuid(), root.FullName, () => false), decks);
                return new PlaybackSessionHandlers(initial, DeckId.A, output, store, opticalReader: fixture).Register(new()).Build();
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }

        async Task<PlaybackState> Send(IRequestDispatcher dispatcher, ICommand<PlaybackState> command) =>
            Success(await dispatcher.SendAsync(command, new(request, Guid.NewGuid()), token));
    }

    /// <summary>Reloads the two distinct disc choices without any playback checkpoint for the new session.</summary>
    /// <remarks>2026-12-29: Bind the source-owned choices in the disc restart scenario for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
    private static async Task VerifyIndependentSession(string database, string root, PortableAudioDisc fixture,
        RequestContext request, CancellationToken token)
    {
        using var store = LiteDbDesktopPlaylistStore.Open(database, allowCreate: false);
        using var engine = SoundFlowDecks.CreateEngine();
        var format = AudioFormat.Dvd;
        using var mixer = new Mixer(engine, format);
        using var decks = new SoundFlowDecks(engine, mixer, format, () => { });
        var output = new SoundFlowPlaybackTransport(new LiteDbCatalogReader(store, Guid.NewGuid(), root, () => false), decks);
        var session = Guid.NewGuid();
        Assert.Null(Success(await store.ReadCheckpointAsync(session, token)));
        var state = new PlaybackState(session, 0, new(0, [], false), PlaybackCapabilities.Transport, TransportStatus.Stopped);
        var dispatcher = new PlaybackSessionHandlers(state, DeckId.A, output, store, opticalReader: fixture).Register(new()).Build();
        var original = Success(await dispatcher.SendAsync(new PlayAudioDisc(session, 0, "drive-two", fixture.Original.LayoutDigest),
            new(request, Guid.NewGuid()), token));
        Assert.Equal(new[] { true, false, true }, original.Queue.Entries.Select(entry => entry.IsChecked));
        var changed = Success(await dispatcher.SendAsync(new PlayAudioDisc(session, original.Queue.QueueRevision, "drive-three",
            fixture.Changed.LayoutDigest), new(request, Guid.NewGuid()), token));
        Assert.Equal(new[] { true, true, false }, changed.Queue.Entries.Select(entry => entry.IsChecked));
    }

    /// <summary>Feeds the approved mounted CD-DA drive into the same dispatcher and native mixer.</summary>
    /// <remarks>2026-12-29: Bind the virtual optical source for FR-PLAYQUEUE-001#ac-cd-album-mode when configured.</remarks>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task OpticalAlbumPlaysMountedOrPortableDiscThroughSharedMixer()
    {
        var token = TestContext.Current.CancellationToken;
        var fixture = new PortableAudioDisc();
        var configured = Environment.GetEnvironmentVariable("BEETSMAN_TEST_VIRTUAL_CD_DEVICE");
        IAudioDiscReader input = configured is null ? fixture : new LinuxAudioDiscReader();
        var drive = configured ?? "drive-one";
        var opened = Success(await input.OpenAsync(drive, token));
        var layout = opened.Layout;
        await opened.DisposeAsync();
        var root = Directory.CreateTempSubdirectory("beets-optical-mixer-");
        try
        {
            using var store = LiteDbDesktopPlaylistStore.Open(Path.Combine(root.FullName, "desktop.db"), allowCreate: true);
            using var engine = SoundFlowDecks.CreateEngine();
            var format = AudioFormat.Dvd;
            using var mixer = new Mixer(engine, format);
            using var decks = new SoundFlowDecks(engine, mixer, format, () => { });
            var output = new SoundFlowPlaybackTransport(new LiteDbCatalogReader(store, Guid.NewGuid(), root.FullName, () => false), decks);
            var session = Guid.NewGuid();
            var state = new PlaybackState(session, 0, new(0, [], false), PlaybackCapabilities.Transport, TransportStatus.Stopped);
            var dispatcher = new PlaybackSessionHandlers(state, DeckId.A, output, store, opticalReader: input).Register(new()).Build();
            var request = new RequestContext(Guid.NewGuid(), null);
            var started = Success(await dispatcher.SendAsync(new PlayAudioDisc(session, 0, drive, layout.LayoutDigest), new(request, Guid.NewGuid()), token));
            Assert.Equal(TransportStatus.Playing, started.Status);
            Assert.Equal(layout.LayoutDigest, started.Queue.OpticalAlbum?.LayoutDigest);
            var first = layout.Tracks[0];
            var bounds = layout.FindAudioTrack(first.Number)!.Value;
            Assert.InRange(started.Duration!.Value.TotalSeconds, (bounds.End - bounds.Start) / 75d - 0.1, (bounds.End - bounds.Start) / 75d + 0.1);
            var track = started.ActiveTrackId!.Value;
            var middle = started.Duration.Value / 3;
            _ = Success(await output.SeekAsync(DeckId.A, track, middle, token));
            var samples = new float[format.SampleRate * format.Channels / 10];
            mixer.Process(samples, format.Channels);
            Assert.Contains(samples, sample => Math.Abs(sample) > 0.001f);
            var rendered = Success(await output.ReadAsync(DeckId.A, track, token));
            Assert.True(rendered.Ready && rendered.Position > middle);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    /// <summary>Unwraps an accepted result and reports the received failure in xUnit.</summary>
    private static TValue Success<TValue>(Outcome<TValue> result) => Assert.IsType<Outcome<TValue>.Success>(result).Value;

    /// <summary>Provides deterministic PCM and two layouts without requiring optical hardware.</summary>
    internal sealed class PortableAudioDisc : IAudioDiscReader
    {
        internal AudioDiscLayout Original { get; } = new([new(1, 150, true), new(2, 300, true), new(3, 450, true)], 600);
        internal AudioDiscLayout Changed { get; } = new([new(1, 150, true), new(2, 300, true), new(3, 450, true)], 675);
        internal int Reads { get; private set; }

        /// <inheritdoc />
        public ValueTask<ImmutableArray<AudioDiscDevice>> ListAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult<ImmutableArray<AudioDiscDevice>>([new("drive-one", "Disc fixture")]);

        /// <inheritdoc />
        public ValueTask<Outcome<IAudioDiscSession>> OpenAsync(string deviceId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<Outcome<IAudioDiscSession>>(deviceId == "empty"
                ? new Outcome<IAudioDiscSession>.DependencyFailure("disc-unavailable", true)
                : new Outcome<IAudioDiscSession>.Success(new DiscSession(this, deviceId == "drive-three" ? Changed : Original)));

        /// <summary>Returns fixture PCM within the exact requested track.</summary>
        private sealed class DiscSession(PortableAudioDisc reader, AudioDiscLayout layout) : IAudioDiscSession
        {
            /// <inheritdoc />
            public AudioDiscLayout Layout => layout;

            /// <inheritdoc />
            public ValueTask<Outcome<ReadOnlyMemory<byte>>> ReadAudioAsync(int firstSector, int sectorCount, CancellationToken cancellationToken)
            {
                Assert.True(layout.ContainsAudioRange(firstSector, sectorCount));
                reader.Reads++;
                var bytes = new byte[sectorCount * 2352];
                for (var index = 0; index < bytes.Length; index += sizeof(short))
                    BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(index), (short)(index % 3200));
                return ValueTask.FromResult<Outcome<ReadOnlyMemory<byte>>>(new Outcome<ReadOnlyMemory<byte>>.Success(bytes));
            }

            /// <inheritdoc />
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
