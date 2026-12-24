using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Applies one accepted host rating while the owning catalog checkpoint transaction is active.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation and FR-LIBRARY-003#ac-track-rating prevent an unsupported, revoked or competing outcome from advancing the cursor.</remarks>
    private bool ApplyRegisteredNativeRating(Guid library, Guid track, long revision, NativeAcceptedTrackRating accepted)
    {
        if (!accepted.IsValid() || revision != accepted.AcceptedTrackRevision)
            return false;
        var mappingRow = database.GetCollection<BsonDocument>(NativeEntityKeys)
            .FindById(NativeEntityKeyId(library, NativeEntityKind.Item, track));
        if (mappingRow is null || ReadNativeKey(mappingRow) is not { } mapping || mapping.LibraryId != library)
            return false;
        var bindingRow = database.GetCollection<BsonDocument>(NativeLibraryBindings)
            .FindOne(Query.EQ("LocalCatalogId", mapping.LocalCatalogId));
        if (bindingRow is null || ReadNativeBinding(bindingRow) is not { MigrationReviewId: not null } binding || binding.LibraryId != library)
            return false;

        var enrolled = database.GetCollection<BsonDocument>("native_replica_bindings").Find(Query.EQ("LocalCatalogId", binding.LocalCatalogId))
            .Any(agreement => agreement["_id"].IsDocument && agreement["_id"]["LibraryId"].IsGuid &&
                agreement["_id"]["LibraryId"].AsGuid == library && agreement["_id"]["AgreementId"].IsGuid &&
                agreement["_id"]["AgreementId"].AsGuid != Guid.Empty &&
                agreement["PeerInstanceId"].IsGuid && agreement["PeerInstanceId"].AsGuid != Guid.Empty &&
                agreement["ApprovalRevision"].IsInt64 && agreement["ApprovalRevision"].AsInt64 > 0 &&
                agreement["ApprovedScopeDigest"].IsString && agreement["ApprovedScopeDigest"].AsString is { Length: 64 } digest &&
                digest.All(char.IsAsciiHexDigit) &&
                agreement["Transport"].IsString && string.Equals(agreement["Transport"].AsString, "RegisteredHost", StringComparison.Ordinal) &&
                agreement["State"].IsString && string.Equals(agreement["State"].AsString, "Active", StringComparison.Ordinal));
        if (!enrolled)
            return false;
        var prior = ReadAcceptedNativeTrackRating(library, track);
        if (prior == accepted)
            return prior.AcceptedTrackRevision <= mapping.LastObservedRevision;
        if (mapping.LastObservedRevision > revision || prior?.AcceptedTrackRevision >= revision)
            return false;
        SaveAcceptedNativeTrackRating(library, track, accepted);
        return database.GetCollection<BsonDocument>(NativeEntityKeys).Update(WriteNativeKey(mapping with { LastObservedRevision = revision }));
    }
}
