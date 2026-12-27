using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Persists playback profiles and native track and album preferences on the desktop database lane.</summary>
/// <remarks>2026-12-27: Bind the local playback entity shapes for TR-RECORDS-ARCH-001#ac-litedb-c4-entities and TR-PLAYBACKPROFILE-ARCH-001#ac-contract.</remarks>
public sealed partial class LiteDbDesktopPlaylistStore : INativePlaybackPolicyStore
{
    private const string PlaybackPolicyTable = "playback_policy";
    private const string PlaybackProfileTable = "playback_profiles";
    private const string TrackPlaybackTable = "track_playback_options";
    private const string AlbumPlaybackTable = "album_playback_options";

    /// <inheritdoc />
    Task<Outcome<NativePlaybackPolicy>> INativePlaybackPolicyStore.ReadPolicyAsync(CancellationToken token) =>
        OnLaneAsync(() => DecodePlaybackPolicy(database.GetCollection<BsonDocument>(PlaybackPolicyTable).FindById("local")), token);

    /// <inheritdoc />
    Task<Outcome<NativePlaybackPolicy>> INativePlaybackPolicyStore.SavePolicyAsync(NativePlaybackPolicy original,
        NativePlaybackPolicy proposed, CancellationToken token) => OnLaneAsync(() => Transact<NativePlaybackPolicy>(() =>
    {
        if (!double.IsFinite(proposed.TargetLufs) || proposed.OrderedGenreMappings.IsDefault ||
            proposed.OrderedGenreMappings.Any(x => string.IsNullOrWhiteSpace(x.Genre) || x.ProfileId == Guid.Empty))
            return PlaybackInvalid<NativePlaybackPolicy>("invalid-playback-policy");

        var mappings = proposed.OrderedGenreMappings.Select(x => x with { Genre = NativePlaybackPolicy.NormalizeGenre(x.Genre) })
            .DistinctBy(x => x.Genre, StringComparer.Ordinal).ToImmutableArray();
        var profiles = database.GetCollection<BsonDocument>(PlaybackProfileTable);
        if (mappings.Any(x => profiles.FindById(x.ProfileId) is null))
            return PlaybackInvalid<NativePlaybackPolicy>("playback-profile-not-found");

        var table = database.GetCollection<BsonDocument>(PlaybackPolicyTable);
        var read = DecodePlaybackPolicy(table.FindById("local"));
        if (read is not Outcome<NativePlaybackPolicy>.Success { Value: var current })
            return read;
        if (original.OrderedGenreMappings.IsDefault || current.TargetRevision != original.TargetRevision ||
            current.GenreRevision != original.GenreRevision || current.LoudnessEnabled != original.LoudnessEnabled ||
            current.GenreEqEnabled != original.GenreEqEnabled || current.TargetLufs != original.TargetLufs ||
            !current.OrderedGenreMappings.SequenceEqual(original.OrderedGenreMappings))
            return new Outcome<NativePlaybackPolicy>.Conflict("stale-playback-policy", null);

        var sameTarget = current.TargetLufs == proposed.TargetLufs;
        var sameGenre = current.GenreEqEnabled == proposed.GenreEqEnabled && current.OrderedGenreMappings.SequenceEqual(mappings);
        if (sameTarget && sameGenre && current.LoudnessEnabled == proposed.LoudnessEnabled)
            return read;

        var next = new NativePlaybackPolicy(proposed.LoudnessEnabled, proposed.TargetLufs,
            sameTarget ? current.TargetRevision : checked(current.TargetRevision + 1),
            proposed.GenreEqEnabled, sameGenre ? current.GenreRevision : checked(current.GenreRevision + 1), mappings);
        table.Upsert(new BsonDocument
        {
            ["_id"] = "local",
            ["LoudnessEnabled"] = next.LoudnessEnabled,
            ["TargetLufs"] = next.TargetLufs,
            ["TargetRevision"] = next.TargetRevision,
            ["GenreEqEnabled"] = next.GenreEqEnabled,
            ["GenreRevision"] = next.GenreRevision,
            ["OrderedGenreMappings"] = new BsonArray(next.OrderedGenreMappings.Select(x => (BsonValue)new BsonDocument
            {
                ["Genre"] = x.Genre,
                ["ProfileId"] = x.ProfileId
            }))
        });
        return new Outcome<NativePlaybackPolicy>.Success(next);
    }, token), token);

