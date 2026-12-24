using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Restores authorized audio jobs only after the metadata publication and exact source echo are durable.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume leaves metadata ready while missing audio resumes independently.</remarks>
    internal Task<Outcome<IReadOnlyList<DirectNativeMediaJob>>> ReadPendingDirectNativeMediaAsync(DirectPeerPublicIdentity local, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<IReadOnlyList<DirectNativeMediaJob>>(repository =>
        {
            var jobs = new List<DirectNativeMediaJob>();
            foreach (var row in NativeMediaAdmissions().Find(Query.EQ("RequestKind", DirectNativeAdmissionCommand)))
            {
                token.ThrowIfCancellationRequested();
                if (TryReadNativeMediaJob(repository, row, local) is { } job) jobs.Add(job);
            }
            return new Outcome<IReadOnlyList<DirectNativeMediaJob>>.Success(jobs);
        }, token), token);

    private DirectNativeMediaJob? TryReadNativeMediaJob(DirectPeerAgreements repository, BsonDocument row, DirectPeerPublicIdentity local)
    {
        if (!row["ProposalId"].IsGuid || !row["Result"].IsDocument) return null;
        var admission = row["Result"].AsDocument;
        var agreementId = row["ProposalId"].AsGuid;
        var snapshot = admission["JobId"].AsGuid;
        if (admission["LocalInstanceId"].AsGuid != local.InstanceId || snapshot == Guid.Empty ||
            !admission["SourceConfirmed"].IsBoolean || !admission["SourceConfirmed"].AsBoolean) return null;
        var state = repository.Find(agreementId);
        if (NativeApprovedPeer(state, local) is not { } source || state!.Transcript.Terms.BaselineSourceId != source.InstanceId) return null;
        var result = database.GetCollection<BsonDocument>("pending_operations").FindById($"direct/{agreementId:N}/{OperationId(new(local.InstanceId, snapshot))}");
        if (result is null || !result["NativeBaselineReceipt"].IsDocument) return null;
        var publication = result["NativeBaselineReceipt"].AsDocument;
        var library = state.Transcript.Terms.LibraryId;
        var catalog = admission["LocalCatalogId"].AsGuid;
        var request = new DirectNativeMediaRequest(state.TermsDigest,
            new NativeReplicaMediaScope(new NativeReplicaOperationKey(library, agreementId, source.InstanceId, snapshot), catalog,
                publication["SourceManifestDigest"].AsString, result["IntentDigest"].AsString));
        if (!IsNativeDigest(request.Scope.SourceManifestDigest) || !IsNativeDigest(request.Scope.MetadataApprovalDigest) ||
            DirectNativeMediaReceiverGrant(repository, request, local, source) is not { } grant || ReadNativeMediaOwner(catalog, library) is not { } binding)
            return null;
        var retained = NativeMediaManifestRow(request, local, NativeMediaReceiverCommand);
        var digest = RetainedMediaDigest(retained);
        if (retained is not null && digest is not null && IsNativeDigest(digest) && MediaManifestMatches(retained, request, NativeMediaReceiverCommand, digest, grant.ApprovedRoot) &&
            IsBaselineAudioSettled(request.Scope, retained)) return null;
        return new DirectNativeMediaJob(request, local, source, binding.CatalogPath + ".intent.json");
    }

    /// <summary>Stops requesting superseded baseline paths once only independent import generations remain.</summary>
    /// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-baseline-resume keeps newer audio work separate from the original resumable baseline.</remarks>
    private bool IsBaselineAudioSettled(NativeReplicaMediaScope scope, BsonDocument manifest)
    {
        var total = manifest["Result"]["FileCount"].AsInt32;
        if (manifest["Result"]["AvailableCount"].AsInt32 == total)
            return true;
        var rows = ReadDirectBaselineTransferRows(scope, manifest).ToArray();
        return rows.Length == total && rows.All(row =>
            string.Equals(row["State"].AsString, "Available", StringComparison.Ordinal) ||
            row["RelativePath"].IsString && row["NativeReplica"]["StableItemIds"].IsArray &&
            row["NativeReplica"]["StableItemIds"].AsArray.Any(item => item.IsGuid && HasNativeImportGeneration(scope, item.AsGuid, row["RelativePath"].AsString)));
    }
}
