using BeetsMan.Desktop.Application.Playback;
using LiteDB;
using Xunit;
using Xunit.Sdk;
using static BeetsMan.Desktop.Tests.PlaybackCheckpointAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Checks playback restart assertions with a valid fixture and deliberately altered state.</summary>
/// <remarks>2026-11-24: Prove the playback checkpoint branch of TEST-PLAYER-001 before persistence bindings.</remarks>
public sealed class PlaybackCheckpointMockTests
{
    [Fact]
    public void CheckpointAssertionsDistinguishOccurrenceAndSeekState()
    {
        Verify(Session, 2, 4, Entries, Entries[1].EntryId, TimeSpan.FromSeconds(42), true, RepeatMode.One);
        Assert.ThrowsAny<XunitException>(() => Verify(Session, 2, 4, Entries, Entries[0].EntryId, TimeSpan.FromSeconds(42), true, RepeatMode.One));
        Assert.ThrowsAny<XunitException>(() => Verify(Session, 2, 4, Entries, Entries[1].EntryId, TimeSpan.Zero, true, RepeatMode.One));
        Assert.ThrowsAny<XunitException>(() => Verify(Session, 2, 4, Entries, Entries[1].EntryId, TimeSpan.FromSeconds(42), false, RepeatMode.Off));
    }

    /// <summary>Checks all approved BSON source shapes and rejects conflicting mode or source identity.</summary>
    /// <remarks>2026-12-29: Mock-gate the successor shape for TR-RECORDS-ARCH-001#ac-litedb-c4-entities.</remarks>
    [Theory]
    [InlineData("ManualSession", "Queue", "SessionId")]
    [InlineData("SavedPlaylist", "Playlist", "PlaylistId")]
    [InlineData("NativeAlbum", "Album", "StableAlbumId")]
    [InlineData("AudioDisc", "Album", "DiscLayoutDigest")]
    public void SuccessorCheckpointDiscriminatesModesAndRecordingReferences(string kind, string mode, string key)
    {
        var native = kind != "AudioDisc";
        BsonValue identity = kind switch
        {
            "ManualSession" => new(Session),
            "SavedPlaylist" => new(Playlist),
            "NativeAlbum" => new(Album),
            _ => new(Layout)
        };
        var source = new BsonDocument { ["Kind"] = kind, [key] = identity };
        var first = new BsonDocument { ["EntryId"] = Entries[0].EntryId };
        var repeat = new BsonDocument { ["EntryId"] = Entries[1].EntryId };
        if (native)
        {
            first["TrackId"] = Track;
            first["AlbumContextId"] = Album;
            repeat["TrackId"] = Track;
            if (kind == "NativeAlbum")
                repeat["AlbumContextId"] = Album;
            if (mode == "Queue")
                repeat["ManualChecked"] = false;
        }
        else
        {
            first["AudioDisc"] = new BsonDocument { ["DiscLayoutDigest"] = Layout, ["TrackNumber"] = 1 };
            repeat["AudioDisc"] = new BsonDocument { ["DiscLayoutDigest"] = Layout, ["TrackNumber"] = 2 };
        }
        var document = new BsonDocument { ["Mode"] = mode, ["Source"] = source, ["Queue"] = new BsonArray { first, repeat } };
        if (native)
        {
            document["LibraryId"] = Library;
            document["LocalCatalogId"] = Catalog;
        }
        VerifySuccessorDocument(kind, document);

        document["Mode"] = "Unknown";
        Assert.ThrowsAny<XunitException>(() => VerifySuccessorDocument(kind, document));
        document["Mode"] = mode;
        source["Kind"] = "Unbound";
        Assert.ThrowsAny<XunitException>(() => VerifySuccessorDocument(kind, document));
        source["Kind"] = kind;

        if (native)
        {
            document["LocalCatalogId"] = Library;
            Assert.ThrowsAny<XunitException>(() => VerifySuccessorDocument(kind, document));
            document["LocalCatalogId"] = Catalog;
            repeat["ManualChecked"] = true;
        }
        else
        {
            repeat["AudioDisc"].AsDocument["TrackNumber"] = 1;
        }
        Assert.ThrowsAny<XunitException>(() => VerifySuccessorDocument(kind, document));
    }

    /// <summary>Rejects substituted metadata or unchecked defaults when reading legacy rows.</summary>
    /// <remarks>2026-12-29: Mock-gate legacy check and album context semantics for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
    [Fact]
    public void SuccessorCheckpointPreservesLegacyReadDefaults()
    {
        var rows = Entries.SetItem(0, Entries[0] with { AlbumContextId = Album }).SetItem(1, Entries[1] with { IsChecked = false });
        VerifyLegacyRows(rows);
        Assert.ThrowsAny<XunitException>(() => VerifyLegacyRows(rows.SetItem(0, rows[0] with { IsChecked = false })));
        Assert.ThrowsAny<XunitException>(() => VerifyLegacyRows(rows.SetItem(1, rows[1] with { AlbumContextId = Album })));
    }
}
