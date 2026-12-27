using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Persists confirmed recording versions in the owning desktop state database.</summary>
/// <remarks>2026-12-27: Implement the recording relation mapper for TR-RECORDS-ARCH-001#ac-litedb-c4-entities and TR-TRACKVERSION-ARCH-001#ac-contract.</remarks>
public sealed partial class LiteDbDesktopPlaylistStore : IRecordingVersionStore
{
    private const string RecordingVersionTable = "recording_versions";

    /// <inheritdoc />
    Task<Outcome<StoredRecordingVersions>> IRecordingVersionStore.ReadVersionsAsync(RecordingCatalogScope scope, Guid subjectTrackId,
        CancellationToken token) => OnLaneAsync<StoredRecordingVersions>(() =>
    {
        if (ReadRecordingItem(scope, subjectTrackId) is null)
            return new Outcome<StoredRecordingVersions>.Invalid([new("recording-owner-unavailable")]);
        return new Outcome<StoredRecordingVersions>.Success(ReadStoredRecordingVersions(scope.LibraryId, subjectTrackId));
    }, token);

    /// <inheritdoc />
    Task<Outcome<StoredRecordingVersions>> IRecordingVersionStore.ConfirmVersionAsync(NativeEntityKey subject, NativeEntityKey alternate,
        RecordingClassification classification, long expectedRevision, CancellationToken token) => OnLaneAsync<StoredRecordingVersions>(() => Transact<StoredRecordingVersions>(() =>
    {
        var scope = new RecordingCatalogScope(subject.LibraryId, subject.LocalCatalogId);
        if (!Enum.IsDefined(classification) || subject.StableEntityId == alternate.StableEntityId ||
            alternate.LibraryId != scope.LibraryId || alternate.LocalCatalogId != scope.LocalCatalogId)
            return new Outcome<StoredRecordingVersions>.Invalid([new("invalid-recording-link")]);
        if (ReadRecordingItem(scope, subject.StableEntityId) != subject || ReadRecordingItem(scope, alternate.StableEntityId) != alternate)
            return new Outcome<StoredRecordingVersions>.Conflict("native-recording-mapping-changed", null);
        var saved = ReadStoredRecordingVersions(subject.LibraryId, subject.StableEntityId);
        if (saved.Revision != expectedRevision)
            return new Outcome<StoredRecordingVersions>.Conflict("stale-recording-versions", saved.Revision);
        var existing = saved.Relations.FirstOrDefault(relation => relation.StableTrackId == alternate.StableEntityId);
        if (existing?.Classification == classification)
            return new Outcome<StoredRecordingVersions>.Success(saved);

        var revision = checked(saved.Revision + 1);
        var updated = new ConfirmedRecordingRelation(alternate.StableEntityId, classification, revision);
        var relations = existing is null ? saved.Relations.Add(updated) : saved.Relations.Replace(existing, updated);
        return SaveRecordingVersions(saved with { Revision = revision, Relations = relations });
    }, token), token);

    /// <inheritdoc />
    Task<Outcome<StoredRecordingVersions>> IRecordingVersionStore.SaveVersionPreferenceAsync(NativeEntityKey subject, Guid? preferredTrackId,
        long expectedRevision, CancellationToken token) => OnLaneAsync<StoredRecordingVersions>(() => Transact<StoredRecordingVersions>(() =>
    {
        var scope = new RecordingCatalogScope(subject.LibraryId, subject.LocalCatalogId);
        if (ReadRecordingItem(scope, subject.StableEntityId) != subject)
            return new Outcome<StoredRecordingVersions>.Conflict("native-recording-mapping-changed", null);
        var saved = ReadStoredRecordingVersions(subject.LibraryId, subject.StableEntityId);
        if (saved.Revision != expectedRevision)
            return new Outcome<StoredRecordingVersions>.Conflict("stale-recording-versions", saved.Revision);
        if (saved.PreferredTrackId == preferredTrackId)
            return new Outcome<StoredRecordingVersions>.Success(saved);
        if (preferredTrackId is { } preferred && (!saved.Relations.Any(x => x.StableTrackId == preferred) || ReadRecordingItem(scope, preferred) is null))
            return new Outcome<StoredRecordingVersions>.Invalid([new("recording-preference-unconfirmed")]);
        return SaveRecordingVersions(saved with { PreferredTrackId = preferredTrackId, Revision = checked(saved.Revision + 1) });
    }, token), token);

    /// <summary>Reads an exact Item mapping only in the correctly bound owning catalog.</summary>
    /// <remarks>2026-12-27: Reuse the exact native Item mapping in Track Details for FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
    internal NativeEntityKey? ReadRecordingItem(RecordingCatalogScope scope, Guid track) =>
        ReadPlaybackNativeKey(scope, NativeEntityKind.Item, track);

