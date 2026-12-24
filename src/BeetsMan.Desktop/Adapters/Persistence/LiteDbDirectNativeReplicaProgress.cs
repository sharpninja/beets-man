using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Reports durable native metadata and audio milestones without requiring a live peer.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-native-pending-track preserves separate metadata and audio readiness.</remarks>
    internal Task<Outcome<DirectNativeReplicaProgress?>> ReadDirectNativeReplicaProgressAsync(Guid agreementId,
        DirectPeerPublicIdentity local, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<DirectNativeReplicaProgress?>(repository =>
        {
            var state = repository.Find(agreementId);
            if (state is not { HasReciprocalConsent: true, Transcript.Terms.IsCompleteNativeReplica: true })
                return new Outcome<DirectNativeReplicaProgress?>.Success(null);
            var peer = state.Transcript.Initiator.InstanceId == local.InstanceId ? state.Transcript.Responder : state.Transcript.Initiator;
            if (!state.ContainsPeerPair(local, peer))
                return new Outcome<DirectNativeReplicaProgress?>.Invalid([new("native-replica-catalog-unavailable")]);

            var isSource = state.Transcript.Terms.BaselineSourceId == local.InstanceId;
            var library = state.Transcript.Terms.LibraryId;
            var approvedRevision = state.Revision - (state.IsActive ? 0 : 1);
            BsonDocument? admission = null;
            BsonDocument? sourceEcho = null;
            foreach (var row in NativeMediaAdmissions().Find(Query.EQ("ProposalId", agreementId)))
            {
                token.ThrowIfCancellationRequested();
                if (!row["Result"].IsDocument || row["IntentDigest"].AsString != state.TermsDigest)
                    continue;
                var data = row["Result"].AsDocument;
                if (row["RequestKind"].AsString == DirectNativeAdmissionCommand && data["LocalInstanceId"].AsGuid == local.InstanceId &&
                    data["ExpectedAgreementRevision"].AsInt64 == approvedRevision)
                    admission = data;
                if (isSource && row["RequestKind"].AsString == DirectNativeSourceReceiptCommand && data["SourceInstanceId"].AsGuid == local.InstanceId &&
                    data["RecipientInstanceId"].AsGuid == peer.InstanceId && data["LibraryId"].AsGuid == library &&
                    data["AgreementRevision"].AsInt64 == approvedRevision)
                    sourceEcho = data;
            }

            var binding = database.GetCollection<BsonDocument>(NativeReplicaBindings).FindById(NativeReplicaEnrollmentId(library, agreementId));
            var catalog = admission?["LocalCatalogId"].AsGuid ?? binding?["LocalCatalogId"].AsGuid ?? Guid.Empty;
            if (catalog == Guid.Empty)
                return new Outcome<DirectNativeReplicaProgress?>.Success(null);
            var snapshot = isSource ? sourceEcho?["SnapshotId"].AsGuid : admission?["JobId"].AsGuid;
            if (snapshot is not { } snapshotId || snapshotId == Guid.Empty ||
                binding is null || binding["LocalCatalogId"].AsGuid != catalog || binding["PeerInstanceId"].AsGuid != peer.InstanceId ||
                !MatchesDirectNativeEnrollment(binding, state) ||
                ReadNativeMediaOwner(catalog, library) is not { } owner)
                return new Outcome<DirectNativeReplicaProgress?>.Success(new(catalog, snapshot, DirectPeerSyncStage.Admitted, false, false, 0, null, null));

            var confirmed = isSource || admission!["SourceConfirmed"].IsBoolean && admission["SourceConfirmed"].AsBoolean;
            var published = isSource || NativeAdmissionPublished(local.InstanceId, agreementId, snapshotId);
            if (!published)
                return new Outcome<DirectNativeReplicaProgress?>.Success(new(catalog, snapshot, DirectPeerSyncStage.StagingBaseline, false, false, 0, null, null));

            var mapped = database.GetCollection<BsonDocument>(NativeEntityKeys).Find(Query.EQ("LocalCatalogId", catalog))
                .Count(row => row["LibraryId"].AsGuid == library);
            int? available = null;
            int? total = null;
            if (!isSource && database.GetCollection<BsonDocument>("pending_operations")
                .FindById($"direct/{agreementId:N}/{OperationId(new(local.InstanceId, snapshotId))}") is { } operation)
            {
                var scope = new NativeReplicaMediaScope(new(library, agreementId, peer.InstanceId, snapshotId), catalog,
                    operation["NativeBaselineReceipt"]["SourceManifestDigest"].AsString, operation["IntentDigest"].AsString);
                var request = new DirectNativeMediaRequest(state.TermsDigest, scope);
                var manifest = NativeMediaManifestRow(request, local, NativeMediaReceiverCommand);
                if (RetainedMediaDigest(manifest) is { } digest && IsNativeDigest(digest) &&
                    MediaManifestMatches(manifest, request, NativeMediaReceiverCommand, digest, owner.MusicRoot))
                {
                    var max = manifest!["Result"]["FileCount"].AsInt32;
                    var count = manifest["Result"]["AvailableCount"].AsInt32;
                    if (count >= 0 && count <= max)
                        (available, total) = ReadCurrentDirectAudioCounts(scope, manifest, count, max);
                }
            }

            return new Outcome<DirectNativeReplicaProgress?>.Success(new(catalog, snapshot,
                confirmed ? DirectPeerSyncStage.Incremental : DirectPeerSyncStage.VerifiedBaseline, true, confirmed, mapped, available, total));
        }, token), token);

    /// <summary>Reports the current unique paths, including imports and replacements after the original baseline.</summary>
    /// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-native-pending-track does not count an old same-path receipt while replacement audio is pending.</remarks>
    private (int Available, int Total) ReadCurrentDirectAudioCounts(NativeReplicaMediaScope scope, BsonDocument baseline,
        int baselineAvailable, int baselineTotal)
    {
        var imports = PendingRecords().Find(Query.And(Query.EQ("LocalCatalogId", scope.LocalCatalogId),
                Query.EQ("CommandType", NativeImportAudioGenerationCommand)))
            .Where(row => NativeBaselineGuid(row["LibraryId"], scope.Baseline.LibraryId) && row["State"].IsString)
            .Select(row => (Media: ReadNativeImportedMedia(row["Media"]), Available: string.Equals(row["State"].AsString, "Available", StringComparison.Ordinal)))
            .Where(row => row.Media is not null).GroupBy(row => row.Media!.RelativePath, StringComparer.Ordinal)
            .ToDictionary(path => path.Key, path => path.All(item => item.Available), StringComparer.Ordinal);
        if (imports.Count == 0)
            return (baselineAvailable, baselineTotal);
        foreach (var transfer in ReadDirectBaselineTransferRows(scope, baseline))
        {
            if (!transfer["RelativePath"].IsString || !imports.Remove(transfer["RelativePath"].AsString, out var available))
                continue;
            if (transfer["State"].IsString && string.Equals(transfer["State"].AsString, "Available", StringComparison.Ordinal))
                baselineAvailable--;
            if (available)
                baselineAvailable++;
        }
        return (baselineAvailable + imports.Values.Count(ready => ready), baselineTotal + imports.Count);
    }

    /// <summary>Reuses only the exact original manifest's transfer rows for current media projection and scheduling.</summary>
    private IEnumerable<BsonDocument> ReadDirectBaselineTransferRows(NativeReplicaMediaScope scope, BsonDocument baseline) =>
        NativeMediaTransfers().Find(Query.EQ("AgreementId", scope.Baseline.AgreementId)).Where(transfer =>
            transfer["NativeReplica"].IsDocument && transfer["NativeReplica"]["ManifestAdmissionId"].IsString &&
            string.Equals(transfer["NativeReplica"]["ManifestAdmissionId"].AsString, baseline["_id"].AsString, StringComparison.Ordinal));
}
