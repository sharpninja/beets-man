using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Maps playback checkpoints inside the same validated local LiteDB file.</summary>
/// <remarks>2026-11-24: Add the playback session repository for FR-PLAYER-001#ac-transport and TR-RECORDS-ARCH-001#ac-litedb-repositories.</remarks>
/// <remarks>2026-11-24: Reopen the exact local staged queue save for FR-LIBRARY-002#ac-batch-local.</remarks>
/// <remarks>2026-11-25: Commit a new play and its playback checkpoint together for FR-RECORDS-001#ac-offline.</remarks>
/// <remarks>2026-11-30: Roll back the checkpoint on standalone peer journal failure for FR-PEERSYNC-001#ac-committed-records.</remarks>
public sealed partial class LiteDbDesktopPlaylistStore : IPlaybackHistoryCheckpointStore
{
    /// <inheritdoc />
    public Task<Outcome<PlaybackCheckpoint?>> ReadCheckpointAsync(Guid sessionId, CancellationToken cancellationToken) =>
        OnLaneAsync<PlaybackCheckpoint?>(() =>
        {
            var row = database.GetCollection<BsonDocument>("playback_sessions").FindById(sessionId);
            if (row is not null && !ValidCheckpointSource(row))
                return new Outcome<PlaybackCheckpoint?>.Invalid([new("invalid-playback-checkpoint")]);
            var checkpoint = row is null ? null : ReadCheckpoint(row);
            if (checkpoint is { ManualCatalog: null, ManualCatalogUnresolved: false } legacy &&
                !(IsManualCheckpoint(legacy) ? legacy.Queue : legacy.RetainedManualQueue).IsEmpty)
                checkpoint = ResolveLegacyManualCatalog(legacy);
            return ValidQueueCatalog(checkpoint?.PlaylistBacking) ? new Outcome<PlaybackCheckpoint?>.Success(checkpoint) :
                new Outcome<PlaybackCheckpoint?>.Invalid([new("invalid-playback-checkpoint")]);
        }, cancellationToken);

    /// <inheritdoc />
    public Task<Outcome<PlaybackCheckpoint>> SaveCheckpointAsync(PlaybackCheckpoint checkpoint, long expectedRevision, CancellationToken cancellationToken) =>
        OnLaneAsync(() => Transact(() => SaveCheckpoint(checkpoint, expectedRevision), cancellationToken), cancellationToken);

    /// <inheritdoc />
    public Task<Outcome<PlaybackCheckpoint>> SaveCheckpointWithPlayAsync(PlaybackCheckpoint checkpoint, long expectedRevision,
        LibraryRecordScope scope, RecordPlay play, CancellationToken token) => OnLaneAsync(() => Transact(() =>
    {
        if (scope.LibraryId == Guid.Empty || scope.OriginInstanceId == Guid.Empty || play.PlayId == Guid.Empty || play.TrackId == Guid.Empty ||
            play.PlayedAtUtc.Offset != TimeSpan.Zero || play.PlayedAtUtc.UtcTicks == 0)
            return new Outcome<PlaybackCheckpoint>.Invalid([new("invalid-playback-history")]);
        var saved = SaveCheckpoint(checkpoint, expectedRevision);
        if (saved is not Outcome<PlaybackCheckpoint>.Success)
            return saved is Outcome<PlaybackCheckpoint>.Conflict { Code: "stale-playback-checkpoint" } &&
                IsCommittedPlaybackPlay(checkpoint, scope, play) ? new Outcome<PlaybackCheckpoint>.Success(checkpoint) : saved;
        var recorded = StageListenerPlay(scope, play.PlayId, play);
        return recorded switch
        {
            Outcome<RecordedPlay>.Success => saved,
            Outcome<RecordedPlay>.Conflict conflict => new Outcome<PlaybackCheckpoint>.Conflict(conflict.Code, conflict.ActualRevision),
            Outcome<RecordedPlay>.Invalid invalid => new Outcome<PlaybackCheckpoint>.Invalid(invalid.Issues),
            Outcome<RecordedPlay>.Cancelled => new Outcome<PlaybackCheckpoint>.Cancelled(),
            Outcome<RecordedPlay>.DependencyFailure failure => new Outcome<PlaybackCheckpoint>.DependencyFailure(failure.Code, failure.Retryable),
            _ => throw new InvalidOperationException("Unexpected local listening stage outcome.")
        };
    }, token), token);

