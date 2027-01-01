using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Adapters.Playback;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Testing;
using LiteDB;
using SoundFlow.Components;
using SoundFlow.Structs;
using Xunit;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class RegisteredNativeReplicaBaselineIntegrationTests
{
    /// <summary>Records two selectable versions and the listener's local preference under the recipient's actual catalog.</summary>
    /// <remarks>2027-01-01: TEST-RECORDS-002#ac-recipient-playlist-preference-playback uses real, distinguishable source files and stores the preference before reopening the recipient.</remarks>
    private static async Task<RecipientRecordingFixture> SaveRecipientRecordingChoicesAsync(LiteDbDesktopPlaylistStore peer,
        NativeLibraryBinding binding, CancellationToken token)
    {
        var mappings = (INativeLibraryBindingStore)peer;
        var original = Assert.IsType<NativeEntityKey>(DesktopAccepted(await mappings.ReadNativeEntityKeyAsync(
            binding.LibraryId, binding.LocalCatalogId, NativeEntityKind.Item, StableItem, token)));
        var otherAlbum = Key(NativeEntityKind.Album, "284224d1-e9ed-40c4-8509-c71067423afd", 6201);
        var albumChoice = Key(NativeEntityKind.Item, "1257f88a-3bde-454c-87cb-556df0a3c411", 6202);
        var preferred = Key(NativeEntityKind.Item, "8aca0f2c-0a2d-4056-9f83-25fcad8834da", 6203);
        var samples = new[]
        {
            new RecipientRecording(original, StableAlbum, "recipient-original.wav", 500, 2),
            new RecipientRecording(albumChoice, StableAlbum, "recipient-album.wav", 650, 3),
            new RecipientRecording(preferred, otherAlbum.StableEntityId, "recipient-preferred.wav", 850, 5)
        };
        foreach (var sample in samples)
            PcmWaveFixture.Write(Path.Combine(binding.MusicRoot, sample.FileName), sample.Frequency, amplitude: 6000, seconds: sample.Seconds);

        DesktopAccepted(await mappings.SaveNativeEntityKeysAsync(binding.ProfileId, binding.Revision,
            [new(otherAlbum, null), new(albumChoice, null), new(preferred, null)], token));
        var versions = (IRecordingVersionStore)peer;
        var first = DesktopAccepted(await versions.ConfirmVersionAsync(original, albumChoice, RecordingClassification.LivePerformance, 0, token));
        var second = DesktopAccepted(await versions.ConfirmVersionAsync(original, preferred, RecordingClassification.LivePerformance, first.Revision, token));
        var saved = DesktopAccepted(await versions.SaveVersionPreferenceAsync(original, preferred.StableEntityId, second.Revision, token));
        return new(binding, samples, saved.Revision);

        NativeEntityKey Key(NativeEntityKind kind, string stable, int number) =>
            new(binding.LibraryId, kind, Guid.Parse(stable), binding.LocalCatalogId, number, 1, original.NativeIdentityDigest);
    }

    /// <summary>Seeds completed audio delivery facts in the closed recipient fixture before exercising real playback.</summary>
    /// <remarks>2027-01-01: TEST-RECORDS-002#ac-recipient-playlist-preference-playback leaves catalog playback responsible for checking each fixture file's exact bytes. Registered audio delivery is exercised independently by RegisteredMetadataAndLaterGenerationAudioUseIndependentDurableProof.</remarks>
    private static void SeedRecipientAudioReceipts(string path, RecipientRecordingFixture fixture)
    {
        using var database = new LiteDatabase(path);
        var operations = database.GetCollection<BsonDocument>("pending_operations");
        var binding = fixture.Binding;
        foreach (var recording in fixture.Recordings)
        {
            using var audio = File.OpenRead(Path.Combine(binding.MusicRoot, recording.FileName));
            var item = recording.Key.StableEntityId;
            operations.Insert(new BsonDocument
            {
                ["_id"] = $"native-import-audio/{binding.LibraryId:N}/{binding.LocalCatalogId:N}/{item:N}",
                ["CommandType"] = "NativeImportAudioGeneration",
                ["LibraryId"] = binding.LibraryId,
                ["LocalCatalogId"] = binding.LocalCatalogId,
                ["StableEntityId"] = item,
                ["MusicRoot"] = binding.MusicRoot,
                ["State"] = "Available",
                ["Media"] = new BsonDocument
                {
                    ["RelativePath"] = recording.FileName,
                    ["Length"] = audio.Length,
                    ["Sha256"] = Convert.ToHexString(SHA256.HashData(audio))
                }
            });
        }
    }

    /// <summary>Loads the recipient's playback checkpoint and proves which real file wins for each saved occurrence.</summary>
    /// <remarks>2027-01-01: TEST-RECORDS-002#ac-recipient-playlist-preference-playback tests the persisted choice, Album context, exact occurrence and native decoded duration together.</remarks>
    private static async Task VerifyReopenedRecipientPlaybackAsync(string path, RegisteredMetadataOwner worker, Guid session,
        Guid playlistId, PlaylistEntry[] expected, RecipientRecordingFixture fixture, CancellationToken token)
    {
        using var peer = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false);
        var (_, authority, owner) = await OpenRegisteredPlaylistRoutes(peer, OtherDesktop, session, worker, token);
        var restored = Assert.IsType<PlaybackCheckpoint>(DesktopAccepted(await owner.ReadCheckpointAsync(session, token)));
        var published = DesktopAccepted(await owner.ReadAsync(playlistId, token));
        Assert.Equal(expected, published.Entries.ToArray());
        Assert.Equal(expected.Select(entry => (entry.EntryId, entry.TrackId, entry.AlbumContextId)),
            restored.Queue.Select(entry => (entry.EntryId, entry.TrackId, entry.AlbumContextId)));
        Assert.Equal(published.Version, restored.PlaylistBacking?.Version);

        var binding = authority.Binding;
        var original = fixture.Recordings[0];
        var albumChoice = fixture.Recordings[1];
        var preferred = fixture.Recordings[2];
        var versions = (IRecordingVersionStore)peer;
        var saved = DesktopAccepted(await versions.ReadVersionsAsync(new(binding.LibraryId, binding.LocalCatalogId),
            original.Key.StableEntityId, token));
        Assert.Equal(((Guid?)preferred.Key.StableEntityId, fixture.PreferenceRevision), (saved.PreferredTrackId, saved.Revision));
        Assert.Equal(2, saved.Relations.Length);
        var catalog = new LiteDbCatalogReader(peer, binding.LibraryId, binding.MusicRoot, () => false);
        catalog.ActivateNativeCatalog(new(binding, new LocalCatalogMedia(binding.MusicRoot), [],
            fixture.Recordings.Select(sample => sample.AlbumId).Distinct().ToDictionary(id => id,
                id => new BsonDocument { ["_id"] = id, ["Title"] = "Recipient recordings" }),
            fixture.Recordings.ToDictionary(sample => sample.Key.StableEntityId, sample => new BsonDocument
            {
                ["_id"] = sample.Key.StableEntityId,
                ["Title"] = "Recipient recording",
                ["AlbumId"] = sample.AlbumId,
                ["RelativePath"] = sample.FileName
            }), new Dictionary<Guid, NativeTrackRatingTarget>(), []),
            authority.Access.Enrollment.AgreementId, authority.Access.SnapshotId);
        using var engine = SoundFlowDecks.CreateEngine();
        var format = AudioFormat.Dvd;
        using var mixer = new Mixer(engine, format);
        using var decks = new SoundFlowDecks(engine, mixer, format, static () => { });
        var commands = new PlaybackSessionHandlers(new(session, 0, new(0, [], true), PlaybackCapabilities.Transport, TransportStatus.Stopped),
            DeckId.A, new SoundFlowPlaybackTransport(catalog, decks), owner, queuePlaylists: new(owner, owner, owner, OtherDesktop),
            recordingSources: catalog).Register(new()).Build();
        var request = new RequestContext(Guid.NewGuid(), OtherDesktop);
        var loaded = DesktopAccepted(await commands.SendAsync(new LoadPlaylistQueue(session, playlistId, published.Version.Revision),
            Command(), token));
        Assert.Equal(restored.Queue.ToArray(), loaded.Queue.Entries.ToArray());
        var untagged = Assert.Single(loaded.Queue.Entries, entry => entry.AlbumContextId is null);
        var tagged = Assert.Single(loaded.Queue.Entries, entry => entry.AlbumContextId == StableAlbum);
        Assert.NotEqual(untagged.EntryId, tagged.EntryId);
        DesktopAccepted(await commands.SendAsync(new SetRecordingMode(session, RecordingSelectionMode.Concert), Command(), token));

        await VerifyPlaybackAsync(tagged, albumChoice, "album-context");
        await VerifyPlaybackAsync(untagged, preferred, "saved-preference");
        DesktopAccepted(await versions.SaveVersionPreferenceAsync(original.Key, null, saved.Revision, token));
        await VerifyPlaybackAsync(untagged, albumChoice, "deterministic-available");

        CommandContext Command() => new(request, Guid.NewGuid());

        async Task VerifyPlaybackAsync(QueueEntry entry, RecipientRecording recording, string reason)
        {
            var decision = Assert.IsType<RecordingVersionDecision>(DesktopAccepted(await catalog.ResolveOccurrenceAsync(
                entry, RecordingSelectionMode.Concert, explicitTrack: null, token)));
            Assert.Equal((RecordingVersionDisposition.Play, reason), (decision.Disposition, decision.Reason));
            Assert.Equal(Path.Combine(binding.MusicRoot, recording.FileName), decision.File?.LocalPath);
            var state = DesktopAccepted(await commands.SendAsync(new PlayQueueEntry(session, entry.EntryId), Command(), token));
            Assert.Equal(TransportStatus.Playing, state.Status);
            Assert.Equal(((Guid?)entry.EntryId, (Guid?)entry.TrackId), (state.ActiveQueueEntryId, state.ActiveTrackId));
            Assert.Equal(((Guid?)recording.Key.StableEntityId, reason), (state.Recording?.SelectedTrackId, state.Recording?.Reason));
            Assert.InRange(Assert.IsType<TimeSpan>(state.Duration).TotalSeconds, recording.Seconds - 0.01, recording.Seconds + 0.01);
            Assert.Equal(loaded.Queue.Entries.ToArray(), state.Queue.Entries.ToArray());
        }
    }

    /// <summary>Identifies one receiver-side candidate and the physical characteristics of its fixture audio.</summary>
    private sealed record RecipientRecording(NativeEntityKey Key, Guid AlbumId, string FileName, int Frequency, int Seconds);

    /// <summary>Retains the receiver's catalog, recording roster and saved preference revision across close and reopen.</summary>
    private sealed record RecipientRecordingFixture(NativeLibraryBinding Binding, RecipientRecording[] Recordings, long PreferenceRevision);
}
