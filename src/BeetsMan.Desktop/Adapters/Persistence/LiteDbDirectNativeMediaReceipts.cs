using System.Security.Cryptography;
using System.Text;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    private ILiteCollection<BsonDocument> NativeMediaAdmissions() => database.GetCollection<BsonDocument>("direct_peer_admissions");
    private ILiteCollection<BsonDocument> NativeMediaTransfers() => database.GetCollection<BsonDocument>("direct_peer_transfers");
    private ILiteCollection<BsonDocument> NativeMediaFiles() => database.GetCollection<BsonDocument>("direct_peer_files");

    private BsonDocument? NativeMediaManifestRow(DirectNativeMediaRequest request, DirectPeerPublicIdentity local, string command) =>
        NativeMediaAdmissions().FindById(NativeMediaManifestId(request, local, command));

    private static string NativeMediaManifestId(DirectNativeMediaRequest request, DirectPeerPublicIdentity local, string command)
    {
        var key = request.Scope.Baseline;
        var id = NativeMediaGuid(FormattableString.Invariant($"media-manifest-v1/{command}/{key.AgreementId:N}/{key.OperationId:N}"));
        return $"{local.InstanceId:N}:{id:N}";
    }

    private static BsonDocument NativeMediaManifestDocument(DirectNativeMediaRequest request, DirectPeerPublicIdentity local,
        string command, string root, string digest, int count) => new()
    {
        ["_id"] = NativeMediaManifestId(request, local, command), ["ProposalId"] = request.Scope.Baseline.AgreementId,
        ["RequestKind"] = command, ["IntentDigest"] = request.ApprovedScopeDigest,
        ["Result"] = new BsonDocument
        {
            ["NativeReplica"] = NativeMediaScopeDocument(request, digest), ["ApprovedRoot"] = root,
            ["FileCount"] = count, ["AvailableCount"] = 0
        }
    };

    private static bool MediaManifestMatches(BsonDocument? row, DirectNativeMediaRequest request, string command, string digest, string root) =>
        row is not null && NativeMediaAdmissionMatches(row, command, request) && row["Result"]["NativeReplica"].IsDocument &&
        row["Result"]["NativeReplica"].AsDocument.Equals(NativeMediaScopeDocument(request, digest)) &&
        SameAudioRoot(row["Result"]["ApprovedRoot"].AsString, root);

    private static string? RetainedMediaDigest(BsonDocument? row) => row is not null && row["Result"].IsDocument &&
        row["Result"]["NativeReplica"].IsDocument && row["Result"]["NativeReplica"]["MediaManifestDigest"].IsString
        ? row["Result"]["NativeReplica"]["MediaManifestDigest"].AsString : null;

    private static BsonDocument NativeMediaScopeDocument(DirectNativeMediaRequest request, string digest)
    {
        var scope = request.Scope;
        var key = scope.Baseline;
        return new BsonDocument
        {
            ["LibraryId"] = key.LibraryId, ["AgreementId"] = key.AgreementId, ["SourceInstanceId"] = key.OriginInstanceId,
            ["SnapshotId"] = key.OperationId, ["LocalCatalogId"] = scope.LocalCatalogId,
            ["ConsentDigest"] = request.ApprovedScopeDigest, ["SourceManifestDigest"] = scope.SourceManifestDigest,
            ["MetadataApprovalDigest"] = scope.MetadataApprovalDigest, ["MediaManifestDigest"] = digest
        };
    }

    private static DirectNativeMediaRequest ReadNativeMediaRequest(BsonDocument scope) => new(scope["ConsentDigest"].AsString,
        new NativeReplicaMediaScope(new NativeReplicaOperationKey(scope["LibraryId"].AsGuid, scope["AgreementId"].AsGuid,
            scope["SourceInstanceId"].AsGuid, scope["SnapshotId"].AsGuid), scope["LocalCatalogId"].AsGuid,
            scope["SourceManifestDigest"].AsString, scope["MetadataApprovalDigest"].AsString));

    private static BsonDocument NativeMediaTransferDocument(DirectNativeMediaFileRequest request, NativeReplicaMediaFile file,
        NativeMediaGrant root, string admission, int ordinal)
    {
        var key = request.Baseline.Scope.Baseline;
        var transfer = NativeMediaTransferId(request);
        var initial = NativeReplicaMedia.Start(request.Key);
        return new BsonDocument
        {
            ["_id"] = AudioScopeKey(key.AgreementId, transfer), ["AgreementId"] = key.AgreementId, ["TransferId"] = transfer,
            ["LibraryId"] = key.LibraryId, ["SourceInstanceId"] = key.OriginInstanceId, ["TrackId"] = file.StableItemIds[0],
            ["VersionOriginId"] = key.OriginInstanceId, ["VersionOperationId"] = key.OperationId, ["ReceivingRootId"] = root.ReceivingRootId,
            ["ReceivingRootPath"] = root.ApprovedRoot, ["RelativePath"] = file.RelativePath, ["PendingFileKey"] = transfer.ToString("N"),
            ["TotalBytes"] = file.Length, ["ContentDigest"] = file.Sha256, ["VerifiedBytes"] = 0L,
            ["VerifiedPrefixDigest"] = initial.PrefixSha256, ["State"] = "Offered",
            ["NativeReplica"] = new BsonDocument
            {
                ["Scope"] = NativeMediaScopeDocument(request.Baseline, request.ApprovedManifestDigest), ["FileId"] = file.FileId,
                ["StableItemIds"] = new BsonArray(file.StableItemIds.Select(item => new BsonValue(item))),
                ["ManifestAdmissionId"] = admission, ["Ordinal"] = ordinal
            }
        };
    }

    private static NativeReplicaMediaFile ReadNativeMediaFile(BsonDocument row)
    {
        var metadata = row["NativeReplica"].AsDocument;
        return new NativeReplicaMediaFile(metadata["FileId"].AsGuid, row["RelativePath"].AsString, row["TotalBytes"].AsInt64,
            row["ContentDigest"].AsString, metadata["StableItemIds"].AsArray.Select(id => id.AsGuid).ToArray());
    }

    private static BsonDocument NativeMediaFileReceipt(DirectNativeMediaFileRequest request, BsonDocument transfer, NativeReplicaMediaFile file, Guid item)
    {
        var key = request.Baseline.Scope.Baseline;
        return new BsonDocument
        {
            ["_id"] = AudioScopeKey(key.AgreementId, item), ["AgreementId"] = key.AgreementId, ["TrackId"] = item,
            ["TransferId"] = transfer["TransferId"], ["LibraryId"] = key.LibraryId, ["ReceivingRootId"] = transfer["ReceivingRootId"],
            ["ReceivingRootPath"] = transfer["ReceivingRootPath"], ["VersionOriginId"] = key.OriginInstanceId, ["VersionOperationId"] = key.OperationId,
            ["LocalPathKey"] = file.RelativePath, ["TotalBytes"] = file.Length, ["ContentDigest"] = file.Sha256, ["State"] = "Available",
            ["NativeReplica"] = new BsonDocument { ["Scope"] = NativeMediaScopeDocument(request.Baseline, request.ApprovedManifestDigest), ["FileId"] = file.FileId }
        };
    }

    private static NativeReplicaMediaCheckpoint ReadNativeMediaCheckpoint(BsonDocument row, NativeReplicaMediaFileKey key) =>
        new(key, row["VerifiedBytes"].AsInt64, row["VerifiedPrefixDigest"].AsString);

    private static Guid NativeMediaTransferId(DirectNativeMediaFileRequest request)
    {
        var scope = request.Baseline.Scope;
        var key = scope.Baseline;
        return NativeMediaGuid(FormattableString.Invariant($"media-transfer-v1/{key.LibraryId:N}/{key.AgreementId:N}/{key.OriginInstanceId:N}/{key.OperationId:N}/{scope.LocalCatalogId:N}/{request.ApprovedManifestDigest}/{request.FileId:N}"));
    }

    private static Guid NativeMediaGuid(string value) => new(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 16), bigEndian: true);
}