    /// <summary>Recognizes the already committed checkpoint and play when their local receipt was lost.</summary>
    /// <remarks>2026-11-25: Retry the same observed play for FR-RECORDS-001#ac-offline.</remarks>
    private bool IsCommittedPlaybackPlay(PlaybackCheckpoint checkpoint, LibraryRecordScope scope, RecordPlay play)
    {
        var record = PendingRecords().FindById(ListenerKey(scope, play.PlayId));
        if (!IsCommittedPlaybackCheckpoint(checkpoint))
            return false;
        if (record is not null)
            return MatchesIntent(record, scope, SerializeIntent(new LibraryRecordIntent.Play(play.PlayId, play.TrackId, play.PlayedAtUtc)));
        return ReadSelectedRegisteredNativeReplica(scope.LibraryId, scope.OriginInstanceId) is
            Outcome<SelectedRegisteredNativeReplica?>.Success { Value: { } selected } &&
            NativeListenerTrackExists(scope.LibraryId, selected.Binding.LocalCatalogId, play.TrackId) &&
            ReadNativeListenerEdition(scope.LibraryId, CatalogEntityKind.Play, play.PlayId) is { Entity: ReplicaPlay owned } &&
            owned.TrackId == play.TrackId && owned.PlayedAtUtc == play.PlayedAtUtc;
    }

    /// <summary>Matches the exact committed checkpoint for a retried atomic history write.</summary>
    /// <remarks>2026-11-30: Use the detached snapshot for private and shared plays under FR-RECORDS-001#ac-offline.</remarks>
    private bool IsCommittedPlaybackCheckpoint(PlaybackCheckpoint checkpoint)
    {
        var row = database.GetCollection<BsonDocument>("playback_sessions").FindById(checkpoint.SessionId);
        if (row is null || !ValidCheckpointSource(row))
            return false;
        checkpoint = BindPlaylistCatalog(checkpoint);
        var committed = ReadCheckpoint(row);
        return committed == (checkpoint with { Queue = committed.Queue, RetainedManualQueue = committed.RetainedManualQueue,
                UncheckedAlbumMembers = committed.UncheckedAlbumMembers, UncheckedOpticalEntries = committed.UncheckedOpticalEntries,
                OpticalTracks = committed.OpticalTracks, AlbumSourceCheckEdit = null }) &&
            committed.Queue.SequenceEqual(checkpoint.Queue) && committed.RetainedManualQueue.SequenceEqual(checkpoint.RetainedManualQueue) &&
            committed.OpticalTracks.SequenceEqual(checkpoint.OpticalTracks) &&
            committed.UncheckedAlbumMembers.SequenceEqual(checkpoint.UncheckedAlbumMembers) &&
            committed.UncheckedOpticalEntries.SequenceEqual(checkpoint.UncheckedOpticalEntries);
    }

    private Outcome<PlaybackCheckpoint> SaveCheckpoint(PlaybackCheckpoint proposed, long expectedRevision)
    {
        proposed = BindPlaylistCatalog(proposed);
        if (proposed.SessionId == Guid.Empty || expectedRevision < 0 || expectedRevision == long.MaxValue ||
            proposed.CheckpointRevision != expectedRevision + 1 || proposed.QueueRevision < 0 ||
            proposed.Position < TimeSpan.Zero || (proposed.ActiveEntryId is null && proposed.Position != TimeSpan.Zero) ||
            !Enum.IsDefined(proposed.Repeat) || !ValidQueue(proposed.Queue, proposed.ActiveEntryId) || !ValidActivePlay(proposed) ||
            !ValidQueue(proposed.RetainedManualQueue, null) || !ValidAlbumQueue(proposed) || !ValidOpticalQueue(proposed) ||
            !ValidQueueCatalog(proposed.PlaylistBacking) || !ValidAlbumSourceCheck(proposed) ||
            proposed.ManualCatalog is { } owner && (owner.LibraryId == Guid.Empty || owner.LocalCatalogId == Guid.Empty))
            return new Outcome<PlaybackCheckpoint>.Invalid([new("invalid-playback-checkpoint")]);

        var sessions = database.GetCollection<BsonDocument>("playback_sessions");
        var existing = sessions.FindById(proposed.SessionId);
        if (existing is not null && !ValidCheckpointSource(existing))
            return new Outcome<PlaybackCheckpoint>.Invalid([new("invalid-playback-checkpoint")]);
        var current = existing is null ? null : ReadCheckpoint(existing);
        if ((current?.CheckpointRevision ?? 0) != expectedRevision)
        {
            if (proposed.AlbumSourceCheckEdit is { } retry && IsCommittedPlaybackCheckpoint(proposed) &&
                ReadAlbumSourceChoices(FindAlbumSourceChecks(retry.Source)).TryGetValue(retry.ChoiceKey, out var saved) && saved == retry.IsChecked)
                return new Outcome<PlaybackCheckpoint>.Success(proposed);
            return new Outcome<PlaybackCheckpoint>.Conflict("stale-playback-checkpoint", current?.CheckpointRevision ?? 0);
        }
        if (current is not null && (proposed.QueueRevision < current.QueueRevision ||
            (proposed.QueueRevision == current.QueueRevision && (!current.Queue.SequenceEqual(proposed.Queue) ||
                !current.RetainedManualQueue.SequenceEqual(proposed.RetainedManualQueue) || current.NativeAlbum != proposed.NativeAlbum ||
                current.ManualCatalog is not null && current.ManualCatalog != proposed.ManualCatalog ||
                !current.OpticalTracks.SequenceEqual(proposed.OpticalTracks) ||
                !current.UncheckedAlbumMembers.SequenceEqual(proposed.UncheckedAlbumMembers) ||
                !string.Equals(current.OpticalLayoutDigest, proposed.OpticalLayoutDigest, StringComparison.Ordinal) ||
                !current.UncheckedOpticalEntries.SequenceEqual(proposed.UncheckedOpticalEntries)))))
            return new Outcome<PlaybackCheckpoint>.Conflict("stale-playback-queue", current.QueueRevision);

        if (proposed.AlbumSourceCheckEdit is { } edit)
            SaveAlbumSourceCheck(edit);
        sessions.Upsert(WriteCheckpoint(proposed));
        return new Outcome<PlaybackCheckpoint>.Success(proposed);
    }