    /// <summary>Reads the exact mapped album or track only from its verified native catalog.</summary>
    /// <remarks>2026-12-27: Protect album playback preferences from an unrelated native owner under FR-PLAYBACKPROFILE-001#ac-eq-profiles.</remarks>
    internal NativeEntityKey? ReadPlaybackNativeKey(RecordingCatalogScope scope, NativeEntityKind kind, Guid stableId)
    {
        if (scope.LibraryId == Guid.Empty || scope.LocalCatalogId == Guid.Empty || stableId == Guid.Empty ||
            !OwnsNativeCatalog(scope.LibraryId, scope.LocalCatalogId))
            return null;
        var row = database.GetCollection<BsonDocument>(NativeEntityKeys).FindById(NativeEntityKeyId(scope.LibraryId, kind, stableId));
        var key = row is null ? null : ReadNativeKey(row) ?? throw new IOException("Invalid native recording Item mapping.");
        return key?.LocalCatalogId == scope.LocalCatalogId ? key : null;
    }

    /// <summary>Decodes confirmed links and verifies the stored preference still names one of them.</summary>
    /// <remarks>2026-12-27: Call within the live catalog's scoped read lane for TR-TRACKVERSION-ARCH-001#ac-contract.</remarks>
    internal StoredRecordingVersions ReadStoredRecordingVersions(Guid library, Guid subject)
    {
        var row = database.GetCollection<BsonDocument>(RecordingVersionTable).FindById(RecordingVersionId(library, subject));
        if (row is null)
            return new(library, subject, 0, null, []);
        if (!row["LibraryId"].IsGuid || row["LibraryId"].AsGuid != library || !row["SubjectTrackId"].IsGuid ||
            row["SubjectTrackId"].AsGuid != subject || !row["Revision"].IsInt64 || row["Revision"].AsInt64 <= 0 ||
            !(row["PreferredTrackId"].IsNull || row["PreferredTrackId"].IsGuid) || !row["Relations"].IsArray)
            throw new IOException("Invalid recording version document.");
        var revision = row["Revision"].AsInt64;
        var ids = new HashSet<Guid>();
        var relations = ImmutableArray.CreateBuilder<ConfirmedRecordingRelation>(row["Relations"].AsArray.Count);
        foreach (var value in row["Relations"].AsArray)
        {
            if (!value.IsDocument || !value["StableTrackId"].IsGuid || value["StableTrackId"].AsGuid == Guid.Empty ||
                value["StableTrackId"].AsGuid == subject || !ids.Add(value["StableTrackId"].AsGuid) ||
                !value["Classification"].IsString || !Enum.TryParse<RecordingClassification>(value["Classification"].AsString, out var kind) ||
                !Enum.IsDefined(kind) || !value["ConfirmationRevision"].IsInt64 ||
                value["ConfirmationRevision"].AsInt64 <= 0 || value["ConfirmationRevision"].AsInt64 > revision)
                throw new IOException("Invalid confirmed recording relation.");
            relations.Add(new(value["StableTrackId"].AsGuid, kind, value["ConfirmationRevision"].AsInt64));
        }

        var preferred = row["PreferredTrackId"].IsGuid ? row["PreferredTrackId"].AsGuid : (Guid?)null;
        if (preferred.HasValue && !ids.Contains(preferred.Value))
            throw new IOException("A recording preference does not name a confirmed link.");
        return new(library, subject, revision, preferred, relations.MoveToImmutable());
    }

    /// <summary>Commits the complete local relation document without touching the native files or catalog.</summary>
    private Outcome<StoredRecordingVersions> SaveRecordingVersions(StoredRecordingVersions value)
    {
        database.GetCollection<BsonDocument>(RecordingVersionTable).Upsert(new BsonDocument
        {
            ["_id"] = RecordingVersionId(value.LibraryId, value.SubjectTrackId),
            ["LibraryId"] = value.LibraryId,
            ["SubjectTrackId"] = value.SubjectTrackId,
            ["Revision"] = value.Revision,
            ["PreferredTrackId"] = value.PreferredTrackId is { } preferred ? new BsonValue(preferred) : BsonValue.Null,
            ["Relations"] = new BsonArray(value.Relations.Select(relation => (BsonValue)new BsonDocument
            {
                ["StableTrackId"] = relation.StableTrackId,
                ["Classification"] = relation.Classification.ToString(),
                ["ConfirmationRevision"] = relation.ConfirmationRevision
            }))
        });
        return new Outcome<StoredRecordingVersions>.Success(value);
    }

    /// <summary>Encodes the library and subject Item as the compound relation key.</summary>
    private static BsonDocument RecordingVersionId(Guid library, Guid subject) =>
        new() { ["LibraryId"] = library, ["SubjectTrackId"] = subject };
}
