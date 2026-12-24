using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Persistence;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Persists direct peer consent inside the existing desktop LiteDB transaction lane.</summary>
/// <remarks>2026-11-29: Store reciprocal approval and revocation for FR-PEERSYNC-001#ac-mutual-agreement and TR-PEERSYNC-ARCH-001#ac-scoped-effects.</remarks>
public sealed partial class LiteDbDesktopPlaylistStore : IWriteUnitOfWork<IDirectPeerAgreementRepository>, IWriteUnitOfWork<IDirectPeerBaselineRepository>,
    IWriteUnitOfWork<IDirectPeerRecordRepository>
{
    Task<Outcome<TResult>> IWriteUnitOfWork<IDirectPeerAgreementRepository>.ExecuteAsync<TResult>(
        Func<IDirectPeerAgreementRepository, Outcome<TResult>> write, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(write);
        return OnLaneAsync(() => TransactPeerAgreement(write, token), token);
    }

    private Outcome<TResult> TransactPeerAgreement<TResult>(Func<DirectPeerAgreements, Outcome<TResult>> write, CancellationToken token)
    {
        try
        {
            return Transact(() =>
            {
                var repository = new DirectPeerAgreements(database);
                try { return write(repository); }
                finally { repository.Close(); }
            }, token);
        }
        catch (InvalidDataException)
        {
            return new Outcome<TResult>.DependencyFailure("direct-peer-store-invalid", false);
        }
    }

    private sealed partial class DirectPeerAgreements(ILiteDatabase database) : IDirectPeerAgreementRepository, IDirectPeerBaselineRepository,
        IDirectPeerRecordRepository
    {
        private readonly ILiteCollection<BsonDocument> proposals = database.GetCollection<BsonDocument>("direct_peer_proposals");
        private readonly ILiteCollection<BsonDocument> agreements = database.GetCollection<BsonDocument>("direct_peer_agreements");
        private readonly ILiteCollection<BsonDocument> admissions = database.GetCollection<BsonDocument>("direct_peer_admissions");
        private readonly int thread = Environment.CurrentManagedThreadId;
        private bool active = true;

        public DirectPeerAgreementState? Find(Guid proposalId)
        {
            Check();
            var proposal = proposals.FindById(proposalId);
            var agreement = agreements.FindById(proposalId);
            if (proposal is null && agreement is null)
                return null;
            try
            {
                if (proposal is null)
                    throw new InvalidDataException("Stored agreement is missing its consent transcript.");
                var state = ReadDirectProposal(proposal);
                if (state.HasReciprocalConsent != (agreement is not null) || agreement is not null && !Matches(state, agreement))
                    throw new InvalidDataException("Stored agreement does not match the durable proposal.");
                return state;
            }
            catch (InvalidCastException failure)
            {
                throw new InvalidDataException("Stored direct peer agreement has an invalid field type.", failure);
            }
            catch (ArgumentOutOfRangeException failure)
            {
                throw new InvalidDataException("Stored direct peer agreement has an invalid field value.", failure);
            }
        }

        public IReadOnlyList<DirectPeerAgreementState> List()
        {
            Check();
            // Visit both collections so a missing proposal cannot hide an orphaned agreement.
            var ids = proposals.FindAll().Concat(agreements.FindAll()).Select(row => ReadPeerId(row["_id"])).Distinct().Order();
            return [.. ids.Select(id => Find(id) ?? throw new InvalidDataException("Stored direct peer consent disappeared on its read lane."))];
        }

        public DirectPeerOfferAdmission? FindOffer(Guid localInstanceId, Guid operationId)
        {
            Check();
            var row = admissions.FindById(AdmissionKey(localInstanceId, operationId));
            if (row is null)
                return null;

            var result = ReadPeerDocument(row["Result"]);
            var proposal = Find(operationId);
            var candidate = ReadPeerId(result["CandidateId"]);
            var ticket = ReadPeerBytes(result["ResponderTicket"]);
            if (!row["RequestKind"].IsString || !string.Equals(row["RequestKind"].AsString, "CreateDirectPeerProposal", StringComparison.Ordinal) ||
                ReadPeerId(row["ProposalId"]) != operationId || proposal is null || proposal.Transcript.Initiator.InstanceId != localInstanceId ||
                candidate == Guid.Empty || !result["CandidateRevision"].IsInt64 || result["CandidateRevision"].AsInt64 <= 0 ||
                !result["Delivered"].IsBoolean || !row["IntentDigest"].IsString ||
                !DirectPeerAgreementProof.VerifyOfferTicket(proposal.TermsDigest, proposal.Transcript.Responder, ticket))
                throw new InvalidDataException("Stored direct peer command admission is invalid.");

            var revision = result["CandidateRevision"].AsInt64;
            var digest = DirectPeerAgreementProof.GetOfferIntentDigest(new(candidate, revision, proposal.Transcript.Terms));
            if (!string.Equals(row["IntentDigest"].AsString, digest, StringComparison.Ordinal))
                throw new InvalidDataException("Stored direct peer command intent does not match its immutable fields.");
            return new(candidate, revision, digest, proposal, ticket, result["Delivered"].AsBoolean);
        }

        public void AddOffer(DirectPeerOfferAdmission offer)
        {
            Check();
            var transcript = offer.Proposal.Transcript;
            admissions.Insert(new BsonDocument
            {
                ["_id"] = AdmissionKey(transcript.Initiator.InstanceId, transcript.ProposalId),
                ["RequestKind"] = "CreateDirectPeerProposal",
                ["IntentDigest"] = offer.IntentDigest,
                ["ProposalId"] = transcript.ProposalId,
                ["Result"] = new BsonDocument { ["CandidateId"] = offer.CandidateId, ["CandidateRevision"] = offer.CandidateRevision,
                    ["ResponderTicket"] = offer.ResponderTicket.ToArray(), ["Delivered"] = offer.Delivered }
            });
        }

        public void ConfirmOffer(Guid localInstanceId, Guid operationId) => MarkDelivered(localInstanceId, operationId);

        private void MarkDelivered(Guid localInstanceId, Guid operationId)
        {
            Check();
            var row = admissions.FindById(AdmissionKey(localInstanceId, operationId)) ??
                throw new InvalidDataException("Stored direct peer admission disappeared when confirming delivery.");
            ReadPeerDocument(row["Result"])["Delivered"] = true;
            if (!admissions.Update(row))
                throw new InvalidDataException("The direct peer delivery receipt could not be saved.");
        }

        private static string AdmissionKey(Guid localInstanceId, Guid operationId) => $"{localInstanceId:N}:{operationId:N}";

        public bool TrySave(DirectPeerAgreementState state)
        {
            Check();
            var current = proposals.FindById(state.Transcript.ProposalId);
            if (current is null ? state.Revision != 1 : !CanAdvance(current, state))
                return false;
            proposals.Upsert(WriteDirectProposal(state));
            if (state.HasReciprocalConsent)
                agreements.Upsert(WriteDirectAgreement(state, agreements.FindById(state.Transcript.ProposalId)));
            if (state.Revocation is not null && state.Transcript.Terms.IsCompleteNativeReplica)
            {
                var replicas = database.GetCollection<BsonDocument>(NativeReplicaBindings);
                var id = NativeReplicaEnrollmentId(state.Transcript.Terms.LibraryId, state.Transcript.ProposalId);
                if (replicas.FindById(id) is { } replica)
                {
                    replica["State"] = "Revoked";
                    replica["ApprovalRevision"] = state.Revision;
                    if (!replicas.Update(replica))
                        throw new InvalidDataException("The native replica consent could not be revoked.");
                }
            }
            return true;
        }

        public void Close() => active = false;

        private void Check()
        {
            if (!active || Environment.CurrentManagedThreadId != thread)
                throw new InvalidOperationException("The direct peer repository is scoped to its active write transaction.");
        }
    }

    private static bool CanAdvance(BsonDocument current, DirectPeerAgreementState state)
    {
        if (!current["RevocationProof"].IsNull || current["Revision"].AsInt64 != state.Revision - 1 ||
            !string.Equals(current["ScopeDigest"].AsString, state.TermsDigest, StringComparison.Ordinal))
            return false;
        var decisions = ReadPeerDocument(current["Decisions"]);
        return KeepsDecision(ReadDirectProof(decisions["InitiatorDecision"]), state.InitiatorDecision) &&
            KeepsDecision(ReadDirectProof(decisions["ResponderDecision"]), state.ResponderDecision);
    }

    private static bool KeepsDecision(DirectPeerSignedProof? current, DirectPeerSignedProof? next) => current is null ||
        (next is not null && current.SignerId == next.SignerId && current.Kind == next.Kind &&
        string.Equals(current.TermsDigest, next.TermsDigest, StringComparison.Ordinal) && current.Signature.AsSpan().SequenceEqual(next.Signature.AsSpan()));

    private static BsonDocument WriteDirectProposal(DirectPeerAgreementState state) => new()
    {
        ["_id"] = state.Transcript.ProposalId,
        ["LibraryId"] = state.Transcript.Terms.LibraryId,
        ["InitiatorId"] = state.Transcript.Initiator.InstanceId,
        ["ResponderId"] = state.Transcript.Responder.InstanceId,
        ["BaselineSourceId"] = state.Transcript.Terms.BaselineSourceId,
        ["PeerKeys"] = new BsonDocument { ["Initiator"] = state.Transcript.Initiator.SubjectPublicKeyInfo.ToArray(), ["Responder"] = state.Transcript.Responder.SubjectPublicKeyInfo.ToArray() },
        ["Nonces"] = new BsonDocument { ["Initiator"] = state.Transcript.InitiatorNonce.ToArray(), ["Responder"] = state.Transcript.ResponderNonce.ToArray() },
        ["AllowedRecordKinds"] = (int)state.Transcript.Terms.RecordKinds,
        ["RecordDirections"] = (int)state.Transcript.Terms.RecordDirections,
        ["AudioDirections"] = (int)state.Transcript.Terms.AudioDirections,
        ["ScopeDigest"] = state.TermsDigest,
        ["ExpiresAtUtcTicks"] = state.Transcript.ExpiresAtUtc.UtcTicks,
        ["Decisions"] = new BsonDocument { ["InitiatorDecision"] = WriteDirectProof(state.InitiatorDecision), ["ResponderDecision"] = WriteDirectProof(state.ResponderDecision) },
        ["Revision"] = state.Revision,
        ["RevocationProof"] = WriteDirectProof(state.Revocation)
    };

    private static DirectPeerAgreementState ReadDirectProposal(BsonDocument row)
    {
        var keys = ReadPeerDocument(row["PeerKeys"]);
        var nonces = ReadPeerDocument(row["Nonces"]);
        var decisions = ReadPeerDocument(row["Decisions"]);
        DirectPeerProposalTranscript transcript = new(ReadPeerId(row["_id"]),
            new(ReadPeerId(row["InitiatorId"]), ReadPeerBytes(keys["Initiator"])), new(ReadPeerId(row["ResponderId"]), ReadPeerBytes(keys["Responder"])),
            ReadPeerBytes(nonces["Initiator"]), ReadPeerBytes(nonces["Responder"]),
            new(ReadPeerId(row["LibraryId"]), ReadPeerId(row["BaselineSourceId"]), (DirectPeerRecordKinds)row["AllowedRecordKinds"].AsInt32,
                (DirectPeerDirections)row["RecordDirections"].AsInt32, (DirectPeerDirections)row["AudioDirections"].AsInt32),
            new DateTimeOffset(row["ExpiresAtUtcTicks"].AsInt64, TimeSpan.Zero));
        var state = DirectPeerAgreementState.Restore(transcript, row["ScopeDigest"].AsString, row["Revision"].AsInt64,
            ReadDirectProof(decisions["InitiatorDecision"]), ReadDirectProof(decisions["ResponderDecision"]), ReadDirectProof(row["RevocationProof"]));
        return state is Outcome<DirectPeerAgreementState>.Success accepted
            ? accepted.Value : throw new InvalidDataException("Stored direct peer signatures or proposal digest do not match.");
    }

    private static BsonDocument WriteDirectAgreement(DirectPeerAgreementState state, BsonDocument? previous)
    {
        var document = previous ?? new BsonDocument();
        document["_id"] = state.Transcript.ProposalId;
        document["LibraryId"] = state.Transcript.Terms.LibraryId;
        document["InitiatorId"] = state.Transcript.Initiator.InstanceId;
        document["ResponderId"] = state.Transcript.Responder.InstanceId;
        document["ScopeDigest"] = state.TermsDigest;
        document["Revision"] = state.Revision;
        document["State"] = state.IsActive ? "Active" : "Revoked";
        return document;
    }

    private static bool Matches(DirectPeerAgreementState state, BsonDocument row) =>
        ReadPeerId(row["LibraryId"]) == state.Transcript.Terms.LibraryId && ReadPeerId(row["InitiatorId"]) == state.Transcript.Initiator.InstanceId &&
        ReadPeerId(row["ResponderId"]) == state.Transcript.Responder.InstanceId && row["Revision"].AsInt64 == state.Revision &&
        string.Equals(row["ScopeDigest"].AsString, state.TermsDigest, StringComparison.Ordinal) &&
        string.Equals(row["State"].AsString, state.IsActive ? "Active" : "Revoked", StringComparison.Ordinal);

    private static BsonValue WriteDirectProof(DirectPeerSignedProof? proof) => proof is null ? BsonValue.Null : new BsonDocument
    {
        ["SignerId"] = proof.SignerId, ["Kind"] = (int)proof.Kind, ["TermsDigest"] = proof.TermsDigest, ["Signature"] = proof.Signature.ToArray()
    };

    private static DirectPeerSignedProof? ReadDirectProof(BsonValue value)
    {
        if (value.IsNull)
            return null;
        var proof = ReadPeerDocument(value);
        return new(ReadPeerId(proof["SignerId"]), (DirectPeerProofKind)proof["Kind"].AsInt32, proof["TermsDigest"].AsString,
            ReadPeerBytes(proof["Signature"]));
    }

    private static BsonDocument ReadPeerDocument(BsonValue value) => value.IsDocument
        ? value.AsDocument : throw new InvalidDataException("Stored direct peer field must be a document.");

    private static Guid ReadPeerId(BsonValue value) => value.IsGuid
        ? value.AsGuid : throw new InvalidDataException("Stored direct peer identity must be a UUID.");

    private static ImmutableArray<byte> ReadPeerBytes(BsonValue value) => value.IsBinary && value.AsBinary.Length <= 256
        ? [.. value.AsBinary] : throw new InvalidDataException("Stored direct peer proof field has an invalid binary representation.");
}