    private static bool ValidQueue(ImmutableArray<QueueEntry> items, Guid? active)
    {
        if (items.IsDefault)
            return false;
        var ids = new HashSet<Guid>();
        return items.All(entry => entry.TrackId != Guid.Empty && entry.EntryId != Guid.Empty && entry.AlbumContextId != Guid.Empty && ids.Add(entry.EntryId)) &&
            (active is null || ids.Contains(active.Value));
    }

    /// <summary>Verifies that the restorable play belongs to the exact active queue occurrence.</summary>
    private static bool ValidActivePlay(PlaybackCheckpoint proposed) => proposed.ActivePlay is not { } play ||
        play.PlayId != Guid.Empty && play.QueueEntryId is Guid entry && entry == proposed.ActiveEntryId &&
        proposed.Queue.Any(item => item.EntryId == entry && item.TrackId == play.TrackId);

    private static BsonDocument WriteCheckpoint(PlaybackCheckpoint checkpoint) => new()
    {
        ["_id"] = checkpoint.SessionId, ["CheckpointRevision"] = checkpoint.CheckpointRevision,
        ["QueueRevision"] = checkpoint.QueueRevision, ["PositionTicks"] = checkpoint.Position.Ticks,
        ["ActiveEntryId"] = checkpoint.ActiveEntryId is { } active ? active : BsonValue.Null,
        ["Shuffle"] = checkpoint.Shuffle, ["Repeat"] = checkpoint.Repeat.ToString(),
        ["WasPlaying"] = checkpoint.WasPlaying,
        ["Mode"] = IsManualCheckpoint(checkpoint) ? "Queue" : checkpoint.PlaylistBacking is null ? "Album" : "Playlist",
        ["Source"] = WriteCheckpointSource(checkpoint),
        ["LibraryId"] = CheckpointCatalog(checkpoint) is { } owner
            ? new BsonValue(owner.LibraryId) : BsonValue.Null,
        ["LocalCatalogId"] = CheckpointCatalog(checkpoint) is { } catalog
            ? new BsonValue(catalog.LocalCatalogId) : BsonValue.Null,
        ["RetainedManualCatalog"] = !IsManualCheckpoint(checkpoint) && checkpoint.ManualCatalog is { } retained
            ? new BsonDocument { ["LibraryId"] = retained.LibraryId, ["LocalCatalogId"] = retained.LocalCatalogId } : BsonValue.Null,
        ["ActivePlay"] = checkpoint.ActivePlay is { } play ? new BsonDocument { ["PlayId"] = play.PlayId, ["TrackId"] = play.TrackId,
            ["QueueEntryId"] = play.QueueEntryId!.Value } : BsonValue.Null,
        ["PlaylistBacking"] = checkpoint.PlaylistBacking is { } backing ? WriteQueueBinding(backing) : BsonValue.Null,
        ["Queue"] = new BsonArray(checkpoint.Queue.Select((entry, index) => (BsonValue)(checkpoint.OpticalLayoutDigest is { } disc
            ? WriteOpticalPlaybackQueueEntry(entry, disc, checkpoint.OpticalTracks[index].Number)
            : WritePlaybackQueueEntry(entry, IsManualCheckpoint(checkpoint))))),
        ["RetainedManualQueue"] = new BsonArray(checkpoint.RetainedManualQueue.Select(entry => (BsonValue)WritePlaybackQueueEntry(entry, true))),
        ["UncheckedOpticalEntries"] = new BsonArray(checkpoint.UncheckedOpticalEntries.Select(entry => new BsonValue(entry))),
        ["UncheckedAlbumMembers"] = new BsonArray(checkpoint.UncheckedAlbumMembers.Select(member => (BsonValue)new BsonDocument
        {
            ["LibraryId"] = member.LibraryId, ["AlbumId"] = member.AlbumId, ["MemberId"] = member.MemberId
        }))
    };

