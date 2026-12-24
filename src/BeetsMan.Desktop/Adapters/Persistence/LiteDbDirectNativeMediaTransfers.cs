using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Persists the exact authenticated manifest and its ordered file admissions without creating audio.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume initializes durable checkpoints only after the confirmed metadata receipt.</remarks>
    internal Task<Outcome<NativeApprovedReplicaMedia>> AdmitDirectNativeMediaManifestAsync(DirectNativeMediaRequest request,
        NativeApprovedReplicaMedia approval, DirectPeerPublicIdentity local, DirectPeerPublicIdentity source, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<NativeApprovedReplicaMedia>(repository =>
        {
            if (!NativeReplicaMedia.IsApproved(approval) || approval.Manifest.Scope != request.Scope ||
                DirectNativeMediaReceiverGrant(repository, request, local, source) is not { } grant)
                return NativeMediaAuthorityDenied<NativeApprovedReplicaMedia>();
            var prior = NativeMediaManifestRow(request, local, NativeMediaReceiverCommand);
            var digest = approval.ApprovedManifestDigest;
            if (prior is not null)
                return MediaManifestMatches(prior, request, NativeMediaReceiverCommand, digest, grant.ApprovedRoot) &&
                    prior["Result"]["FileCount"].AsInt32 == approval.Manifest.Files.Length
                    ? new Outcome<NativeApprovedReplicaMedia>.Success(approval)
                    : new Outcome<NativeApprovedReplicaMedia>.Conflict("native-media-receiver-manifest-changed", null);

            var admission = NativeMediaManifestDocument(request, local, NativeMediaReceiverCommand, grant.ApprovedRoot, digest, approval.Manifest.Files.Length);
            for (var index = 0; index < approval.Manifest.Files.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var file = approval.Manifest.Files[index];
                var transfer = NativeMediaTransferDocument(new(request, digest, file.FileId), file, grant, admission["_id"].AsString, index);
                if (NativeMediaTransfers().FindById(transfer["_id"]) is not null || !file.StableItemIds.All(id => MediaTrackOwned(request.Scope, id)))
                    return new Outcome<NativeApprovedReplicaMedia>.Conflict("native-media-file-admission-conflict", null);
                NativeMediaTransfers().Insert(transfer);
            }
            NativeMediaAdmissions().Insert(admission);
            return new Outcome<NativeApprovedReplicaMedia>.Success(approval);
        }, token), token);

    /// <summary>Reconstructs the original approved manifest from its exact stored file admissions after restart.</summary>
    internal Task<Outcome<NativeApprovedReplicaMedia?>> ReadDirectNativeMediaManifestAsync(DirectNativeMediaRequest request,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity source, CancellationToken token) => OnLaneAsync(() =>
        TransactPeerAgreement<NativeApprovedReplicaMedia?>(repository =>
        {
            if (DirectNativeMediaReceiverGrant(repository, request, local, source) is not { } grant)
                return NativeMediaAuthorityDenied<NativeApprovedReplicaMedia?>();
            var row = NativeMediaManifestRow(request, local, NativeMediaReceiverCommand);
            if (row is null) return new Outcome<NativeApprovedReplicaMedia?>.Success(null);
            var digest = RetainedMediaDigest(row);
            if (digest is null || !IsNativeDigest(digest) || !MediaManifestMatches(row, request, NativeMediaReceiverCommand, digest, grant.ApprovedRoot))
                return new Outcome<NativeApprovedReplicaMedia?>.Conflict("native-media-receiver-manifest-changed", null);
            var stored = NativeMediaTransfers().Find(Query.EQ("AgreementId", request.Scope.Baseline.AgreementId))
                .Where(transfer => transfer["NativeReplica"].IsDocument &&
                    string.Equals(transfer["NativeReplica"]["ManifestAdmissionId"].AsString, row["_id"].AsString, StringComparison.Ordinal))
                .OrderBy(transfer => transfer["NativeReplica"]["Ordinal"].AsInt32).ToArray();
            var scope = NativeMediaScopeDocument(request, digest);
            if (stored.Length != row["Result"]["FileCount"].AsInt32 || stored.Where((transfer, index) =>
                transfer["NativeReplica"]["Ordinal"].AsInt32 != index || !transfer["NativeReplica"]["Scope"].IsDocument ||
                !transfer["NativeReplica"]["Scope"].AsDocument.Equals(scope)).Any())
                return new Outcome<NativeApprovedReplicaMedia?>.DependencyFailure("native-media-receiver-manifest-invalid", false);
            var manifest = new NativeApprovedReplicaMedia(new NativeReplicaMediaManifest(1, request.Scope, stored.Select(ReadNativeMediaFile).ToArray()), digest);
            return NativeReplicaMedia.IsApproved(manifest) ? new Outcome<NativeApprovedReplicaMedia?>.Success(manifest) :
                new Outcome<NativeApprovedReplicaMedia?>.DependencyFailure("native-media-receiver-manifest-invalid", false);
        }, token), token);

    /// <summary>Reads the receiver's authoritative checkpoint under the currently enrolled source and destination roots.</summary>
    internal Task<Outcome<DirectNativeMediaFileAdmission>> ReadDirectNativeMediaFileAsync(DirectNativeMediaFileRequest request,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity source, CancellationToken token) => OnLaneAsync(() =>
        TransactPeerAgreement<DirectNativeMediaFileAdmission>(repository => ReadNativeMediaLease(repository, request, local, source) is { } lease
            ? new Outcome<DirectNativeMediaFileAdmission>.Success(new(lease.Root.ApprovedRoot, ReadNativeMediaCheckpoint(lease.Transfer, request.Key)))
            : NativeMediaAuthorityDenied<DirectNativeMediaFileAdmission>(), token), token);

    /// <summary>Commits only the next flushed, contiguous exact transfer range while its signed authority is live.</summary>
    internal Task<Outcome<NativeReplicaMediaCheckpoint>> SaveDirectNativeMediaCheckpointAsync(DirectNativeMediaFileRequest request,
        NativeReplicaMediaCheckpoint expected, NativeReplicaMediaCheckpoint next, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity source, CancellationToken token) => OnLaneAsync(() => TransactPeerAgreement<NativeReplicaMediaCheckpoint>(repository =>
        {
            if (ReadNativeMediaLease(repository, request, local, source) is not { } lease)
                return NativeMediaAuthorityDenied<NativeReplicaMediaCheckpoint>();
            var checkpoint = ReadNativeMediaCheckpoint(lease.Transfer, request.Key);
            if (expected.File != request.Key || next.File != request.Key || expected.VerifiedBytes < 0 || expected.VerifiedBytes >= lease.File.Length ||
                expected.VerifiedBytes % DirectNativeMediaWire.ChunkBytes != 0 || !IsNativeDigest(expected.PrefixSha256) || !IsNativeDigest(next.PrefixSha256) ||
                next.VerifiedBytes != expected.VerifiedBytes + Math.Min(DirectNativeMediaWire.ChunkBytes, lease.File.Length - expected.VerifiedBytes) ||
                next.VerifiedBytes == lease.File.Length && !string.Equals(next.PrefixSha256, lease.File.Sha256, StringComparison.Ordinal))
                return new Outcome<NativeReplicaMediaCheckpoint>.Invalid([new("native-media-checkpoint-invalid")]);
            if (checkpoint == next) return new Outcome<NativeReplicaMediaCheckpoint>.Success(checkpoint);
            if (checkpoint != expected)
                return new Outcome<NativeReplicaMediaCheckpoint>.Conflict("native-media-checkpoint-changed", checkpoint.VerifiedBytes);
            if (string.Equals(lease.Transfer["State"].AsString, "Available", StringComparison.Ordinal))
            {
                var status = lease.Manifest["Result"].AsDocument;
                var count = status["AvailableCount"].AsInt32;
                if (count <= 0) return new Outcome<NativeReplicaMediaCheckpoint>.Conflict("native-media-file-receipt-conflict", null);
                status["AvailableCount"] = count - 1;
                if (!NativeMediaAdmissions().Update(lease.Manifest))
                    return new Outcome<NativeReplicaMediaCheckpoint>.Conflict("native-media-file-receipt-conflict", null);
            }
            lease.Transfer["VerifiedBytes"] = next.VerifiedBytes;
            lease.Transfer["VerifiedPrefixDigest"] = next.PrefixSha256;
            lease.Transfer["State"] = "Staging";
            return NativeMediaTransfers().Update(lease.Transfer) ? new Outcome<NativeReplicaMediaCheckpoint>.Success(next) :
                new Outcome<NativeReplicaMediaCheckpoint>.Conflict("native-media-checkpoint-changed", checkpoint.VerifiedBytes);
        }, token), token);

    /// <summary>Serializes live consent, no-overwrite file publication and the verified member receipts on the same owner lane.</summary>
    internal Task<Outcome<NativeReplicaMediaReadback>> CommitDirectNativeMediaFileAsync(DirectNativeMediaFileRequest request,
        NativeReplicaMediaCheckpoint expected, DirectPeerPublicIdentity local, DirectPeerPublicIdentity source,
        Func<string, NativeReplicaMediaReadback> observe, CancellationToken token) => OnLaneAsync(() =>
        TransactPeerAgreement<NativeReplicaMediaReadback>(repository =>
        {
            if (ReadNativeMediaLease(repository, request, local, source) is not { } lease)
                return NativeMediaAuthorityDenied<NativeReplicaMediaReadback>();
            var checkpoint = ReadNativeMediaCheckpoint(lease.Transfer, request.Key);
            if (checkpoint != expected)
                return new Outcome<NativeReplicaMediaReadback>.Conflict("native-media-checkpoint-changed", checkpoint.VerifiedBytes);
            var receipts = lease.File.StableItemIds.Select(item => NativeMediaFileReceipt(request, lease.Transfer, lease.File, item)).ToArray();
            var files = NativeMediaFiles();
            if (receipts.Any(receipt => files.FindById(receipt["_id"]) is { } current && !current.Equals(receipt)))
                return new Outcome<NativeReplicaMediaReadback>.Conflict("native-media-file-receipt-conflict", null);
            token.ThrowIfCancellationRequested();
            var result = observe(lease.Root.ApprovedRoot);
            if (result.File != request.Key) return new Outcome<NativeReplicaMediaReadback>.Conflict("native-media-readback-mismatch", null);
            return RecordNativeMediaReadback(files, receipts, lease, checkpoint, result);
        }, token), token);

    private Outcome<NativeReplicaMediaReadback> RecordNativeMediaReadback(ILiteCollection<BsonDocument> files, BsonDocument[] receipts,
        NativeMediaLease lease, NativeReplicaMediaCheckpoint checkpoint, NativeReplicaMediaReadback result)
    {
        var available = result.Status is NativeReplicaMediaStatus.Complete or NativeReplicaMediaStatus.Reused;
        if (available && (result.VerifiedBytes != lease.File.Length || !string.Equals(result.Sha256, lease.File.Sha256, StringComparison.Ordinal) ||
            result.Status == NativeReplicaMediaStatus.Complete && checkpoint.VerifiedBytes != lease.File.Length))
            return new Outcome<NativeReplicaMediaReadback>.Conflict("native-media-readback-mismatch", null);
        var manifest = lease.Manifest["Result"].AsDocument;
        var alreadyAvailable = string.Equals(lease.Transfer["State"].AsString, "Available", StringComparison.Ordinal);
        if (available)
        {
            foreach (var receipt in receipts)
                if (files.FindById(receipt["_id"]) is null) files.Insert(receipt);
            lease.Transfer["State"] = "Available";
            if (!lease.Transfer["PublishedAs"].IsString)
                lease.Transfer["PublishedAs"] = result.Status == NativeReplicaMediaStatus.Complete ? "Available" : "Existing";
            if (!alreadyAvailable) manifest["AvailableCount"] = manifest["AvailableCount"].AsInt32 + 1;
        }
        else if (result.Status is NativeReplicaMediaStatus.Conflict or NativeReplicaMediaStatus.Missing)
        {
            lease.Transfer["State"] = result.Status == NativeReplicaMediaStatus.Conflict ? "DestinationConflict" : "Staging";
            if (alreadyAvailable) manifest["AvailableCount"] = manifest["AvailableCount"].AsInt32 - 1;
        }
        else return new Outcome<NativeReplicaMediaReadback>.Success(result);
        if (manifest["AvailableCount"].AsInt32 < 0 || manifest["AvailableCount"].AsInt32 > manifest["FileCount"].AsInt32 ||
            !NativeMediaTransfers().Update(lease.Transfer) || !NativeMediaAdmissions().Update(lease.Manifest))
            return new Outcome<NativeReplicaMediaReadback>.Conflict("native-media-file-receipt-conflict", null);
        return new Outcome<NativeReplicaMediaReadback>.Success(result);
    }

    private NativeMediaLease? ReadNativeMediaLease(DirectPeerAgreements repository, DirectNativeMediaFileRequest request,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity source)
    {
        var baseline = request.Baseline;
        var scope = baseline.Scope;
        if (DirectNativeMediaReceiverGrant(repository, baseline, local, source) is not { } root ||
            NativeMediaManifestRow(baseline, local, NativeMediaReceiverCommand) is not { } manifest ||
            !MediaManifestMatches(manifest, baseline, NativeMediaReceiverCommand, request.ApprovedManifestDigest, root.ApprovedRoot) ||
            NativeMediaTransfers().FindById(AudioScopeKey(scope.Baseline.AgreementId, NativeMediaTransferId(request))) is not { } row ||
            !NativeMediaTransferMatches(row, request, root)) return null;
        var file = ReadNativeMediaFile(row);
        if (!NativeReplicaMedia.IsSafeRelativePath(file.RelativePath) || file.Length <= 0 || !IsNativeDigest(file.Sha256) ||
            file.StableItemIds.Length == 0 || !file.StableItemIds.All(id => MediaTrackOwned(scope, id)) ||
            file.StableItemIds.Any(item => HasNativeImportGeneration(scope, item, file.RelativePath))) return null;
        return new NativeMediaLease(manifest, row, file, root);
    }

    /// <summary>Prevents an older baseline transfer from racing the accepted new audio at the same path.</summary>
    /// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-native-pending-track retains only the latest approved generation as eligible for playback.</remarks>
    private bool HasNativeImportGeneration(NativeReplicaMediaScope scope, Guid item, string path) =>
        PendingRecords().FindById(NativeImportAudioGenerationId(scope.LocalCatalogId, scope.Baseline.LibraryId, item)) is { } generation &&
        (ReadNativeImportedMedia(generation["Media"]) is not { } media || string.Equals(media.RelativePath, path, StringComparison.Ordinal));

    private static bool NativeMediaTransferMatches(BsonDocument row, DirectNativeMediaFileRequest request, NativeMediaGrant root) =>
        row["NativeReplica"].IsDocument && row["NativeReplica"]["Scope"].IsDocument &&
        row["NativeReplica"]["Scope"].AsDocument.Equals(NativeMediaScopeDocument(request.Baseline, request.ApprovedManifestDigest)) &&
        row["NativeReplica"]["FileId"].AsGuid == request.FileId && row["ReceivingRootId"].AsGuid == root.ReceivingRootId &&
        SameAudioRoot(row["ReceivingRootPath"].AsString, root.ApprovedRoot);

    private bool MediaTrackOwned(NativeReplicaMediaScope scope, Guid trackId) => trackId != Guid.Empty &&
        database.GetCollection<BsonDocument>(NativeEntityKeys).FindById(NativeEntityKeyId(scope.Baseline.LibraryId, NativeEntityKind.Item, trackId)) is { } row &&
        ReadNativeKey(row) is { } owner && owner.LocalCatalogId == scope.LocalCatalogId;

    private sealed record NativeMediaLease(BsonDocument Manifest, BsonDocument Transfer, NativeReplicaMediaFile File, NativeMediaGrant Root);
}