    /// <inheritdoc />
    Task<Outcome<ImmutableArray<NativePlaybackProfile>>> INativePlaybackPolicyStore.ListProfilesAsync(CancellationToken token) =>
        OnLaneAsync(() =>
        {
            var profiles = ImmutableArray.CreateBuilder<NativePlaybackProfile>();
            foreach (var row in database.GetCollection<BsonDocument>(PlaybackProfileTable).FindAll())
            {
                if (!row["_id"].IsGuid || DecodePlaybackProfile(row["_id"].AsGuid, row) is not Outcome<NativePlaybackProfile?>.Success
                    { Value: { } profile })
                    return PlaybackUnavailable<ImmutableArray<NativePlaybackProfile>>();
                profiles.Add(profile);
            }
            return new Outcome<ImmutableArray<NativePlaybackProfile>>.Success([.. profiles.OrderBy(profile => profile.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(profile => profile.ProfileId)]);
        }, token);

    /// <inheritdoc />
    Task<Outcome<NativePlaybackProfile?>> INativePlaybackPolicyStore.ReadProfileAsync(Guid profileId, CancellationToken token) =>
        OnLaneAsync(() => profileId == Guid.Empty ? PlaybackInvalid<NativePlaybackProfile?>("invalid-playback-profile-id") :
            DecodePlaybackProfile(profileId, database.GetCollection<BsonDocument>(PlaybackProfileTable).FindById(profileId)), token);

    /// <inheritdoc />
    Task<Outcome<NativePlaybackProfile>> INativePlaybackPolicyStore.SaveProfileAsync(NativePlaybackProfile proposed, CancellationToken token) =>
        OnLaneAsync(() => Transact<NativePlaybackProfile>(() =>
        {
            if (!ValidPlaybackProfile(proposed) || proposed.Kind != PlaybackProfileKind.Custom)
                return PlaybackInvalid<NativePlaybackProfile>("invalid-playback-profile");
            var table = database.GetCollection<BsonDocument>(PlaybackProfileTable);
            var read = DecodePlaybackProfile(proposed.ProfileId, table.FindById(proposed.ProfileId));
            if (read is not Outcome<NativePlaybackProfile?>.Success { Value: var current })
                return PlaybackUnavailable<NativePlaybackProfile>();
            var revision = current?.Revision ?? 0;
            if (proposed.Revision != revision)
                return new Outcome<NativePlaybackProfile>.Conflict("stale-playback-profile", revision);
            if (current is not null && current.Kind == proposed.Kind && string.Equals(current.Name, proposed.Name.Trim(), StringComparison.Ordinal) &&
                current.PreampDb == proposed.PreampDb && current.Gains.SequenceEqual(proposed.Gains))
                return new Outcome<NativePlaybackProfile>.Success(current);
            if (current is { Kind: PlaybackProfileKind.BuiltIn })
                return PlaybackInvalid<NativePlaybackProfile>("immutable-playback-profile-kind");

            var next = proposed with { Revision = checked(revision + 1), Name = proposed.Name.Trim() };
            table.Upsert(EncodePlaybackProfile(next));
            return new Outcome<NativePlaybackProfile>.Success(next);
        }, token), token);

    /// <inheritdoc />
    Task<Outcome<NativeTrackPlaybackOptions>> INativePlaybackPolicyStore.ReadTrackAsync(Guid libraryId, Guid stableTrackId,
        CancellationToken token) => OnLaneAsync(() => ValidPlaybackKey(libraryId, stableTrackId) ?
            DecodeTrackPlayback(libraryId, stableTrackId, database.GetCollection<BsonDocument>(TrackPlaybackTable)
                .FindById(PlaybackOptionId(libraryId, "StableTrackId", stableTrackId))) :
            PlaybackInvalid<NativeTrackPlaybackOptions>("invalid-track-playback-key"), token);

    /// <inheritdoc />
    Task<Outcome<NativeTrackPlaybackOptions>> INativePlaybackPolicyStore.SaveTrackAsync(NativeTrackPlaybackOptions proposed,
        CancellationToken token) => OnLaneAsync(() => Transact<NativeTrackPlaybackOptions>(() =>
    {
        if (!ValidPlaybackKey(proposed.LibraryId, proposed.StableTrackId) || !ValidTrackPlayback(proposed) || !PlaybackProfileExists(proposed.EqProfileId))
            return PlaybackInvalid<NativeTrackPlaybackOptions>("invalid-track-playback-options");
        var table = database.GetCollection<BsonDocument>(TrackPlaybackTable);
        var id = PlaybackOptionId(proposed.LibraryId, "StableTrackId", proposed.StableTrackId);
        var row = table.FindById(id);
        var read = DecodeTrackPlayback(proposed.LibraryId, proposed.StableTrackId, row);
        if (read is not Outcome<NativeTrackPlaybackOptions>.Success { Value: var current })
            return read;
        if (current.Revision != proposed.Revision)
            return new Outcome<NativeTrackPlaybackOptions>.Conflict("stale-track-playback-options", current.Revision);
        if (current == proposed)
            return read;

        var next = proposed with { Revision = checked(current.Revision + 1) };
        row ??= new BsonDocument { ["_id"] = id, ["LibraryId"] = next.LibraryId, ["StableTrackId"] = next.StableTrackId };
        row["Revision"] = next.Revision;
        row["IntegratedLufs"] = next.IntegratedLufs is { } lufs ? new BsonValue(lufs) : BsonValue.Null;
        row["GainOffsetDb"] = next.GainOffsetDb is { } gain ? new BsonValue(gain) : BsonValue.Null;
        row["GainTargetRevision"] = next.GainTargetRevision is { } target ? new BsonValue(target) : BsonValue.Null;
        row["CrossfadeOffsetTicks"] = next.CrossfadeOffsetTicks is { } fade ? new BsonValue(fade) : BsonValue.Null;
        row["EqProfileId"] = next.EqProfileId is { } eq ? new BsonValue(eq) : BsonValue.Null;
        table.Upsert(row);
        return new Outcome<NativeTrackPlaybackOptions>.Success(next);
    }, token), token);

    /// <inheritdoc />
    Task<Outcome<NativeAlbumPlaybackOptions>> INativePlaybackPolicyStore.ReadAlbumAsync(Guid libraryId, Guid stableAlbumId,
        CancellationToken token) => OnLaneAsync(() => ValidPlaybackKey(libraryId, stableAlbumId) ?
            DecodeAlbumPlayback(libraryId, stableAlbumId, database.GetCollection<BsonDocument>(AlbumPlaybackTable)
                .FindById(PlaybackOptionId(libraryId, "StableAlbumId", stableAlbumId))) :
            PlaybackInvalid<NativeAlbumPlaybackOptions>("invalid-album-playback-key"), token);

    /// <inheritdoc />
    Task<Outcome<NativeAlbumPlaybackOptions>> INativePlaybackPolicyStore.SaveAlbumAsync(NativeAlbumPlaybackOptions proposed,
        CancellationToken token, NativeEntityKey? expectedAlbum) => OnLaneAsync(() => Transact<NativeAlbumPlaybackOptions>(() =>
    {
        if (!ValidPlaybackKey(proposed.LibraryId, proposed.StableAlbumId) || !PlaybackProfileExists(proposed.EqProfileId))
            return PlaybackInvalid<NativeAlbumPlaybackOptions>("invalid-album-playback-options");
        // 2026-12-27: Compare the native mapping inside the app preference transaction for FR-PLAYBACKPROFILE-001#ac-eq-profiles.
        if (expectedAlbum is { } expected &&
            !expected.Equals(ReadPlaybackNativeKey(new(proposed.LibraryId, expected.LocalCatalogId), NativeEntityKind.Album, proposed.StableAlbumId)))
            return new Outcome<NativeAlbumPlaybackOptions>.Conflict("native-album-owner-changed", null);
        var table = database.GetCollection<BsonDocument>(AlbumPlaybackTable);
        var id = PlaybackOptionId(proposed.LibraryId, "StableAlbumId", proposed.StableAlbumId);
        var row = table.FindById(id);
        var read = DecodeAlbumPlayback(proposed.LibraryId, proposed.StableAlbumId, row);
        if (read is not Outcome<NativeAlbumPlaybackOptions>.Success { Value: var current })
            return read;
        if (current.Revision != proposed.Revision)
            return new Outcome<NativeAlbumPlaybackOptions>.Conflict("stale-album-playback-options", current.Revision);
        if (current == proposed)
            return read;

        var next = proposed with { Revision = checked(current.Revision + 1) };
        row ??= new BsonDocument { ["_id"] = id, ["LibraryId"] = next.LibraryId, ["StableAlbumId"] = next.StableAlbumId };
        row["Revision"] = next.Revision;
        row["EqProfileId"] = next.EqProfileId is { } eq ? new BsonValue(eq) : BsonValue.Null;
        table.Upsert(row);
        return new Outcome<NativeAlbumPlaybackOptions>.Success(next);
    }, token), token);

    /// <summary>Seeds missing built-in presets in one transaction without overwriting stored profile identities.</summary>
    /// <remarks>2026-12-27: Reopen the same shipped genre mappings for FR-PLAYBACKPROFILE-001#ac-genre-eq.</remarks>
    private static void EnsureBuiltInPlaybackProfiles(ILiteDatabase db)
    {
        var table = db.GetCollection<BsonDocument>(PlaybackProfileTable);
        var missing = BuiltInPlaybackProfiles.All.Where(profile => table.FindById(profile.ProfileId) is null).ToArray();
        if (missing.Length == 0)
            return;
        if (!db.BeginTrans())
            throw new InvalidOperationException("A desktop transaction is already preparing playback profiles.");
        try
        {
            table.Insert(missing.Select(EncodePlaybackProfile));
            if (!db.Commit())
                throw new InvalidOperationException("LiteDB could not commit the built-in playback profiles.");
        }
        catch
        {
            db.Rollback();
            throw;
        }
    }

    /// <summary>Encodes either an immutable built-in or a listener-created EQ profile with its exact band order.</summary>
    private static BsonDocument EncodePlaybackProfile(NativePlaybackProfile profile) => new()
    {
        ["_id"] = profile.ProfileId,
        ["Revision"] = profile.Revision,
        ["Name"] = profile.Name,
        ["Gains"] = new BsonArray(profile.Gains.Select(x => (BsonValue)new BsonDocument
        {
            ["Frequency"] = x.Frequency,
            ["GainDb"] = x.GainDb
        })),
        ["PreampDb"] = profile.PreampDb,
        ["Kind"] = profile.Kind.ToString()
    };

    /// <summary>Reads the exact registered curve for an assignment, including a cleared assignment.</summary>
    private bool PlaybackProfileExists(Guid? id) => id is null || id != Guid.Empty &&
        database.GetCollection<BsonDocument>(PlaybackProfileTable).FindById(id.Value) is not null;

    /// <summary>Decodes the singleton policy and rejects invalid persisted field types or duplicate mappings.</summary>
    /// <remarks>2026-12-27: Treat missing genre priorities as empty for TEST-RECORDS-002#ac-task5-playback-mapper-parity and FR-PLAYBACKPROFILE-001#ac-genre-eq.</remarks>
    private static Outcome<NativePlaybackPolicy> DecodePlaybackPolicy(BsonDocument? row)
    {
        if (row is null)
            return new Outcome<NativePlaybackPolicy>.Success(NativePlaybackPolicy.Default);
        var genreMappings = row["OrderedGenreMappings"];
        if (!row["LoudnessEnabled"].IsBoolean || !row["TargetLufs"].IsDouble || !double.IsFinite(row["TargetLufs"].AsDouble) ||
            !row["TargetRevision"].IsInt64 || row["TargetRevision"].AsInt64 < 0 || !row["GenreEqEnabled"].IsBoolean ||
            !row["GenreRevision"].IsInt64 || row["GenreRevision"].AsInt64 < 0 ||
            (row.ContainsKey("OrderedGenreMappings") && !genreMappings.IsArray))
            return PlaybackUnavailable<NativePlaybackPolicy>();
        var values = genreMappings.IsArray ? genreMappings.AsArray : new BsonArray();
        var genres = new HashSet<string>(StringComparer.Ordinal);
        var mappings = ImmutableArray.CreateBuilder<PlaybackGenreMapping>(values.Count);
        foreach (var value in values)
        {
            if (!value.IsDocument || !value["Genre"].IsString || string.IsNullOrWhiteSpace(value["Genre"].AsString) ||
                !string.Equals(value["Genre"].AsString, NativePlaybackPolicy.NormalizeGenre(value["Genre"].AsString), StringComparison.Ordinal) ||
                !genres.Add(value["Genre"].AsString) || !value["ProfileId"].IsGuid || value["ProfileId"].AsGuid == Guid.Empty)
                return PlaybackUnavailable<NativePlaybackPolicy>();
            mappings.Add(new(value["Genre"].AsString, value["ProfileId"].AsGuid));
        }
        return new Outcome<NativePlaybackPolicy>.Success(new(row["LoudnessEnabled"].AsBoolean, row["TargetLufs"].AsDouble,
            row["TargetRevision"].AsInt64, row["GenreEqEnabled"].AsBoolean, row["GenreRevision"].AsInt64, mappings.MoveToImmutable()));
    }

    /// <summary>Reads the stored curve without substituting default EQ for damaged data.</summary>
    private static Outcome<NativePlaybackProfile?> DecodePlaybackProfile(Guid profileId, BsonDocument? row)
    {
        if (row is null)
            return new Outcome<NativePlaybackProfile?>.Success(null);
        if (!row["Gains"].IsArray || !row["Name"].IsString || !row["PreampDb"].IsDouble || !row["Revision"].IsInt64 ||
            row["Revision"].AsInt64 <= 0 || !row["Kind"].IsString || !Enum.TryParse<PlaybackProfileKind>(row["Kind"].AsString, out var kind))
            return PlaybackUnavailable<NativePlaybackProfile?>();
        var gains = ImmutableArray.CreateBuilder<PlaybackProfileBand>(row["Gains"].AsArray.Count);
        foreach (var band in row["Gains"].AsArray)
        {
            if (!band.IsDocument || !band["Frequency"].IsDouble || !band["GainDb"].IsDouble)
                return PlaybackUnavailable<NativePlaybackProfile?>();
            gains.Add(new(band["Frequency"].AsDouble, band["GainDb"].AsDouble));
        }
        var profile = new NativePlaybackProfile(profileId, row["Revision"].AsInt64, row["Name"].AsString, gains.MoveToImmutable(),
            row["PreampDb"].AsDouble, kind);
        return ValidPlaybackProfile(profile) ? new Outcome<NativePlaybackProfile?>.Success(profile) : PlaybackUnavailable<NativePlaybackProfile?>();
    }

    /// <summary>Verifies that the profile can be applied to the existing ten-band mixer.</summary>
    private static bool ValidPlaybackProfile(NativePlaybackProfile profile) => profile.ProfileId != Guid.Empty &&
        profile.Revision >= 0 && !string.IsNullOrWhiteSpace(profile.Name) && Enum.IsDefined(profile.Kind) &&
        double.IsFinite(profile.PreampDb) && !profile.Gains.IsDefault &&
        profile.Gains.Length == PlaybackMixSettings.Default.EqualizerBands.Length &&
        profile.Gains.All(band => double.IsFinite(band.Frequency) && band.Frequency > 0 && band.GainDb is >= -12 and <= 12) &&
        profile.Gains.Select(band => band.Frequency).SequenceEqual(BuiltInPlaybackProfiles.BandCenters);

    /// <summary>Decodes optional playback values while preserving the neutral defaults of a missing document.</summary>
    private static Outcome<NativeTrackPlaybackOptions> DecodeTrackPlayback(Guid libraryId, Guid track, BsonDocument? row)
    {
        if (row is null)
            return new Outcome<NativeTrackPlaybackOptions>.Success(new(libraryId, track, 0));
        if (!HasPlaybackKey(row, libraryId, "StableTrackId", track) ||
            !NullablePlaybackField(row["IntegratedLufs"], BsonType.Double) || !NullablePlaybackField(row["GainOffsetDb"], BsonType.Double) ||
            !NullablePlaybackField(row["GainTargetRevision"], BsonType.Int64) || !NullablePlaybackField(row["CrossfadeOffsetTicks"], BsonType.Int64))
            return PlaybackUnavailable<NativeTrackPlaybackOptions>();

        var options = new NativeTrackPlaybackOptions(libraryId, track, row["Revision"].AsInt64,
            row["IntegratedLufs"].IsDouble ? row["IntegratedLufs"].AsDouble : null,
            row["GainOffsetDb"].IsDouble ? row["GainOffsetDb"].AsDouble : null,
            row["GainTargetRevision"].IsInt64 ? row["GainTargetRevision"].AsInt64 : null,
            row["CrossfadeOffsetTicks"].IsInt64 ? row["CrossfadeOffsetTicks"].AsInt64 : null,
            row["EqProfileId"].IsGuid ? row["EqProfileId"].AsGuid : null);
        return ValidTrackPlayback(options) ? new Outcome<NativeTrackPlaybackOptions>.Success(options) : PlaybackUnavailable<NativeTrackPlaybackOptions>();
    }

    /// <summary>Decodes the retained album assignment or its unassigned default.</summary>
    private static Outcome<NativeAlbumPlaybackOptions> DecodeAlbumPlayback(Guid libraryId, Guid album, BsonDocument? row)
    {
        if (row is null)
            return new Outcome<NativeAlbumPlaybackOptions>.Success(new(libraryId, album, 0));
        return HasPlaybackKey(row, libraryId, "StableAlbumId", album)
            ? new Outcome<NativeAlbumPlaybackOptions>.Success(new(libraryId, album, row["Revision"].AsInt64,
                row["EqProfileId"].IsGuid ? row["EqProfileId"].AsGuid : null))
            : PlaybackUnavailable<NativeAlbumPlaybackOptions>();
    }

    /// <summary>Ensures optional measurements and target-revision pairs can be restored safely.</summary>
    private static bool ValidTrackPlayback(NativeTrackPlaybackOptions values) => values.Revision >= 0 &&
        (!values.IntegratedLufs.HasValue || double.IsFinite(values.IntegratedLufs.Value)) &&
        (!values.GainOffsetDb.HasValue || double.IsFinite(values.GainOffsetDb.Value)) &&
        (values.GainOffsetDb.HasValue == values.GainTargetRevision.HasValue) && values.GainTargetRevision is not < 0 &&
        (!values.GainOffsetDb.HasValue || values.IntegratedLufs.HasValue) && values.CrossfadeOffsetTicks is not < 0;

    /// <summary>Requires the library and stable local entity identifiers of an option.</summary>
    private static bool ValidPlaybackKey(Guid libraryId, Guid entity) => libraryId != Guid.Empty && entity != Guid.Empty;

    /// <summary>Encodes the library and stable native entity as the LiteDB key.</summary>
    private static BsonDocument PlaybackOptionId(Guid libraryId, string stableField, Guid entity) =>
        new() { ["LibraryId"] = libraryId, [stableField] = entity };

    /// <summary>Verifies that a row belongs to the exact requested native entity.</summary>
    private static bool HasPlaybackKey(BsonDocument row, Guid libraryId, string stableField, Guid entity) =>
        row["LibraryId"].IsGuid && row["LibraryId"].AsGuid == libraryId && row[stableField].IsGuid && row[stableField].AsGuid == entity &&
        row["Revision"].IsInt64 && row["Revision"].AsInt64 > 0 &&
        (row["EqProfileId"].IsNull || row["EqProfileId"].IsGuid && row["EqProfileId"].AsGuid != Guid.Empty);

    /// <summary>Validates the type of a present optional value.</summary>
    private static bool NullablePlaybackField(BsonValue value, BsonType type) => value.IsNull || value.Type == type;

    /// <summary>Returns a recoverable validation issue to the calling control.</summary>
    private static Outcome<T> PlaybackInvalid<T>(string code) => new Outcome<T>.Invalid([new(code)]);

    /// <summary>Reports persisted option data that cannot be safely interpreted.</summary>
    private static Outcome<T> PlaybackUnavailable<T>() => new Outcome<T>.DependencyFailure("playback-options-invalid", false);
}