    /// <summary>Writes the discriminated source for the active checkpoint queue.</summary>
    /// <remarks>2026-12-29: Bind successor source identity for TR-RECORDS-ARCH-001#ac-litedb-c4-entities.</remarks>
    private static BsonDocument WriteCheckpointSource(PlaybackCheckpoint checkpoint) => checkpoint switch
    {
        { NativeAlbum: { } album } => new()
        {
            ["Kind"] = "NativeAlbum", ["StableAlbumId"] = album.AlbumId, ["Title"] = album.Title,
            ["AgreementId"] = album.DirectCatalog is { } direct ? direct.AgreementId : BsonValue.Null
        },
        { OpticalLayoutDigest: { } layout } => new() { ["Kind"] = "AudioDisc", ["DiscLayoutDigest"] = layout },
        { PlaylistBacking: { } list } => new() { ["Kind"] = "SavedPlaylist", ["PlaylistId"] = list.Version.PlaylistId },
        _ => new() { ["Kind"] = "ManualSession", ["SessionId"] = checkpoint.SessionId }
    };

    /// <summary>Returns the captured owner of the active native-backed source.</summary>
    /// <remarks>2026-12-29: Preserve the native pair and keep optical identity independent under FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
    private static RecordingCatalogScope? CheckpointCatalog(PlaybackCheckpoint checkpoint) =>
        checkpoint.NativeAlbum is { } album ? album.Catalog :
        checkpoint.PlaylistBacking is { } list ? list.NativeCatalog :
        IsManualCheckpoint(checkpoint) ? checkpoint.ManualCatalog : null;

    /// <summary>Uses the selected Direct agreement's recorded native binding when writing its playlist checkpoint.</summary>
    /// <remarks>2026-12-29: Save only the exact admitted native owner for TR-RECORDS-ARCH-001#ac-litedb-c4-entities.</remarks>
    private PlaybackCheckpoint BindPlaylistCatalog(PlaybackCheckpoint checkpoint)
    {
        if (checkpoint.PlaylistBacking is not { NativeCatalog: null } playlist)
            return checkpoint;
        if (playlist.RegisteredCatalog is { } registered)
            return checkpoint with { PlaylistBacking = playlist with { NativeCatalog = new(registered.LibraryId, registered.LocalCatalogId) } };
        if (playlist.DirectCatalog is { } target && ActiveDraftCatalog(database, target.AgreementId) is { } owner &&
            owner.LocalCatalogId == target.LocalCatalogId)
            return checkpoint with { PlaylistBacking = playlist with { NativeCatalog = new(owner.LibraryId, owner.LocalCatalogId) } };
        return checkpoint;
    }

    private static BsonDocument WriteQueueBinding(PlaylistQueueBinding backing)
    {
        var row = new BsonDocument
        {
            ["PlaylistId"] = backing.Version.PlaylistId, ["Revision"] = backing.Version.Revision, ["Name"] = backing.Name,
            ["DirectCatalog"] = backing.DirectCatalog is { } direct ? new BsonDocument
                { ["AgreementId"] = direct.AgreementId, ["LocalCatalogId"] = direct.LocalCatalogId } : BsonValue.Null,
            ["LastSave"] = WriteOperationKey(backing.LastSave),
            ["StagedSave"] = backing.StagedSave is { } staged ? new BsonDocument
            {
                ["OperationId"] = staged.OperationId, ["BatchId"] = staged.Version.BatchId,
                ["Revision"] = staged.Version.Revision, ["Position"] = staged.Position
            } : BsonValue.Null
        };
        if (backing.RegisteredCatalog is { } scope)
            row["RegisteredPlaylistScope"] = WriteRegisteredPlaylistScope(scope);
        return row;
    }

