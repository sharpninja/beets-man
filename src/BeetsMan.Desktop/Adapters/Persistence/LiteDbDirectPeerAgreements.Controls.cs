using BeetsMan.Desktop.Application.PeerSync;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    private sealed partial class DirectPeerAgreements
    {
        /// <summary>Persists and recovers local decision receipts under the same key as other direct commands.</summary>
        /// <remarks>2026-11-29: Store FR-PEERSYNC-001#ac-mutual-agreement command replay and proof acknowledgment.</remarks>
        public string? ReadAdmissionKind(Guid localInstanceId, Guid operationId)
        {
            Check();
            var row = admissions.FindById(AdmissionKey(localInstanceId, operationId));
            if (row is null)
                return null;
            return row["RequestKind"].IsString ? row["RequestKind"].AsString
                : throw new InvalidDataException("Stored direct peer admission has no command kind.");
        }

        public DirectPeerControlAdmission? FindControl(Guid localInstanceId, Guid operationId)
        {
            Check();
            var row = admissions.FindById(AdmissionKey(localInstanceId, operationId));
            if (row is null)
                return null;

            var state = Find(ReadPeerId(row["ProposalId"]));
            var result = ReadPeerDocument(row["Result"]);
            if (state is null || !row["IntentDigest"].IsString || row["IntentDigest"].AsString.Length != 64 ||
                !row["IntentDigest"].AsString.All(char.IsAsciiHexDigit) || !row["RequestKind"].IsString ||
                !result["ProofKind"].IsInt32 || !result["Revision"].IsInt64 || !result["Status"].IsInt32 ||
                !result["LocallyApproved"].IsBoolean || !result["RemotelyApproved"].IsBoolean || !result["Delivered"].IsBoolean ||
                localInstanceId != state.Transcript.Initiator.InstanceId && localInstanceId != state.Transcript.Responder.InstanceId)
                throw InvalidControl();

            var revision = result["Revision"].AsInt64;
            var kind = (DirectPeerProofKind)result["ProofKind"].AsInt32;
            var status = (DirectPeerProposalStatus)result["Status"].AsInt32;
            var delivered = result["Delivered"].AsBoolean;
            var sourceApproved = result["LocallyApproved"].AsBoolean;
            var peerApproved = result["RemotelyApproved"].AsBoolean;
            var expectedKind = kind == DirectPeerProofKind.Revoke ? nameof(RevokeDirectPeerAgreement) : nameof(DecideDirectPeerProposal);
            var validStatus = kind switch
            {
                DirectPeerProofKind.Approve => sourceApproved && (peerApproved ? status == DirectPeerProposalStatus.Accepted && state.HasReciprocalConsent
                    : status == DirectPeerProposalStatus.Pending),
                DirectPeerProofKind.Refuse => !sourceApproved && status == DirectPeerProposalStatus.Refused,
                DirectPeerProofKind.Revoke => sourceApproved && peerApproved && status == DirectPeerProposalStatus.Revoked && state.Revocation is not null,
                _ => false
            };
            var retained = state.FindProof(localInstanceId, kind);
            if (revision <= 1 || revision > state.Revision || !validStatus || !string.Equals(row["RequestKind"].AsString, expectedKind, StringComparison.Ordinal) ||
                retained is null && !(kind == DirectPeerProofKind.Revoke && delivered))
                throw InvalidControl();

            var review = state.DescribeInitialOffer() with { Revision = revision, Status = status, LocallyApproved = sourceApproved, RemotelyApproved = peerApproved };
            return new(localInstanceId, operationId, row["IntentDigest"].AsString, kind,
                new(review, status == DirectPeerProposalStatus.Accepted ? review.ProposalId : null), delivered);
        }

        public void AddControl(DirectPeerControlAdmission admission)
        {
            Check();
            var review = admission.Receipt.Review;
            admissions.Insert(new BsonDocument
            {
                ["_id"] = AdmissionKey(admission.LocalId, admission.OperationId),
                ["RequestKind"] = admission.Kind == DirectPeerProofKind.Revoke ? nameof(RevokeDirectPeerAgreement) : nameof(DecideDirectPeerProposal),
                ["IntentDigest"] = admission.IntentDigest,
                ["ProposalId"] = review.ProposalId,
                ["Result"] = new BsonDocument { ["ProofKind"] = (int)admission.Kind, ["Revision"] = review.Revision,
                    ["Status"] = (int)review.Status, ["LocallyApproved"] = review.LocallyApproved, ["RemotelyApproved"] = review.RemotelyApproved,
                    ["Delivered"] = admission.Delivered }
            });
        }

        public IReadOnlyList<Guid> PendingControlIds(Guid localInstanceId)
        {
            Check();
            var prefix = $"{localInstanceId:N}:";
            List<Guid> ids = [];
            foreach (var row in admissions.FindAll())
            {
                if (!row["_id"].IsString || !row["_id"].AsString.StartsWith(prefix, StringComparison.Ordinal) ||
                    row["RequestKind"].AsString is not (nameof(DecideDirectPeerProposal) or nameof(RevokeDirectPeerAgreement)))
                    continue;
                var result = ReadPeerDocument(row["Result"]);
                if (!result["Delivered"].IsBoolean || !Guid.TryParseExact(row["_id"].AsString.AsSpan(prefix.Length), "N", out var id) || id == Guid.Empty)
                    throw InvalidControl();
                if (!result["Delivered"].AsBoolean)
                    ids.Add(id);
            }
            return ids;
        }

        public void ConfirmControl(Guid localInstanceId, Guid operationId) => MarkDelivered(localInstanceId, operationId);

        private static InvalidDataException InvalidControl() => new("Stored direct peer control admission is invalid.");
    }
}
