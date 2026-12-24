using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string DirectNativeAdmissionCommand = "StartDirectNativeReplica";

    /// <summary>Pins one local complete-replica admission under the current exact signed terms.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment requires both approvals and an approved local root before transferring a replica.</remarks>
    internal Task<Outcome<DirectPeerSyncAdmission>> AdmitDirectNativeBaselineAsync(DirectPeerPublicIdentity local,
        StartDirectPeerSync request, Guid operationId, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<DirectPeerSyncAdmission>(repository =>
        {
            var state = repository.Find(request.AgreementId);
            var peer = NativeApprovedPeer(state, local);
            if (operationId == Guid.Empty || peer is null || request.LocalCatalogId == Guid.Empty || !Enum.IsDefined(request.CatalogChoice))
                return new Outcome<DirectPeerSyncAdmission>.Invalid([new("direct-peer-native-baseline-authority-unavailable")]);
            if (state!.Revision != request.ExpectedAgreementRevision)
                return new Outcome<DirectPeerSyncAdmission>.Conflict("direct-peer-agreement-changed", state.Revision);

            var isSource = state.Transcript.Terms.BaselineSourceId == local.InstanceId;
            if (isSource)
            {
                var source = database.GetCollection<BsonDocument>(NativeLibraryBindings).FindOne(Query.EQ("LocalCatalogId", request.LocalCatalogId));
                if (request.CatalogChoice != DirectPeerCatalogChoice.UseSourceCatalog || source is null ||
                    ReadNativeBinding(source)?.LibraryId != state.Transcript.Terms.LibraryId)
                    return new Outcome<DirectPeerSyncAdmission>.Invalid([new("native-replica-source-binding-unavailable")]);
            }
            else if (request.CatalogChoice == DirectPeerCatalogChoice.UseSourceCatalog ||
                request.ReceivingRootId is not { } root || AudioRoots().FindById(root) is null)
                return new Outcome<DirectPeerSyncAdmission>.Invalid([new("native-replica-receiving-root-unapproved")]);

            var admissions = database.GetCollection<BsonDocument>("direct_peer_admissions");
            var id = $"{local.InstanceId:N}:{operationId:N}";
            if (admissions.FindById(id) is { } prior)
            {
                if (NativeAdmissionMatches(prior, state, local.InstanceId, request))
                    return new Outcome<DirectPeerSyncAdmission>.Success(new(operationId, request.LocalCatalogId,
                        NativeAdmissionPublished(local.InstanceId, request.AgreementId, operationId) ? DirectPeerSyncStage.VerifiedBaseline : DirectPeerSyncStage.Admitted));
                return new Outcome<DirectPeerSyncAdmission>.Conflict("direct-peer-operation-reused", state.Revision);
            }
            if (admissions.Find(Query.EQ("ProposalId", request.AgreementId)).Any(saved =>
                string.Equals(saved["RequestKind"].AsString, DirectNativeAdmissionCommand, StringComparison.Ordinal) &&
                saved["Result"].AsDocument["LocalInstanceId"].AsGuid == local.InstanceId))
                return new Outcome<DirectPeerSyncAdmission>.Conflict("native-replica-baseline-already-admitted", state.Revision);

            admissions.Insert(new BsonDocument
            {
                ["_id"] = id, ["RequestKind"] = DirectNativeAdmissionCommand, ["ProposalId"] = request.AgreementId,
                ["IntentDigest"] = state.TermsDigest,
                ["Result"] = new BsonDocument
                {
                    ["JobId"] = operationId, ["LocalInstanceId"] = local.InstanceId, ["LocalCatalogId"] = request.LocalCatalogId,
                    ["ExpectedAgreementRevision"] = request.ExpectedAgreementRevision, ["CatalogChoice"] = (int)request.CatalogChoice,
                    ["ReceivingRootId"] = request.ReceivingRootId is { } receivingRoot ? new BsonValue(receivingRoot) : BsonValue.Null
                }
            });
            return new Outcome<DirectPeerSyncAdmission>.Success(new(operationId, request.LocalCatalogId, DirectPeerSyncStage.Admitted));
        }, token), token);

    /// <summary>Returns only locally admitted receiver jobs with a still active complete agreement and approved media destination.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume restores the original authenticated source and destination after restart.</remarks>
    internal Task<Outcome<IReadOnlyList<DirectNativeBaselineJob>>> ReadPendingDirectNativeBaselinesAsync(DirectPeerPublicIdentity local,
        CancellationToken token) => OnLaneAsync(() => TransactPeerAgreement<IReadOnlyList<DirectNativeBaselineJob>>(repository =>
    {
        List<DirectNativeBaselineJob> pending = [];
        foreach (var row in database.GetCollection<BsonDocument>("direct_peer_admissions").Find(Query.EQ("RequestKind", DirectNativeAdmissionCommand)))
        {
            token.ThrowIfCancellationRequested();
            var data = row["Result"].AsDocument;
            if (data["LocalInstanceId"].AsGuid != local.InstanceId || !row["ProposalId"].IsGuid || !data["ReceivingRootId"].IsGuid ||
                !data["JobId"].IsGuid || !data["LocalCatalogId"].IsGuid)
                continue;
            var agreement = row["ProposalId"].AsGuid;
            var snapshot = data["JobId"].AsGuid;
            var state = repository.Find(agreement);
            if (NativeApprovedPeer(state, local) is not { } peer || state!.Transcript.Terms.BaselineSourceId != peer.InstanceId ||
                state.Revision != data["ExpectedAgreementRevision"].AsInt64 ||
                !string.Equals(state.TermsDigest, row["IntentDigest"].AsString, StringComparison.Ordinal) ||
                AudioRoots().FindById(data["ReceivingRootId"].AsGuid) is not { } root ||
                data["SourceConfirmed"].IsBoolean && data["SourceConfirmed"].AsBoolean &&
                    NativeAdmissionPublished(local.InstanceId, agreement, snapshot))
                continue;
            pending.Add(new(agreement, state.Transcript.Terms.LibraryId, snapshot, data["LocalCatalogId"].AsGuid, state.TermsDigest,
                state.Revision, local, peer, ReadAudioRoot(root).AbsolutePath));
        }
        return new Outcome<IReadOnlyList<DirectNativeBaselineJob>>.Success(pending);
    }, token), token);

    /// <summary>Stops metadata replay only after the authenticated source echoed the durable native receipt.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume reconnects with the same owner if the connection closes after local activation.</remarks>
    internal Task<Outcome<bool>> ConfirmDirectNativeBaselineReceivedAsync(DirectNativeBaselineJob job, DirectNativeBaselineReceipt receipt,
        CancellationToken token) => OnLaneAsync(() => TransactPeerAgreement<bool>(repository =>
    {
        var state = repository.Find(job.AgreementId);
        if (state is null || !state.AllowsPeer(job.AgreementId, job.Local, job.Source, job.ScopeDigest) || state.Revision != job.AgreementRevision ||
            receipt.AgreementId != job.AgreementId || receipt.LibraryId != job.LibraryId || receipt.SnapshotId != job.SnapshotId ||
            receipt.LocalCatalogId != job.LocalCatalogId || !NativeAdmissionPublished(job.Local.InstanceId, job.AgreementId, job.SnapshotId))
            return new Outcome<bool>.Invalid([new("native-replica-receiver-confirmation-unavailable")]);
        var admissions = database.GetCollection<BsonDocument>("direct_peer_admissions");
        if (admissions.FindById($"{job.Local.InstanceId:N}:{job.SnapshotId:N}") is not { } row ||
            !string.Equals(row["RequestKind"].AsString, DirectNativeAdmissionCommand, StringComparison.Ordinal) ||
            !row["Result"].IsDocument || row["Result"]["LocalCatalogId"].AsGuid != job.LocalCatalogId)
            return new Outcome<bool>.Conflict("native-replica-receiver-admission-changed", null);
        row["Result"]["SourceConfirmed"] = true;
        return admissions.Update(row) ? new Outcome<bool>.Success(true) : new Outcome<bool>.Conflict("native-replica-receiver-admission-changed", null);
    }, token), token);

    private bool NativeAdmissionPublished(Guid origin, Guid agreement, Guid snapshot) =>
        database.GetCollection<BsonDocument>("pending_operations").FindById($"direct/{agreement:N}/{OperationId(new(origin, snapshot))}") is { } receipt &&
        string.Equals(receipt["CommandType"].AsString, DirectNativeBaselineCommand, StringComparison.Ordinal) &&
        string.Equals(receipt["State"].AsString, "Accepted", StringComparison.Ordinal);

    private static DirectPeerPublicIdentity? NativeApprovedPeer(DirectPeerAgreementState? state, DirectPeerPublicIdentity local)
    {
        if (state is not { IsActive: true, Transcript.Terms.IsCompleteNativeReplica: true })
            return null;
        var peer = state.Transcript.Initiator.InstanceId == local.InstanceId ? state.Transcript.Responder : state.Transcript.Initiator;
        return state.ContainsPeerPair(local, peer) ? peer : null;
    }

    private static bool NativeAdmissionMatches(BsonDocument admitted, DirectPeerAgreementState state, Guid local, StartDirectPeerSync request)
    {
        if (!string.Equals(admitted["RequestKind"].AsString, DirectNativeAdmissionCommand, StringComparison.Ordinal) ||
            !string.Equals(admitted["IntentDigest"].AsString, state.TermsDigest, StringComparison.Ordinal) ||
            !admitted["ProposalId"].IsGuid || admitted["ProposalId"].AsGuid != request.AgreementId || !admitted["Result"].IsDocument)
            return false;
        var data = admitted["Result"].AsDocument;
        return data["LocalInstanceId"].AsGuid == local && data["LocalCatalogId"].AsGuid == request.LocalCatalogId &&
            data["ExpectedAgreementRevision"].AsInt64 == request.ExpectedAgreementRevision &&
            data["CatalogChoice"].AsInt32 == (int)request.CatalogChoice &&
            (data["ReceivingRootId"].IsGuid ? data["ReceivingRootId"].AsGuid : (Guid?)null) == request.ReceivingRootId;
    }
}
