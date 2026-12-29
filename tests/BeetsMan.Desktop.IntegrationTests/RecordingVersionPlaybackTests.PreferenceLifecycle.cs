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
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class RecordingVersionPlaybackTests
{
    /// <summary>Reopens the native store and mixer before and after restoring a missing preferred recording.</summary>
    /// <remarks>2026-12-29: Bind durable preference and exact file recovery for FR-TRACKVERSION-001#ac-confirmed-versions and TEST-TRACKVERSION-001#ac-mock-then-bind.</remarks>
    /// <remarks>2026-12-29: Seed the accepted Manual owner for the saved occurrence under FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
    [Fact]
    public async Task PreferredFileReturnsToTheSameOccurrenceWithoutSavingAgain()
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("beets-preferred-file-reopen-");
        try
        {
            var root = folder.FullName;
            var database = Path.Combine(root, "desktop.db");
            var library = Guid.NewGuid();
            var catalog = Guid.NewGuid();
            var digest = new string('A', 64);
            var original = new NativeEntityKey(library, NativeEntityKind.Item, Guid.NewGuid(), catalog, 1, 1, digest);
            var preferred = new NativeEntityKey(library, NativeEntityKind.Item, Guid.NewGuid(), catalog, 2, 1, digest);
            var originalPath = Path.Combine(root, "original.wav");
            var preferredPath = Path.Combine(root, "preferred.wav");
            SoundFlowSeekIntegrationTests.WriteWave(originalPath, frequency: 400);
            var session = Guid.NewGuid();
            var occurrence = new QueueEntry(Guid.NewGuid(), original.StableEntityId);
            NativeLibraryBinding binding;
            StoredRecordingVersions savedPreference;
            using (var store = LiteDbDesktopPlaylistStore.Open(database, allowCreate: true))
            {
                var bindings = (INativeLibraryBindingStore)store;
                binding = Accepted(await bindings.SaveNativeLibraryBindingAsync(new(store.StoreId, library, catalog,
                    Path.Combine(root, "beets.yaml"), Path.Combine(root, "catalog.db"), root, digest, null, 0), 0, token));
                _ = Accepted(await bindings.SaveNativeEntityKeysAsync(binding.ProfileId, binding.Revision,
                    [new(original, null), new(preferred, null)], token));
                var versions = (IRecordingVersionStore)store;
                var confirmed = Accepted(await versions.ConfirmVersionAsync(original, preferred, RecordingClassification.Studio, 0, token));
                savedPreference = Accepted(await versions.SaveVersionPreferenceAsync(original, preferred.StableEntityId, confirmed.Revision, token));
                var checkpoint = new PlaybackCheckpoint(session, 1, 1, [occurrence], null, TimeSpan.Zero, false, RepeatMode.Off)
                {
                    ManualCatalog = new(library, catalog)
                };
                _ = Accepted(await store.SaveCheckpointAsync(checkpoint, 0, token));
            }

            Assert.False(File.Exists(preferredPath));
            var fallback = await ReopenAndPlayAsync(fileWasMissing: true);
            VerifyPreparation((original.StableEntityId, originalPath), fallback);
            SoundFlowSeekIntegrationTests.WriteWave(preferredPath, frequency: 650);
            var restored = await ReopenAndPlayAsync(fileWasMissing: false);
            VerifyPreparation((preferred.StableEntityId, preferredPath), restored);
            Assert.ThrowsAny<XunitException>(() => VerifyPreparation((preferred.StableEntityId, preferredPath),
                (preferred.StableEntityId, originalPath)));

            async Task<(Guid TrackId, string? Path)> ReopenAndPlayAsync(bool fileWasMissing)
            {
                using var store = LiteDbDesktopPlaylistStore.Open(database, allowCreate: false);
                var versions = (IRecordingVersionStore)store;
                await AssertPreferenceAsync(versions);
                var reader = new LiteDbCatalogReader(store, library, root, () => false);
                reader.ActivateNativeCatalog(new(binding, new LocalCatalogMedia(root), [], [],
                    new Dictionary<Guid, BsonDocument>
                    {
                        [original.StableEntityId] = Row(original, originalPath),
                        [preferred.StableEntityId] = Row(preferred, preferredPath)
                    }, new Dictionary<Guid, NativeTrackRatingTarget>(), []));
                using var engine = SoundFlowDecks.CreateEngine();
                var format = AudioFormat.Dvd;
                using var mixer = new Mixer(engine, format);
                using var decks = new SoundFlowDecks(engine, mixer, format, () => { });
                var transport = new RecordingTransportProbe(new SoundFlowPlaybackTransport(reader, decks));
                var initial = new PlaybackState(session, 0, new(0, [], false), PlaybackCapabilities.Transport, TransportStatus.Stopped);
                var dispatcher = new PlaybackSessionHandlers(initial, DeckId.A, transport, store, recordingSources: reader).Register(new()).Build();
                var request = new RequestContext(Guid.NewGuid(), null);
                var projected = Accepted(await dispatcher.QueryAsync(new GetPlaybackState(session), request, token));
                Assert.Equal(occurrence, Assert.Single(projected.Queue.Entries));
                Assert.Empty(transport.Preparations);

                if (fileWasMissing)
                {
                    var offered = Accepted(await dispatcher.SendAsync(new PlayRecordingVersion(session, occurrence.EntryId, preferred.StableEntityId),
                        new(request, Guid.NewGuid()), token));
                    Assert.Equal("explicit-version-unavailable", offered.Recording?.Reason);
                    Assert.Equal(original.StableEntityId, offered.Recording?.ProposedTrackId);
                    Assert.NotNull(offered.Recording?.OfferId);
                    Assert.Empty(transport.Preparations);
                    Assert.Equal(TransportStatus.Stopped, offered.Status);
                    Assert.Equal(occurrence, Assert.Single(offered.Queue.Entries));
                }

                var played = Accepted(await dispatcher.SendAsync(new PlayQueueEntry(session, occurrence.EntryId),
                    new(request, Guid.NewGuid()), token));
                Assert.Equal(fileWasMissing ? "preferred-file-unavailable" : "saved-preference", played.Recording?.Reason);
                Assert.Equal(TransportStatus.Playing, played.Status);
                Assert.Equal(occurrence.EntryId, played.ActiveQueueEntryId);
                Assert.Equal(occurrence, Assert.Single(played.Queue.Entries));
                await AssertPreferenceAsync(versions);
                return Assert.Single(transport.Preparations);
            }

            async Task AssertPreferenceAsync(IRecordingVersionStore versions)
            {
                var current = Accepted(await versions.ReadVersionsAsync(new(library, catalog), original.StableEntityId, token));
                Assert.Equal((preferred.StableEntityId, savedPreference.Revision), (current.PreferredTrackId!.Value, current.Revision));
            }
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    /// <summary>Projects a verifiable native catalog path for a recording fixture.</summary>
    /// <remarks>2026-12-29: Use the physical media check for TEST-TRACKVERSION-001#ac-mock-then-bind.</remarks>
    private static BsonDocument Row(NativeEntityKey key, string path) =>
        new() { ["_id"] = key.StableEntityId, ["Title"] = Path.GetFileNameWithoutExtension(path), ["RelativePath"] = Path.GetFileName(path) };

    /// <summary>Rejects a wrong prepared file even when the selected track identifier is correct.</summary>
    /// <remarks>2026-12-29: Discriminate the exact recovered audio path for TEST-TRACKVERSION-001#ac-mock-then-bind.</remarks>
    private static void VerifyPreparation((Guid TrackId, string? Path) expected, (Guid TrackId, string? Path) prepared) =>
        Assert.Equal(expected, prepared);
}