    private static PlaybackCheckpoint ReadCheckpoint(BsonDocument row) => new(
        row["_id"].AsGuid, row["CheckpointRevision"].IsNumber ? row["CheckpointRevision"].AsInt64 : 0,
        row["QueueRevision"].AsInt64,
        ReadCheckpointQueue(row),
        row["ActiveEntryId"].IsGuid ? row["ActiveEntryId"].AsGuid : null, TimeSpan.FromTicks(row["PositionTicks"].AsInt64),
        row["Shuffle"].IsBoolean && row["Shuffle"].AsBoolean,
        row["Repeat"].IsString ? Enum.Parse<RepeatMode>(row["Repeat"].AsString) : RepeatMode.Off,
        row["PlaylistBacking"].IsDocument ? ReadQueueBinding(row["PlaylistBacking"].AsDocument) with { NativeCatalog = ReadCatalogPair(row) } : null,
        row["ActivePlay"].IsDocument ? ReadActivePlay(row["ActivePlay"].AsDocument) : null,
        row["WasPlaying"].IsBoolean && row["WasPlaying"].AsBoolean)
    {
        ManualCatalog = ReadManualCatalog(row),
        ManualCatalogUnresolved = ReadManualCatalog(row) is null && HasManualCatalogMarker(row),
        RetainedManualQueue = row["RetainedManualQueue"].IsArray ? [.. row["RetainedManualQueue"].AsArray.Select(ReadPlaybackQueueEntry)] : [],
        NativeAlbum = ReadCheckpointAlbum(row),
        OpticalLayoutDigest = ReadOpticalLayout(row),
        OpticalTracks = !row["Source"].IsDocument || row["Source"].AsDocument["Kind"].AsString != "AudioDisc" ? [] :
            [.. row["Queue"].AsArray.Select(entry => new OpticalQueueTrack(entry.AsDocument["EntryId"].AsGuid,
                entry.AsDocument["AudioDisc"].AsDocument["TrackNumber"].AsInt32))],
        UncheckedOpticalEntries = ReadUncheckedOpticalEntries(row),
        UncheckedAlbumMembers = ReadUncheckedAlbumMembers(row)
    };

    /// <summary>Identifies checkpoints whose active rows are Manual rather than retained beneath a different source.</summary>
    /// <remarks>2026-12-29: Keep native ownership separate from the optical source for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
    private static bool IsManualCheckpoint(PlaybackCheckpoint checkpoint) =>
        checkpoint.PlaylistBacking is null && checkpoint.NativeAlbum is null && checkpoint.OpticalLayoutDigest is null;

    /// <summary>Reads the Manual binding pair while keeping active optical and retained native identities separate.</summary>
    /// <remarks>2026-12-29: Read exactly the persisted owner for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
    private static RecordingCatalogScope? ReadManualCatalog(BsonDocument row)
    {
        if (row["RetainedManualCatalog"].IsDocument)
            return ReadCatalogPair(row["RetainedManualCatalog"].AsDocument);
        return IsManualCheckpointRow(row) ? ReadCatalogPair(row) : null;
    }

    /// <summary>Reads a complete BSON library and catalog pair.</summary>
    /// <remarks>2026-12-29: Reject incomplete ownership in TR-RECORDS-ARCH-001#ac-litedb-c4-entities.</remarks>
    private static RecordingCatalogScope? ReadCatalogPair(BsonDocument binding) =>
        binding["LibraryId"].IsGuid && binding["LocalCatalogId"].IsGuid &&
            binding["LibraryId"].AsGuid != Guid.Empty && binding["LocalCatalogId"].AsGuid != Guid.Empty
            ? new(binding["LibraryId"].AsGuid, binding["LocalCatalogId"].AsGuid) : null;

    /// <summary>Recognizes an active Manual source in a successor or older checkpoint.</summary>
    /// <remarks>2026-12-29: Separate the active and retained owner for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
    private static bool IsManualCheckpointRow(BsonDocument row) => row["Mode"].IsString
        ? string.Equals(row["Mode"].AsString, "Queue", StringComparison.Ordinal)
        : row["PlaylistBacking"].IsNull && row["NativeAlbum"].IsNull && row["OpticalLayoutDigest"].IsNull;

    /// <summary>Distinguishes malformed persisted identity from an older checkpoint with no native identity.</summary>
    /// <remarks>2026-12-29: Fail closed on incomplete owner pairs for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
    private static bool HasManualCatalogMarker(BsonDocument row) =>
        !row["RetainedManualCatalog"].IsNull ||
        IsManualCheckpointRow(row) && (!row["LibraryId"].IsNull || !row["LocalCatalogId"].IsNull);

