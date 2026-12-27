using System.Collections.Immutable;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Host.Contracts.V1;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Binds the approved recording version cases to exact native keys and reopened LiteDB records.</summary>
/// <remarks>2026-12-27: Exercise retained preferences, verified classifications and album precedence for TEST-TRACKVERSION-001#ac-mock-then-bind.</remarks>
public sealed class RecordingVersionPersistenceTests
{
    /// <summary>Verifies that a classified alternate and saved preference survive reopening without replacing a queue entry.</summary>
    [Fact]
    public async Task ConfirmedRecordingSurvivesReopenAndAvailabilityChanges()
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("beets-recording-versions-");
        try
        {
            var db = Path.Combine(folder.FullName, "desktop.db");
            var library = Guid.NewGuid();
            var catalog = Guid.NewGuid();
            var album = Guid.NewGuid();
            var otherAlbum = Guid.NewGuid();
            var digest = new string('A', 64);
            var subject = new NativeEntityKey(library, NativeEntityKind.Item, Guid.NewGuid(), catalog, 1, 1, digest);
            var alternate = new NativeEntityKey(library, NativeEntityKind.Item, Guid.NewGuid(), catalog, 2, 1, digest);
            var preferred = new NativeEntityKey(library, NativeEntityKind.Item, Guid.NewGuid(), catalog, 3, 1, digest);
            var scope = new RecordingCatalogScope(library, catalog);
            using (var store = LiteDbDesktopPlaylistStore.Open(db, allowCreate: true))
            {
                var bindings = (INativeLibraryBindingStore)store;
                var proposed = new NativeLibraryBinding(store.StoreId, library, catalog, Path.Combine(folder.FullName, "config.yaml"),
                    Path.Combine(folder.FullName, "beets.db"), folder.FullName, digest, null, 0);
                var binding = Success(await bindings.SaveNativeLibraryBindingAsync(proposed, 0, token));
                Success(await bindings.SaveNativeEntityKeysAsync(binding.ProfileId, binding.Revision,
                    [new(subject, null), new(alternate, null), new(preferred, null)], token));
                var versions = (IRecordingVersionStore)store;
                Assert.IsType<Outcome<StoredRecordingVersions>.Invalid>(
                    await versions.SaveVersionPreferenceAsync(subject, preferred.StableEntityId, 0, token));
                Assert.IsType<Outcome<StoredRecordingVersions>.Invalid>(await versions.ConfirmVersionAsync(subject,
                    alternate with { LocalCatalogId = Guid.NewGuid() }, RecordingClassification.LivePerformance, 0, token));
                var first = Success(await versions.ConfirmVersionAsync(subject, alternate, RecordingClassification.LivePerformance, 0, token));
                var next = Success(await versions.ConfirmVersionAsync(subject, preferred, RecordingClassification.Studio, first.Revision, token));
                Assert.IsType<Outcome<StoredRecordingVersions>.Conflict>(
                    await versions.SaveVersionPreferenceAsync(subject, preferred.StableEntityId, first.Revision, token));
                Success(await versions.SaveVersionPreferenceAsync(subject, preferred.StableEntityId, next.Revision, token));
            }

            using var reopened = LiteDbDesktopPlaylistStore.Open(db, allowCreate: false);
            var read = (IRecordingVersionStore)reopened;
            Assert.IsType<Outcome<StoredRecordingVersions>.Invalid>(
                await read.ReadVersionsAsync(scope with { LocalCatalogId = Guid.NewGuid() }, subject.StableEntityId, token));
            var result = Success(await read.ReadVersionsAsync(scope, subject.StableEntityId, token));
            Assert.Equal(preferred.StableEntityId, result.PreferredTrackId);
            var files = result.Relations.Select(relation => new RecordingVersionCandidate(scope, relation.StableTrackId,
                relation.StableTrackId == alternate.StableEntityId ? album : otherAlbum, Path.Combine(folder.FullName, relation.Classification + ".wav"),
                relation.Classification, relation.ConfirmationRevision > 0)).ToImmutableArray();
            var original = new RecordingVersionCandidate(scope, subject.StableEntityId, album, Path.Combine(folder.FullName, "original.wav"),
                RecordingClassification.Studio, true);
            var occurrence = new QueueEntry(Guid.NewGuid(), subject.StableEntityId, album);
            var request = new RecordingVersionRequest(scope, occurrence, RecordingSelectionMode.Concert, true,
                original, files, result.PreferredTrackId, null);
            var concert = RecordingVersionResolver.Resolve(request);
            Assert.Equal((RecordingVersionDisposition.Play, "album-context", alternate.StableEntityId),
                (concert.Disposition, concert.Reason, concert.File?.TrackId));
            Assert.Equal(occurrence, concert.Occurrence);

            var legacy = occurrence with { AlbumContextId = null };
            var automatic = request with { Occurrence = legacy, Mode = RecordingSelectionMode.Automatic };
            Assert.Equal(preferred.StableEntityId, RecordingVersionResolver.Resolve(automatic).File?.TrackId);
            var unavailable = automatic with
            {
                ConfirmedVersions = [.. files.Select(file => file.TrackId == preferred.StableEntityId ? file with { LocalPath = null } : file)]
            };
            var fallback = RecordingVersionResolver.Resolve(unavailable);
            Assert.Equal("preferred-file-unavailable", fallback.Reason);
            Assert.Equal(legacy, fallback.Occurrence);
            Assert.Equal(preferred.StableEntityId, Success(await read.ReadVersionsAsync(scope, subject.StableEntityId, token)).PreferredTrackId);
            var hold = RecordingVersionResolver.Resolve(request with { Mode = RecordingSelectionMode.Karaoke });
            Assert.Equal(RecordingVersionDisposition.Offer, hold.Disposition);
            Assert.Equal("mode-unavailable", hold.Reason);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    /// <summary>Requires the real native storage operation to return an accepted outcome.</summary>
    private static T Success<T>(Outcome<T> result) => Assert.IsType<Outcome<T>.Success>(result).Value;
}
