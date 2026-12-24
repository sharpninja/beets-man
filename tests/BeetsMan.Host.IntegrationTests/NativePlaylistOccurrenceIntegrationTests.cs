using System.Text.Json;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Adapters.Persistence;
using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using Xunit;

namespace BeetsMan.Host.IntegrationTests;

/// <summary>Binds the approved ordered occurrence fixture to the registered Host writer and Desktop feed projection.</summary>
/// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities exercises exact entry and Album identities, legacy absence, and the separate role-owned revisions.</remarks>
public sealed partial class NativePlaylistOccurrenceIntegrationTests
{
    private static readonly Guid Library = Guid.Parse("bef58fc3-5729-4f4e-8315-2e3dc3b00b2a");
    private static readonly Guid Origin = Guid.Parse("952c666f-4a13-435c-9921-aacebefb1612");
    private static readonly Guid Operation = Guid.Parse("c6ddb285-12da-4e3b-a473-f52c74aa0030");
    private static readonly Guid Playlist = Guid.Parse("67fef1f1-7df7-4e89-ae42-de7ab576d3f1");
    private static readonly Guid Track = Guid.Parse("48919dd6-14f0-40f3-959a-9fa5266e50ab");
    private static readonly Guid Album = Guid.Parse("54f14d9a-8aec-4d6c-97de-2bdc71b44d5c");
    private static readonly Guid First = Guid.Parse("fa1d8c48-c2b4-4f92-b454-ef6cc1da348f");
    private static readonly Guid Second = Guid.Parse("5784ba6b-751a-434d-88eb-ff9102ea9460");
    private const string Name = "Late night";