    /// <summary>Resolves an older Manual checkpoint only through its original immutable profile binding.</summary>
    /// <remarks>2026-12-29: Preserve unresolved legacy checkpoints without assuming the current owner for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
    private PlaybackCheckpoint ResolveLegacyManualCatalog(PlaybackCheckpoint checkpoint)
    {
        var bindings = database.GetCollection<BsonDocument>(NativeLibraryBindings);
        var original = bindings.FindById(checkpoint.SessionId);
        if (original is not null && ReadNativeBinding(original) is { } binding)
            return checkpoint with { ManualCatalog = new(binding.LibraryId, binding.LocalCatalogId) };
        return bindings.Exists(Query.All()) ? checkpoint with { ManualCatalogUnresolved = true } : checkpoint;
    }

    /// <summary>Validates mode, source identity and optical occurrence shape before reading successor checkpoints.</summary>
    /// <remarks>2026-12-29: Keep canonical and legacy reads distinct for TR-RECORDS-ARCH-001#ac-litedb-c4-entities.</remarks>
    private static bool ValidCheckpointSource(BsonDocument row)
    {
        if (row["Mode"].IsNull && row["Source"].IsNull)
            return true;
        if (!row["Mode"].IsString || !row["Source"].IsDocument || !row["Queue"].IsArray)
            return false;
        var source = row["Source"].AsDocument;
        if (!source["Kind"].IsString ||
            (row["LibraryId"].IsNull != row["LocalCatalogId"].IsNull) &&
            !string.Equals(source["Kind"].AsString, "ManualSession", StringComparison.Ordinal))
            return false;
        return (row["Mode"].AsString, source["Kind"].AsString) switch
        {
            ("Queue", "ManualSession") => source["SessionId"].IsGuid && source["SessionId"] == row["_id"] &&
                row["PlaylistBacking"].IsNull && ValidNativeRows(row),
            ("Playlist", "SavedPlaylist") => source["PlaylistId"].IsGuid && row["PlaylistBacking"].IsDocument &&
                source["PlaylistId"] == row["PlaylistBacking"].AsDocument["PlaylistId"] && ValidNativeRows(row),
            ("Album", "NativeAlbum") => source["StableAlbumId"].IsGuid && source["Title"].IsString &&
                ReadCatalogPair(row) is not null && row["PlaylistBacking"].IsNull && ValidNativeRows(row),
            ("Album", "AudioDisc") => source["DiscLayoutDigest"].IsString && row["PlaylistBacking"].IsNull &&
                row["LibraryId"].IsNull && row["LocalCatalogId"].IsNull && row["Queue"].AsArray.All(item =>
                    item.IsDocument && item.AsDocument["EntryId"].IsGuid && item.AsDocument["TrackId"].IsNull &&
                    item.AsDocument["AudioDisc"].IsDocument && item.AsDocument["AudioDisc"].AsDocument is { } optical &&
                    optical["DiscLayoutDigest"] == source["DiscLayoutDigest"] && optical["TrackNumber"].IsInt32 && optical["TrackNumber"].AsInt32 > 0),
            _ => false
        };

        static bool ValidNativeRows(BsonDocument document) => document["Queue"].AsArray.All(item =>
            item.IsDocument && item.AsDocument["EntryId"].IsGuid && item.AsDocument["TrackId"].IsGuid && item.AsDocument["AudioDisc"].IsNull);
    }

    /// <summary>Reads the active native album from the successor discriminator or the legacy record.</summary>
    /// <remarks>2026-12-29: Preserve native album ownership under TR-RECORDS-ARCH-001#ac-litedb-c4-entities.</remarks>
    private static NativeAlbumQueueIdentity? ReadCheckpointAlbum(BsonDocument row)
    {
        if (row["Source"].IsDocument && row["Source"].AsDocument is { } source && source["Kind"].AsString == "NativeAlbum" &&
            ReadCatalogPair(row) is { } catalog)
            return new(catalog, source["StableAlbumId"].AsGuid, source["Title"].AsString,
                source["AgreementId"].IsGuid ? new(source["AgreementId"].AsGuid, catalog.LocalCatalogId) : null);
        return row["NativeAlbum"].IsDocument ? ReadNativeAlbum(row["NativeAlbum"].AsDocument) : null;
    }

    /// <summary>Reads the disc identity without consulting any catalog owner.</summary>
    /// <remarks>2026-12-29: Support prior optical checkpoints for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
    private static string? ReadOpticalLayout(BsonDocument row) =>
        row["Source"].IsDocument && row["Source"].AsDocument["DiscLayoutDigest"].IsString
            ? row["Source"].AsDocument["DiscLayoutDigest"].AsString
            : row["OpticalLayoutDigest"].IsString ? row["OpticalLayoutDigest"].AsString : null;

