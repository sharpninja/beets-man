using LiteDB;
using Xunit;
using static BeetsMan.Testing.Slice003RetainedMapperAssertions;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class NativePlaylistOccurrenceIntegrationTests
{
    /// <summary>Compares reopened role-owned playlist, draft, operation, and checkpoint rows to independently specified BSON.</summary>
    private static void VerifyRetainedPlaylistPublication(LiteDatabase host, LiteDatabase desktop, Guid draft, Guid recipient)
    {
        const string hostPlaylist = "saved_playlists";
        const string desktopPlaylist = "catalog_playlists";
        const string draftCollection = "playlist_drafts";
        const string operationCollection = "pending_operations";
        const string checkpointCollection = "sync_checkpoints";
        var catalogCursor = $"{Library:N}/catalog";
        var operationKey = $"{Origin:N}/{Operation:N}";
        var expectedEntries = new BsonArray
        {
            new BsonDocument { ["EntryId"] = First, ["TrackId"] = Track, ["AlbumContextId"] = Album },
            new BsonDocument { ["EntryId"] = Second, ["TrackId"] = Track }
        };
        var hostRow = ReadOwned(host, hostPlaylist, Playlist);
        var desktopRow = ReadOwned(desktop, desktopPlaylist, Playlist);
        var draftRow = ReadOwned(desktop, draftCollection, draft);
        var operationRow = ReadOwned(desktop, operationCollection, operationKey);
        var checkpointRow = ReadOwned(desktop, checkpointCollection, catalogCursor);

        Verify(new("Host", hostPlaylist, new BsonDocument
        {
            ["_id"] = Playlist, ["LibraryId"] = Library, ["Revision"] = 21L, ["Name"] = Name, ["Entries"] = expectedEntries
        }, ExpectedOccurrenceTargets("hostNativeKey")),
            new("Host", hostPlaylist, hostRow, ResolveOccurrenceTargets(host, hostRow, "hostNativeKey")));
        Verify(new("Desktop", desktopPlaylist, new BsonDocument
        {
            ["_id"] = Playlist, ["LibraryId"] = Library, ["SourceRevision"] = 43L, ["PlaylistRevision"] = 21L, ["Name"] = Name,
            ["Entries"] = expectedEntries
        }, ExpectedOccurrenceTargets("desktopNativeKey")),
            new("Desktop", desktopPlaylist, desktopRow, ResolveOccurrenceTargets(desktop, desktopRow, "desktopNativeKey")));
        Verify(new("Desktop", draftCollection, new BsonDocument
        {
            ["_id"] = draft, ["PlaylistId"] = Playlist, ["ExpectedHostRevision"] = 20L, ["DraftRevision"] = 6L,
            ["ProposedName"] = Name, ["Entries"] = expectedEntries
        }, [new("desktopPlaylist", Playlist)]),
            new("Desktop", draftCollection, draftRow, [new("desktopPlaylist", ReadOwned(desktop, desktopPlaylist, draftRow["PlaylistId"])["_id"])]));
        Verify(new("Desktop", operationCollection, new BsonDocument
        {
            ["_id"] = operationKey, ["OriginInstanceId"] = Origin, ["OperationId"] = Operation,
            ["DirectAgreementId"] = BsonValue.Null, ["LibraryId"] = Library, ["DraftId"] = draft,
            ["QueueSessionId"] = BsonValue.Null, ["ExpectedRevision"] = 20L, ["State"] = "Pending",
            ["Payload"] = new BsonDocument
            {
                ["Version"] = 1, ["DraftRevision"] = 6L, ["PlaylistId"] = Playlist, ["Name"] = Name, ["Entries"] = expectedEntries,
                ["CommittedPlaylistId"] = BsonValue.Null, ["CommittedRevision"] = BsonValue.Null, ["CommittedDraftRevision"] = BsonValue.Null,
                ["CommittedFeedRevision"] = BsonValue.Null, ["QueueSource"] = BsonValue.Null, ["ConflictCode"] = BsonValue.Null,
                ["ActualHostRevision"] = BsonValue.Null, ["Issues"] = new BsonArray()
            }
        }, [new("desktopDraft", draft)]),
            new("Desktop", operationCollection, operationRow, [new("desktopDraft", ReadOwned(desktop, draftCollection, operationRow["DraftId"])["_id"])]));
        Verify(new("Desktop", checkpointCollection, new BsonDocument
        {
            ["_id"] = catalogCursor, ["LibraryId"] = Library, ["Feed"] = "catalog", ["OriginInstanceId"] = recipient,
            ["AppliedRevision"] = 43L, ["SnapshotRequired"] = false
        }, [new("desktopPlaylist", Playlist)]),
            new("Desktop", checkpointCollection, checkpointRow,
                [new("desktopPlaylist", Assert.Single(desktop.GetCollection<BsonDocument>(desktopPlaylist).FindAll(), row =>
                    row["LibraryId"].Equals(checkpointRow["LibraryId"]) && row["SourceRevision"].Equals(checkpointRow["AppliedRevision"]))["_id"])]));
        Assert.False(draftRow.ContainsKey("LibraryId"));
        Assert.False(draftRow.ContainsKey("LocalCatalogId"));
        Assert.Null(desktop.GetCollection<BsonDocument>(draftCollection).FindById($"direct/{recipient:N}/{draft:N}"));
        Assert.Null(desktop.GetCollection<BsonDocument>(hostPlaylist).FindById(Playlist));
        Assert.Null(host.GetCollection<BsonDocument>(desktopPlaylist).FindById(Playlist));
    }

    private static Edge[] ExpectedOccurrenceTargets(string target) =>
        [new(target, OccurrenceTargetKey(Library, "Item", Track)), new(target, OccurrenceTargetKey(Library, "Album", Album))];

    private static Edge[] ResolveOccurrenceTargets(LiteDatabase database, BsonDocument playlist, string target)
    {
        var references = playlist["Entries"].AsArray.SelectMany(value =>
        {
            var row = value.AsDocument;
            var item = (Kind: "Item", Id: row["TrackId"].AsGuid);
            return row.ContainsKey("AlbumContextId")
                ? new[] { item, (Kind: "Album", Id: row["AlbumContextId"].AsGuid) }
                : new[] { item };
        });
        return references.Distinct().Select(reference => new Edge(target, ReadOwned(database, "native_entity_keys",
            OccurrenceTargetKey(playlist["LibraryId"], reference.Kind, reference.Id))["_id"])).ToArray();
    }

    private static BsonDocument OccurrenceTargetKey(BsonValue library, string kind, BsonValue stable) =>
        new() { ["LibraryId"] = library, ["EntityKind"] = kind, ["StableEntityId"] = stable };

    private static BsonDocument ReadOwned(LiteDatabase database, string collection, BsonValue key) =>
        Assert.IsType<BsonDocument>(database.GetCollection<BsonDocument>(collection).FindById(key));
}
