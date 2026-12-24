using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Creates an independent Registered scope for playlist drafts, pending saves, and the playback checkpoint.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities retains only exact accepted, distinctly named owning fields.</remarks>
    private static string RegisteredPlaylistNamespace(RegisteredNativePlaylistScope scope) =>
        FormattableString.Invariant($"registered/{scope.LibraryId:N}/{scope.AgreementId:N}/{scope.SnapshotId:N}/{scope.LocalCatalogId:N}/{scope.OriginInstanceId:N}/{scope.AgreementRevision}/{scope.ScopeDigest}");

    private static BsonDocument WriteRegisteredPlaylistScope(RegisteredNativePlaylistScope scope) => new()
    {
        ["LibraryId"] = scope.LibraryId, ["AgreementId"] = scope.AgreementId, ["SnapshotId"] = scope.SnapshotId,
        ["LocalCatalogId"] = scope.LocalCatalogId, ["OriginInstanceId"] = scope.OriginInstanceId,
        ["AgreementRevision"] = scope.AgreementRevision, ["ScopeDigest"] = scope.ScopeDigest
    };

    private static RegisteredNativePlaylistScope? ReadRegisteredPlaylistScope(BsonValue value)
    {
        if (value.IsNull)
            return null;
        if (!value.IsDocument)
            return default(RegisteredNativePlaylistScope);
        var scope = value.AsDocument;
        return scope["LibraryId"].IsGuid && scope["AgreementId"].IsGuid && scope["SnapshotId"].IsGuid &&
            scope["LocalCatalogId"].IsGuid && scope["OriginInstanceId"].IsGuid && scope["AgreementRevision"].IsInt64 && scope["ScopeDigest"].IsString
            ? new(scope["LibraryId"].AsGuid, scope["AgreementId"].AsGuid, scope["SnapshotId"].AsGuid, scope["LocalCatalogId"].AsGuid,
                scope["OriginInstanceId"].AsGuid, scope["AgreementRevision"].AsInt64, scope["ScopeDigest"].AsString)
            : default(RegisteredNativePlaylistScope);
    }
}