    /// <summary>Reopens ordered recording references with default or source-owned eligibility.</summary>
    /// <remarks>2026-12-29: Only Manual rows carry a stored checkbox marker under FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
    private static ImmutableArray<QueueEntry> ReadCheckpointQueue(BsonDocument row)
    {
        var entries = row["Queue"].AsArray.Select(ReadPlaybackQueueEntry);
        if (!row["Mode"].IsString)
            return [.. entries];
        if (ReadOpticalLayout(row) is not null)
        {
            var uncheckedEntries = ReadUncheckedOpticalEntries(row);
            return [.. entries.Select(entry => entry with { IsChecked = !uncheckedEntries.Contains(entry.EntryId) })];
        }
        if (ReadCheckpointAlbum(row) is { } album)
        {
            var uncheckedMembers = ReadUncheckedAlbumMembers(row);
            return [.. entries.Select(entry => entry with { IsChecked = !uncheckedMembers.Contains(
                new(album.Catalog.LibraryId, album.AlbumId, entry.EntryId)) })];
        }
        return string.Equals(row["Mode"].AsString, "Playlist", StringComparison.Ordinal)
            ? [.. entries.Select(entry => entry with { IsChecked = true })] : [.. entries];
    }

    /// <summary>Reads the compatibility snapshots of previously confirmed source choices.</summary>
    private static ImmutableArray<Guid> ReadUncheckedOpticalEntries(BsonDocument row) =>
        row["UncheckedOpticalEntries"].IsArray ? [.. row["UncheckedOpticalEntries"].AsArray.Select(entry => entry.AsGuid)] : [];

    /// <summary>Reads the compatibility snapshot for native album choices.</summary>
    private static ImmutableArray<UncheckedAlbumMember> ReadUncheckedAlbumMembers(BsonDocument row) =>
        row["UncheckedAlbumMembers"].IsArray ? [.. row["UncheckedAlbumMembers"].AsArray.Select(member =>
            new UncheckedAlbumMember(member.AsDocument["LibraryId"].AsGuid, member.AsDocument["AlbumId"].AsGuid, member.AsDocument["MemberId"].AsGuid))] : [];

    /// <summary>Verifies that optical checkpoints own their playback checks independently of saved playlists and catalog albums.</summary>
    /// <remarks>2026-12-29: Validate persisted disc checks for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
    private static bool ValidOpticalQueue(PlaybackCheckpoint checkpoint)
    {
        var uncheckedEntries = checkpoint.UncheckedOpticalEntries;
        if (uncheckedEntries.IsDefault || uncheckedEntries.Contains(Guid.Empty) || uncheckedEntries.Distinct().Count() != uncheckedEntries.Length)
            return false;
        return checkpoint.OpticalLayoutDigest is not { } disc ||
            disc.Length == 64 && disc.All(char.IsAsciiHexDigitUpper) && checkpoint.PlaylistBacking is null && checkpoint.NativeAlbum is null &&
            !checkpoint.OpticalTracks.IsDefault && checkpoint.OpticalTracks.Select(track => track.EntryId).SequenceEqual(checkpoint.Queue.Select(entry => entry.EntryId)) &&
            checkpoint.OpticalTracks.All(track => track.Number > 0) && checkpoint.OpticalTracks.Select(track => track.Number).Distinct().Count() == checkpoint.OpticalTracks.Length &&
            checkpoint.Queue.All(entry => entry.EntryId == entry.TrackId && entry.AlbumContextId is null &&
                entry.IsChecked != uncheckedEntries.Contains(entry.EntryId));
    }

    /// <summary>Persists an occurrence's unchecked marker in the playback checkpoint only.</summary>
    /// <remarks>2026-12-29: Keep saved playlist records independent of playback checks for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
    private static BsonDocument WritePlaybackQueueEntry(QueueEntry entry, bool manual)
    {
        var row = WritePlaylistOccurrence(entry.EntryId, entry.TrackId, entry.AlbumContextId);
        if (manual && !entry.IsChecked)
            row["ManualChecked"] = false;
        return row;
    }

    /// <summary>Reads an exact checkpoint occurrence, treating legacy entries as checked.</summary>
    /// <remarks>2026-12-29: Reopen old checkpoints and retain explicit unchecked entries for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
    private static QueueEntry ReadPlaybackQueueEntry(BsonValue row)
    {
        if (row.AsDocument["AudioDisc"].IsDocument)
        {
            var entryId = row.AsDocument["EntryId"].AsGuid;
            return new(entryId, entryId);
        }
        var entry = ReadPlaylistOccurrence(row);
        var marker = row.AsDocument["ManualChecked"].IsBoolean ? row.AsDocument["ManualChecked"] : row.AsDocument["IsChecked"];
        return new(entry.EntryId, entry.TrackId, entry.AlbumContextId) { IsChecked = !marker.IsBoolean || marker.AsBoolean };
    }

