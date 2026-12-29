using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Playback;
using LiteDB;
using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Defines observable queue and seek checkpoints for tests of the playback owner.</summary>
/// <remarks>2026-11-24: Establish independent TEST-PLAYER-001/002 expectations for FR-PLAYER-001#ac-transport.</remarks>
internal static class PlaybackCheckpointAssertions
{
    public static readonly Guid Session = Guid.Parse("71000000-0000-0000-0000-000000000001");
    public static readonly Guid Track = Guid.Parse("72000000-0000-0000-0000-000000000001");
    public static readonly ImmutableArray<QueueEntry> Entries =
    [
        new(Guid.Parse("73000000-0000-0000-0000-000000000001"), Track),
        new(Guid.Parse("73000000-0000-0000-0000-000000000002"), Track)
    ];

    public static void Verify(Guid session, long checkpointRevision, long queueRevision, ImmutableArray<QueueEntry> entries,
        Guid? activeEntry, TimeSpan position, bool shuffle, RepeatMode repeat)
    {
        Assert.Equal(Session, session);
        Assert.Equal(2, checkpointRevision);
        Assert.Equal(4, queueRevision);
        Assert.Equal(Entries.AsEnumerable(), entries);
        Assert.Equal(Entries[1].EntryId, activeEntry);
        Assert.Equal(TimeSpan.FromSeconds(42), position);
        Assert.True(shuffle);
        Assert.Equal(RepeatMode.One, repeat);
    }

    internal static readonly Guid Library = Guid.Parse("74000000-0000-0000-0000-000000000001");
    internal static readonly Guid Catalog = Guid.Parse("74000000-0000-0000-0000-000000000002");
    internal static readonly Guid Album = Guid.Parse("74000000-0000-0000-0000-000000000003");
    internal static readonly Guid Playlist = Guid.Parse("74000000-0000-0000-0000-000000000004");
    internal static readonly string Layout = new('A', 64);

    /// <summary>Asserts the versioned successor document directly against its approved source and occurrence contract.</summary>
    /// <remarks>2026-12-29: Bind TR-RECORDS-ARCH-001#ac-litedb-c4-entities and FR-PLAYQUEUE-001#ac-check-persistence to raw BSON.</remarks>
    internal static void VerifySuccessorDocument(string kind, BsonDocument document)
    {
        var expectedMode = kind switch { "ManualSession" => "Queue", "SavedPlaylist" => "Playlist", _ => "Album" };
        Assert.Equal(expectedMode, document["Mode"].AsString);
        var source = document["Source"].AsDocument;
        Assert.Equal(kind, source["Kind"].AsString);
        var rows = document["Queue"].AsArray.Select(row => row.AsDocument).ToArray();
        Assert.Equal(Entries.Select(entry => entry.EntryId), rows.Select(row => row["EntryId"].AsGuid));
        Assert.True(document["NativeAlbum"].IsNull && document["OpticalLayoutDigest"].IsNull);

        if (kind == "AudioDisc")
        {
            Assert.True(document["LibraryId"].IsNull && document["LocalCatalogId"].IsNull);
            Assert.Equal(Layout, source["DiscLayoutDigest"].AsString);
            for (var i = 0; i < rows.Length; i++)
            {
                var disc = rows[i]["AudioDisc"].AsDocument;
                Assert.Equal(Layout, disc["DiscLayoutDigest"].AsString);
                Assert.Equal(i + 1, disc["TrackNumber"].AsInt32);
                Assert.True(rows[i]["TrackId"].IsNull && rows[i]["AlbumContextId"].IsNull && rows[i]["ManualChecked"].IsNull);
            }
            return;
        }

        Assert.Equal(Library, document["LibraryId"].AsGuid);
        Assert.Equal(Catalog, document["LocalCatalogId"].AsGuid);
        Assert.Equal(Track, rows[0]["TrackId"].AsGuid);
        Assert.Equal(Track, rows[1]["TrackId"].AsGuid);
        Assert.Equal(Album, rows[0]["AlbumContextId"].AsGuid);
        if (kind == "NativeAlbum")
            Assert.Equal(Album, rows[1]["AlbumContextId"].AsGuid);
        else
            Assert.True(rows[1]["AlbumContextId"].IsNull);
        Assert.All(rows, row => Assert.True(row["AudioDisc"].IsNull && row["IsChecked"].IsNull));
        if (kind == "ManualSession")
        {
            Assert.Equal(Session, source["SessionId"].AsGuid);
            Assert.True(rows[0]["ManualChecked"].IsNull);
            Assert.True(rows[1]["ManualChecked"].IsBoolean);
            Assert.False(rows[1]["ManualChecked"].AsBoolean);
        }
        else
        {
            Assert.All(rows, row => Assert.True(row["ManualChecked"].IsNull));
            if (kind == "SavedPlaylist")
                Assert.Equal(Playlist, source["PlaylistId"].AsGuid);
            else
                Assert.Equal(Album, source["StableAlbumId"].AsGuid);
        }
    }

    /// <summary>Verifies an old checkpoint's absent check flag and absent album context independently.</summary>
    /// <remarks>2026-12-29: Cover legacy playback row semantics for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
    internal static void VerifyLegacyRows(ImmutableArray<QueueEntry> rows) => Assert.Collection(rows,
        first => Assert.Equal(Entries[0] with { AlbumContextId = Album }, first),
        second => Assert.Equal(Entries[1] with { IsChecked = false }, second));
}
