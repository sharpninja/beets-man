using System.Collections.Immutable;
using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.MediaJobs;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Adapters.Playback;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.MediaSetup;
using LiteDB;
using SoundFlow.Components;
using SoundFlow.Structs;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class RecordingVersionPlaybackTests
{
    /// <summary>Exercises verified modes and stopped fallback on the native catalog, persisted links and real mixer.</summary>
    /// <remarks>2026-12-28: Bind verified classifications, album precedence and exact queue identity to TEST-TRACKVERSION-001#ac-mock-then-bind.</remarks>
    [Fact]
    public async Task NativeModesUseTheExactConfirmedFilesAndKeepStoppedFallbackPassive()
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("beets-native-recording-modes-");
        try
        {
            var root = folder.FullName;
            var database = Path.Combine(root, "desktop.db");
            var library = Guid.NewGuid();
            var catalog = Guid.NewGuid();
            var digest = new string('A', 64);
            var album = Key(NativeEntityKind.Album, 1);
            var otherAlbum = Key(NativeEntityKind.Album, 2);
            var missingMediaAlbum = Key(NativeEntityKind.Album, 3);
            var original = new NativeTake(Key(NativeEntityKind.Item, 1), album, "night-drive.wav", 400, RecordingClassification.Unknown);
            var albumEncoding = new NativeTake(Key(NativeEntityKind.Item, 2), album, "night-drive.flac", 400, RecordingClassification.Studio);
            var preferred = new NativeTake(Key(NativeEntityKind.Item, 3), otherAlbum, "studio.wav", 650, RecordingClassification.Studio);
            var concert = new NativeTake(Key(NativeEntityKind.Item, 4), otherAlbum, "concert.wav", 900, RecordingClassification.LivePerformance);
            var karaoke = new NativeTake(Key(NativeEntityKind.Item, 5), otherAlbum, "karaoke.wav", 1200, RecordingClassification.Karaoke);
            var missingMedia = new NativeTake(Key(NativeEntityKind.Item, 6), missingMediaAlbum, "missing.wav", 0, RecordingClassification.Studio);
            var decoy = new NativeTake(Key(NativeEntityKind.Item, 7), album, "night-drive-karaoke.wav", 1500, RecordingClassification.Unknown);
            NativeTake[] takes = [original, albumEncoding, preferred, concert, karaoke, missingMedia, decoy];
            var albumKeys = new[] { album, otherAlbum, missingMediaAlbum };
            foreach (var take in new[] { original, preferred, concert, karaoke, decoy })
                SoundFlowSeekIntegrationTests.WriteWave(Path.Combine(root, take.RelativePath), frequency: take.Frequency);
            var discovery = new FfmpegRuntimeDiscovery(new FfmpegProcessProbe());
            var ffmpeg = Assert.IsType<DiscoveredFfmpeg>(await discovery.DiscoverAsync(DesktopStartup.EnumerateFfmpegCandidates().ToArray(), token));
            var sourcePath = Path.Combine(root, original.RelativePath);
            var convertedPath = Path.Combine(root, albumEncoding.RelativePath);
            var conversion = await MediaToolProcess.RunAsync(ffmpeg.Files.ExecutablePath,
                ["-nostdin", "-hide_banner", "-v", "error", "-i", sourcePath, "-c:a", "flac", convertedPath],
                static (stream, ct) => MediaToolProcess.ReadTextAsync(stream, 1024, ct), token);
            Assert.True(conversion.ExitCode == 0, conversion.Diagnostic);
            var sourceHashes = takes.Where(take => take != missingMedia)
                .ToDictionary(take => take.RelativePath, take => Hash(take.RelativePath), StringComparer.Ordinal);
            Assert.NotEqual(sourceHashes[original.RelativePath], sourceHashes[albumEncoding.RelativePath]);

            NativeLibraryBinding binding;
            using (var store = LiteDbDesktopPlaylistStore.Open(database, allowCreate: true))
            {
                INativeLibraryBindingStore bindings = store;
                binding = Accepted(await bindings.SaveNativeLibraryBindingAsync(new(store.StoreId, library, catalog,
                    Path.Combine(root, "beets.yaml"), Path.Combine(root, "catalog.db"), root, digest, null, 0), 0, token));
                _ = Accepted(await bindings.SaveNativeEntityKeysAsync(binding.ProfileId, binding.Revision,
                    [.. albumKeys.Concat(takes.Select(take => take.Key)).Select(key => new NativeEntityKeyUpdate(key, null))], token));
                IRecordingVersionStore versions = store;
                long revision = 0;
                foreach (var take in new[] { albumEncoding, preferred, concert, karaoke, missingMedia })
                    revision = Accepted(await versions.ConfirmVersionAsync(original.Key, take.Key, take.Classification, revision, token)).Revision;
                _ = Accepted(await versions.SaveVersionPreferenceAsync(original.Key, preferred.Key.StableEntityId, revision, token));
            }

            using var reopened = LiteDbDesktopPlaylistStore.Open(database, allowCreate: false);
            var versionsRead = Accepted(await ((IRecordingVersionStore)reopened).ReadVersionsAsync(new(library, catalog), original.Key.StableEntityId, token));
            Assert.Equal(preferred.Key.StableEntityId, versionsRead.PreferredTrackId);
            Assert.Equal(5, versionsRead.Relations.Length);
            var reader = new LiteDbCatalogReader(reopened, library, root, () => false);
            reader.ActivateNativeCatalog(new(binding, new LocalCatalogMedia(root), [],
                albumKeys.ToDictionary(key => key.StableEntityId, key => new BsonDocument { ["_id"] = key.StableEntityId, ["Title"] = "Recordings" }),
                takes.ToDictionary(take => take.Key.StableEntityId, take => new BsonDocument
                {
                    ["_id"] = take.Key.StableEntityId,
                    ["Title"] = "Night Drive",
                    ["AlbumId"] = take.Album.StableEntityId,
                    ["RelativePath"] = take.RelativePath
                }), new Dictionary<Guid, NativeTrackRatingTarget>(), []));
            using var engine = SoundFlowDecks.CreateEngine();
            var format = AudioFormat.Dvd;
            using var mixer = new Mixer(engine, format);
            using var decks = new SoundFlowDecks(engine, mixer, format, () => { });
            var transport = new RecordingTransportProbe(new SoundFlowPlaybackTransport(reader, decks));
            var session = Guid.NewGuid();
            var request = new RequestContext(Guid.NewGuid(), null);
            var tagged = Entry(album.StableEntityId);
            var legacy = Entry(null);
            var unavailable = Entry(missingMediaAlbum.StableEntityId);
            var absent = Entry(Guid.NewGuid());
            ImmutableArray<QueueEntry> queued = [tagged, legacy, unavailable, absent];
            var initial = new PlaybackState(session, 0, new(0, queued, false),
                PlaybackCapabilities.Transport | PlaybackCapabilities.Seek, TransportStatus.Stopped);
            var dispatcher = new PlaybackSessionHandlers(initial, DeckId.A, transport, reopened, recordingSources: reader).Register(new()).Build();

            await ModeAsync(RecordingSelectionMode.Studio);
            var badAlbum = await SendAsync(new PlayQueueEntry(session, absent.EntryId));
            Assert.Equal("album-context-unavailable", badAlbum.Recording?.Reason);
            Assert.Null(badAlbum.Recording?.OfferId);
            VerifyStopped(badAlbum);
            var offer = await SendAsync(new PlayQueueEntry(session, unavailable.EntryId));
            Assert.Equal("album-file-unavailable", offer.Recording?.Reason);
            Assert.Equal(preferred.Key.StableEntityId, offer.Recording?.ProposedTrackId);
            VerifyStopped(offer);
            Assert.Equal(0, transport.Calls);
            var declined = await SendAsync(new DecideRecordingFallback(session, Assert.IsType<Guid>(offer.Recording?.OfferId), false));
            Assert.Null(declined.Recording?.OfferId);
            Assert.Null(declined.Recording?.ProposedTrackId);
            Assert.Equal(RecordingSelectionMode.Studio, declined.Recording?.Mode);
            Assert.Equal("album-file-unavailable", declined.Recording?.Reason);
            VerifyStopped(declined);
            Assert.Equal(0, transport.Calls);

            await VerifyFileAsync(tagged, albumEncoding, "album-context", "flac");
            await VerifyFileAsync(legacy, preferred, "saved-preference", "wav");
            await ModeAsync(RecordingSelectionMode.Concert);
            await VerifyFileAsync(legacy, concert, "deterministic-available", "wav");
            await ModeAsync(RecordingSelectionMode.Karaoke);
            await VerifyFileAsync(tagged, karaoke, "deterministic-available", "wav");
            await ModeAsync(RecordingSelectionMode.Automatic);
            await VerifyFileAsync(legacy, preferred, "saved-preference", "wav");
            foreach (var (path, expected) in sourceHashes)
                Assert.Equal(expected, Hash(path));

            NativeEntityKey Key(NativeEntityKind kind, long number) => new(library, kind, Guid.NewGuid(), catalog, number, 1, digest);
            QueueEntry Entry(Guid? context) => new(Guid.NewGuid(), original.Key.StableEntityId, context);
            string Hash(string path)
            {
                using var stream = File.OpenRead(Path.Combine(root, path));
                return Convert.ToHexString(SHA256.HashData(stream));
            }

            void VerifyStopped(PlaybackState state)
            {
                Assert.Equal(TransportStatus.Stopped, state.Status);
                Assert.Null(state.ActiveQueueEntryId);
                Assert.Equal(TimeSpan.Zero, state.Position);
                Assert.True(queued.SequenceEqual(state.Queue.Entries));
                Assert.Empty(mixer.Components.OfType<SoundPlayer>());
            }

            async Task<PlaybackState> SendAsync(ICommand<PlaybackState> command) =>
                Accepted(await dispatcher.SendAsync(command, new(request, Guid.NewGuid()), token));

            async Task ModeAsync(RecordingSelectionMode mode)
            {
                var before = Accepted(await dispatcher.QueryAsync(new GetPlaybackState(session), request, token));
                var changed = await SendAsync(new SetRecordingMode(session, mode));
                Assert.Equal(mode, changed.Recording?.Mode);
                Assert.Equal(before.Recording?.SelectedTrackId, changed.Recording?.SelectedTrackId);
                Assert.Equal(before.ActiveQueueEntryId, changed.ActiveQueueEntryId);
                Assert.Equal(before.Position, changed.Position);
            }

            async Task VerifyFileAsync(QueueEntry entry, NativeTake selected, string reason, string formatId)
            {
                var playing = await SendAsync(new PlayQueueEntry(session, entry.EntryId));
                Assert.Equal(TransportStatus.Playing, playing.Status);
                Assert.Equal(entry.EntryId, playing.ActiveQueueEntryId);
                Assert.Equal(entry.TrackId, playing.ActiveTrackId);
                Assert.Equal(selected.Key.StableEntityId, playing.Recording?.SelectedTrackId);
                Assert.Equal(reason, playing.Recording?.Reason);
                Assert.True(queued.SequenceEqual(playing.Queue.Entries));
                Assert.Equal(TimeSpan.Zero, playing.Position);
                var player = Assert.Single(mixer.Components.OfType<SoundPlayer>());
                Assert.Equal(formatId, player.DataProvider.FormatInfo?.FormatIdentifier);
                Assert.True(ReadAmplitude(selected.Frequency) > 0.03);
                Assert.True(transport.Calls > 0);
                var advanced = await SendAsync(new AdvancePlayback(session));
                Assert.Equal(entry.EntryId, advanced.ActiveQueueEntryId);
                Assert.Equal(TimeSpan.FromMilliseconds(100), advanced.Position);
            }

            double ReadAmplitude(int frequency)
            {
                var frames = format.SampleRate / 10;
                var samples = new float[frames * format.Channels];
                mixer.Process(samples, format.Channels);
                double real = 0, imaginary = 0;
                for (var frame = 0; frame < frames; frame++)
                {
                    var phase = 2 * Math.PI * frequency * frame / format.SampleRate;
                    var sample = samples[frame * format.Channels];
                    real += sample * Math.Cos(phase);
                    imaginary += sample * Math.Sin(phase);
                }
                return 2 * Math.Sqrt(real * real + imaginary * imaginary) / frames;
            }
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    /// <summary>Requires fixture and playback commands to return an accepted outcome.</summary>
    private static T Accepted<T>(Outcome<T> result) => Assert.IsType<Outcome<T>.Success>(result).Value;

    /// <summary>Counts transport calls while forwarding the native recording workflow to the real mixer.</summary>
    /// <remarks>2026-12-28: Verify that stopped Back has no transport effects for TEST-TRACKVERSION-001#ac-mock-then-bind.</remarks>
    private sealed class RecordingTransportProbe(SoundFlowPlaybackTransport transport) : IPlaybackTransportTarget, IPlaybackRecordingTarget
    {
        /// <summary>Gets the number of backend calls made during this test.</summary>
        internal int Calls { get; private set; }

        /// <inheritdoc />
        public Task<Outcome<DeckState>> ChangeAsync(DeckId deck, Guid trackId, TimeSpan? startPosition,
            TransportStatus status, CancellationToken cancellationToken)
        {
            Calls++;
            return transport.ChangeAsync(deck, trackId, startPosition, status, cancellationToken);
        }

        /// <inheritdoc />
        public Task<Outcome<DeckState>> ReadAsync(DeckId deck, Guid trackId, CancellationToken cancellationToken)
        {
            Calls++;
            return transport.ReadAsync(deck, trackId, cancellationToken);
        }

        /// <inheritdoc />
        public Task<Outcome<DeckState>> SeekAsync(DeckId deck, Guid trackId, TimeSpan position, CancellationToken cancellationToken)
        {
            Calls++;
            return transport.SeekAsync(deck, trackId, position, cancellationToken);
        }

        /// <inheritdoc />
        public Task<Outcome<DeckState>> PrepareRecordingAsync(DeckId deck, QueueEntry occurrence, RecordingVersionCandidate recording,
            TimeSpan position, TransportStatus status, CancellationToken token)
        {
            Calls++;
            return transport.PrepareRecordingAsync(deck, occurrence, recording, position, status, token);
        }
    }

    /// <summary>Identifies an exact file, album, waveform and listener classification for the native catalog fixture.</summary>
    private sealed record NativeTake(NativeEntityKey Key, NativeEntityKey Album, string RelativePath, int Frequency, RecordingClassification Classification);
}