    /// <summary>Checks that persisted native album identity and occurrence keys agree with the queue.</summary>
    /// <remarks>2026-12-29: Reject ambiguous album checkpoint state for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
    private static bool ValidAlbumQueue(PlaybackCheckpoint checkpoint)
    {
        var members = checkpoint.UncheckedAlbumMembers;
        if (members.IsDefault || members.Any(member => member.LibraryId == Guid.Empty || member.AlbumId == Guid.Empty || member.MemberId == Guid.Empty) ||
            members.Distinct().Count() != members.Length)
            return false;
        if (checkpoint.NativeAlbum is not { } album)
            return true;
        return checkpoint.PlaylistBacking is null && album.Catalog.LibraryId != Guid.Empty && album.Catalog.LocalCatalogId != Guid.Empty &&
            album.AlbumId != Guid.Empty && !string.IsNullOrWhiteSpace(album.Title) &&
            (album.DirectCatalog is not { } direct || direct.AgreementId != Guid.Empty && direct.LocalCatalogId == album.Catalog.LocalCatalogId) &&
            checkpoint.Queue.All(entry => entry.AlbumContextId == album.AlbumId &&
                entry.IsChecked != members.Contains(new(album.Catalog.LibraryId, album.AlbumId, entry.EntryId)));
    }

    /// <summary>Writes a disc track reference without persisting the synthetic in-memory track ID.</summary>
    /// <remarks>2026-12-29: Store layout identity and physical track number for TR-RECORDS-ARCH-001#ac-litedb-c4-entities.</remarks>
    private static BsonDocument WriteOpticalPlaybackQueueEntry(QueueEntry entry, string layout, int trackNumber) => new()
    {
        ["EntryId"] = entry.EntryId, ["AudioDisc"] = new BsonDocument { ["DiscLayoutDigest"] = layout, ["TrackNumber"] = trackNumber }
    };

    /// <summary>Reads the active album identity without deriving catalog or album identifiers.</summary>
    /// <remarks>2026-12-29: Restore explicit scope for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
    private static NativeAlbumQueueIdentity ReadNativeAlbum(BsonDocument row) => new(
        new(row["LibraryId"].AsGuid, row["CatalogId"].AsGuid), row["AlbumId"].AsGuid, row["Title"].AsString,
        row["AgreementId"].IsGuid ? new(row["AgreementId"].AsGuid, row["CatalogId"].AsGuid) : null);

    private static PlaybackPlayOccurrence ReadActivePlay(BsonDocument row) => new(row["PlayId"].AsGuid, row["TrackId"].AsGuid, row["QueueEntryId"].AsGuid);

    private static PlaylistQueueBinding ReadQueueBinding(BsonDocument backing) =>
        new(new(backing["PlaylistId"].AsGuid, backing["Revision"].AsInt64), backing["Name"].AsString, ReadOperationKey(backing["LastSave"]),
            backing["StagedSave"].IsDocument ? ReadQueueBatchSave(backing["StagedSave"].AsDocument) : null)
            { DirectCatalog = ReadQueueCatalog(backing["DirectCatalog"]), RegisteredCatalog = ReadRegisteredPlaylistScope(backing["RegisteredPlaylistScope"]) };

    /// <summary>Distinguishes older private checkpoints from an invalid shared catalog binding.</summary>
    /// <remarks>2026-11-30: Reject a malformed saved scope for TR-PEERSYNC-ARCH-001#ac-scoped-effects.</remarks>
    private static DirectPeerCatalogTarget? ReadQueueCatalog(BsonValue value) => value.IsNull ? null :
        value.IsDocument && value.AsDocument["AgreementId"].IsGuid && value.AsDocument["LocalCatalogId"].IsGuid
            ? new(value.AsDocument["AgreementId"].AsGuid, value.AsDocument["LocalCatalogId"].AsGuid) : new(Guid.Empty, Guid.Empty);

    private static bool ValidQueueCatalog(PlaylistQueueBinding? backing) => backing?.DirectCatalog is { } direct
        ? backing.RegisteredCatalog is null && direct.AgreementId != Guid.Empty && direct.LocalCatalogId != Guid.Empty
        : backing?.RegisteredCatalog is not { } registered || registered.IsValid();

    private static LibraryBatchStageReceipt ReadQueueBatchSave(BsonDocument row) =>
        new(row["OperationId"].AsGuid, new(row["BatchId"].AsGuid, row["Revision"].AsInt64), row["Position"].AsInt32);
}