    /// <summary>Commits and reloads a contextual occurrence followed by an independent legacy appearance of the same track.</summary>
    [Fact]
    public async Task RegisteredPublicationRetainsExactContextAndRejectsForeignOrWrongKind()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-native-playlist-saved-occurrences-");
        try
        {
            var hostPath = Path.Combine(root.FullName, "host.db");
            var desktopPath = Path.Combine(root.FullName, "desktop.db");
            var recipient = Guid.NewGuid();
            var draft = Guid.NewGuid();
            var foreignAlbum = Guid.NewGuid();
            Seed(hostPath, desktopPath, recipient, foreignAlbum);
            var source = new PlaylistSaveSource(PlaylistSaveSourceKind.Draft, draft);
            var request = new PlaylistSaveRequest(Origin, Operation, source, Playlist, 20, Name, [new(First, Track, Album), new(Second, Track)]);
            var pending = new PendingPlaylistSave(new(Origin, Operation), draft, 6, new(Playlist, 20), Name,
                [new(First, Track, Album), new(Second, Track)], PendingPlaylistSaveStatus.Pending) { ResolutionLibraryId = Library };
            using (var desktop = LiteDbDesktopPlaylistStore.Open(desktopPath, allowCreate: false))
            {
                DesktopResult(await desktop.ExecuteAsync<bool>(repositories =>
                {
                    repositories.Drafts.Add(new(draft, 6, Name, pending.Entries, pending.BasePlaylist));
                    repositories.Operations.Add(pending);
                    return new Outcome<bool>.Success(true);
                }, token));
            }

            var caller = new AuthenticatedHostInstance(Library, Origin);
            PlaylistSaveResponse accepted;
            using (var host = LiteDbHostPlaylistStore.Open(hostPath, allowCreate: false))
            {
                var writer = new HostPlaylistWriter(host);
                foreach (var wrongAlbum in new[] { Track, foreignAlbum })
                {
                    var rejection = Assert.IsType<HostOutcome<PlaylistSaveResponse>.Rejected>(await writer.SaveAsync(Library, caller,
                        request with { Entries = [request.Entries[0] with { AlbumContextId = wrongAlbum }, request.Entries[1]] }, token));
                    Assert.Equal("playlist-album-context-unavailable", rejection.Code);
                }

                Assert.Equal(42, HostResult(await host.ReadPublicationAsync(Library, 42, token)).CurrentRevision);
                accepted = HostResult(await writer.SaveAsync(Library, caller, request, token));
                Assert.Equal((Playlist, 21L, 43L), (accepted.PlaylistId, accepted.PlaylistRevision, accepted.FeedRevision));
            }

            using (var host = LiteDbHostPlaylistStore.Open(hostPath, allowCreate: false))
            using (var desktop = LiteDbDesktopPlaylistStore.Open(desktopPath, allowCreate: false))
            {
                var writer = new HostPlaylistWriter(host);
                Assert.Equal(accepted, HostResult(await writer.SaveAsync(Library, caller, request, token)));
                var receiptRejection = Assert.IsType<HostOutcome<PlaylistSaveResponse>.Rejected>(await writer.SaveAsync(Library, caller,
                    request with { Entries = [request.Entries[0] with { AlbumContextId = null }, request.Entries[1]] }, token));
                Assert.Equal("operation-intent-mismatch", receiptRejection.Code);
                var recorded = HostResult(await host.ReadPlaylistAsync(Library, Playlist, token));
                Assert.Equal(request.Entries.ToArray(), recorded?.Entries.ToArray());
                Assert.Null(HostResult(await host.ReadPlaylistAsync(Guid.NewGuid(), Playlist, token)));
                var page = HostResult(await ((IHostCatalogReplication)host).ReadCatalogChangesAsync(Library, new(Library, recipient), 42, 43, 1, token));
                var edition = Assert.IsType<ReplicaPlaylist>(Assert.Single(Assert.Single(page.Revisions).Changes).Entity);
                Assert.Equal(Name, edition.Name);
                Assert.Equal(21, edition.PlaylistRevision);
                Assert.Equal(request.Entries.ToArray(), edition.Entries.ToArray());
                Assert.Equal(43, DesktopResult(await desktop.ApplyCatalogPageAsync(page, token)).Cursor);
                Assert.IsType<Outcome<BeetsMan.Desktop.Application.Replication.ReplicationState>.Invalid>(
                    await desktop.ApplyCatalogPageAsync(page with { RecipientInstanceId = Origin }, token));
                var resolved = DesktopResult(await new LiteDbCatalogReader(desktop, Library, root.FullName, () => false).ReadAsync(Playlist, token));
                Assert.Equal(pending.Entries.ToArray(), resolved.Entries.ToArray());
                var reopenedPending = Assert.Single(DesktopResult(await desktop.ReadPendingDraftSavesAsync(Origin, token)));
                Assert.Equal(6, reopenedPending.DraftRevision);
                Assert.Equal(pending.Entries.ToArray(), reopenedPending.Entries.ToArray());
                Assert.Equal(pending.Entries.ToArray(), DesktopResult(await desktop.ReadDraftAsync(draft, token))?.Entries.ToArray());
            }

            using (var storedHost = new LiteDatabase(hostPath))
            using (var storedDesktop = new LiteDatabase(desktopPath))
            {
                VerifyRetainedPlaylistPublication(storedHost, storedDesktop, draft, recipient);
                var operations = storedDesktop.GetCollection<BsonDocument>("pending_operations");
                var written = operations.FindById($"{Origin:N}/{Operation:N}");
                Assert.NotNull(written);
                written["Payload"].AsDocument["Version"] = 2;
                Assert.True(operations.Update(written));
            }
            using (var desktop = LiteDbDesktopPlaylistStore.Open(desktopPath, allowCreate: false))
            {
                var invalidVersion = await Assert.ThrowsAsync<InvalidDataException>(() => desktop.ReadPendingDraftSavesAsync(Origin, token));
                Assert.Equal("The pending playlist operation has an unsupported payload.", invalidVersion.Message);
            }
            using var legacyJson = JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(request.Entries[1]));
            Assert.False(legacyJson.RootElement.TryGetProperty(nameof(PlaylistEntryData.AlbumContextId), out _));
        }
        finally { root.Delete(recursive: true); }
    }

    private static void Seed(string hostPath, string desktopPath, Guid recipient, Guid foreignAlbum)
    {
        using (LiteDbHostPlaylistStore.Open(hostPath, allowCreate: true)) { }
        using (LiteDbDesktopPlaylistStore.Open(desktopPath, allowCreate: true)) { }
        using var host = new LiteDatabase(hostPath);
        using var desktop = new LiteDatabase(desktopPath);
        var registry = host.GetCollection<BsonDocument>("registered_instances");
        foreach (var id in new[] { Origin, recipient })
            registry.Insert(new BsonDocument { ["_id"] = id, ["LibraryId"] = Library, ["Role"] = "Desktop", ["Status"] = "Active" });
        var mappings = host.GetCollection<BsonDocument>("native_entity_keys");
        mappings.Insert(Key(Library, NativeEntityKind.Item, Track, 31));
        mappings.Insert(Key(Library, NativeEntityKind.Album, Album, 21));
        mappings.Insert(Key(Guid.NewGuid(), NativeEntityKind.Album, foreignAlbum, 22));
        var desktopMappings = desktop.GetCollection<BsonDocument>("native_entity_keys");
        desktopMappings.Insert(Key(Library, NativeEntityKind.Item, Track, 131));
        desktopMappings.Insert(Key(Library, NativeEntityKind.Album, Album, 121));
        host.GetCollection<BsonDocument>("saved_playlists").Insert(new BsonDocument
        {
            ["_id"] = Playlist, ["LibraryId"] = Library, ["Revision"] = 20L, ["Name"] = "Prior exact edition",
            ["Entries"] = new BsonArray { new BsonDocument { ["EntryId"] = Second, ["TrackId"] = Track, ["AlbumContextId"] = BsonValue.Null } }
        });
        host.GetCollection<BsonDocument>("revision_heads").Insert(new BsonDocument
        {
            ["_id"] = Library, ["CurrentRevision"] = 42L, ["MinRetainedRevision"] = 42L
        });
        desktop.GetCollection<BsonDocument>("sync_checkpoints").Insert(new BsonDocument
        {
            ["_id"] = $"{Library:N}/catalog", ["LibraryId"] = Library, ["OriginInstanceId"] = recipient,
            ["Feed"] = "catalog", ["AppliedRevision"] = 42L, ["SnapshotRequired"] = false
        });
    }

    private static BsonDocument Key(Guid library, NativeEntityKind kind, Guid stable, long native) => new()
    {
        ["_id"] = new BsonDocument { ["LibraryId"] = library, ["EntityKind"] = kind.ToString(), ["StableEntityId"] = stable },
        ["LibraryId"] = library, ["StableEntityId"] = stable, ["EntityKind"] = kind.ToString(),
        ["NativeKey"] = native, ["PublishedRevision"] = 42L, ["NativeIdentityDigest"] = new string('A', 64)
    };

    private static T HostResult<T>(HostOutcome<T> outcome) => Assert.IsType<HostOutcome<T>.Success>(outcome).Value;
    private static T DesktopResult<T>(Outcome<T> outcome) => Assert.IsType<Outcome<T>.Success>(outcome).Value;
}
