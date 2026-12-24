using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Native.Persistence;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

internal sealed record RegisteredMetadataDesktopOwner(NativeEntityKey? Mapping, ImmutableArray<NativeEntityKey> Albums);
internal sealed record RegisteredMetadataDesktopDecision(SettleRegisteredNativeMetadataConflict Command, Guid ResolutionOperationId);
internal sealed record RegisteredMetadataDesktopWork(RegisteredNativeEditAuthority Authority, RegisteredMetadataDesktopDecision Decision,
    NativeApprovedOperation? Apply, RegisteredNativeMetadataLocalProof? Proof, RegisteredNativeMetadataSettlementResult? Receipt);

public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string RegisteredMetadataDesktopSettlement = "RegisteredNativeMetadataSettlement";
    private const string RegisteredMetadataAuthorDisposition = "RegisteredMetadataAuthorDisposition";

    /// <summary>Reads the exact Desktop mapping and independently scoped Album keys for native metadata verification.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract never uses a Host numeric key to select a local Item or Album.</remarks>
    internal Task<Outcome<RegisteredMetadataDesktopOwner>> ReadRegisteredMetadataDesktopOwnerAsync(RegisteredNativeEditAuthority requested,
        Guid stable, NativeEntityKind kind, CancellationToken token) => OnLaneAsync<RegisteredMetadataDesktopOwner>(() =>
    {
        var scope = CheckRegisteredNativeEditAuthority(requested);
        return scope is Outcome<RegisteredNativeEditAuthority>.Success { Value: var authority } ?
            SuccessRecord(ReadRegisteredMetadataDesktopOwner(authority, stable, kind, token)) :
            NativeBaselineFailure<RegisteredNativeEditAuthority, RegisteredMetadataDesktopOwner>(scope);
    }, token);

    /// <summary>Retains the explicit Registered choice and measures any native operation before it can be submitted to stock beets.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation begins with exact active authorization, current local edition, and original held proof.</remarks>
    internal Task<Outcome<RegisteredMetadataDesktopWork>> PrepareRegisteredMetadataDesktopSettlementAsync(RegisteredNativeEditAuthority requested,
        RegisteredMetadataDesktopDecision decision, RegisteredNativeMetadataEdition observed, NativeApprovedOperation? approval, CancellationToken token) =>
        OnLaneAsync(() => Transact<RegisteredMetadataDesktopWork>(() =>
        {
            var scope = CheckRegisteredNativeEditAuthority(requested);
            if (scope is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var authority })
                return NativeBaselineFailure<RegisteredNativeEditAuthority, RegisteredMetadataDesktopWork>(scope);
            var review = decision.Command.Review.Token;
            var id = MetadataDesktopSettlementKey(authority, review.ConflictId);
            var pending = PendingRecords();
            if (pending.FindById(id) is { } old)
            {
                var known = ReadRegisteredMetadataDesktopWork(authority, old);
                if (known is not Outcome<RegisteredMetadataDesktopWork>.Success { Value: var prior })
                    return known;
                return DesktopMetadataCommandDigest(prior.Decision.Command) == DesktopMetadataCommandDigest(decision.Command)
                    ? SuccessRecord(prior) : RegisteredMetadataDesktopChanged<RegisteredMetadataDesktopWork>();
            }
            if (!RegisteredNativeMetadataSettlementProtocol.IsReview(review) || review.Access != authority.Access ||
                review.RecipientInstanceId != authority.Recipient || decision.ResolutionOperationId == Guid.Empty ||
                decision.ResolutionOperationId == review.Original.OperationId || pending.Exists(Query.And(Query.EQ("LibraryId", review.Original.LibraryId),
                    Query.EQ("OriginInstanceId", authority.Recipient), Query.EQ("OperationId", decision.ResolutionOperationId))) ||
                !NativeReplicaEnrollmentProtocol.IsScopeDigest(decision.Command.Review.HostSourceProof) || !review.Desktop.Matches(observed) ||
                !MatchesRegisteredMetadataLocalEdition(authority, review.StableEntityId, review.Kind, observed) ||
                !RegisteredMetadataOriginalIsHeld(authority, decision.Command.Review, token))
                return RegisteredMetadataDesktopChanged<RegisteredMetadataDesktopWork>();
            var shouldApply = decision.Command.Choice == RegisteredNativeAppConflictChoice.KeepHost && !observed.SameValue(review.Host);
            if (shouldApply != (approval is not null))
                return RegisteredMetadataDesktopChanged<RegisteredMetadataDesktopWork>();
            if (approval is not null)
            {
                var key = new NativeReplicaOperationKey(review.Original.LibraryId, authority.Access.Enrollment.AgreementId, authority.Recipient,
                    decision.ResolutionOperationId);
                var album = ReadDirectNativeEditMapping(authority.Binding, NativeEntityKind.Album, review.Host.StableAlbumId)?.NativeKey;
                var exact = RegisteredNativeMetadataSettlementProtocol.MakeIntent(key, authority.Binding.LocalCatalogId, review.StableEntityId,
                    review.Kind, observed, review.Host, album);
                if (exact is null || NativeApprovalDigest.Compute(exact) != approval.ApprovedIntentDigest)
                    return RegisteredMetadataDesktopChanged<RegisteredMetadataDesktopWork>();
                var journal = new NativeApplyJournalStorage(database).Prepare(approval, MatchesRegisteredSettlementDesktopOwner);
                if (journal is not { Failure: NativeJournalFailure.None, Value.State: NativeApplyState.Prepared })
                    return journal.Failure == NativeJournalFailure.None ? RegisteredMetadataDesktopChanged<RegisteredMetadataDesktopWork>() :
                        NativeBaselineFailure<NativeApplyRecord, RegisteredMetadataDesktopWork>(NativeJournalOutcome(journal));
            }
            pending.Insert(new BsonDocument
            {
                ["_id"] = id, ["LibraryId"] = review.Original.LibraryId, ["AgreementId"] = authority.Access.Enrollment.AgreementId,
                ["OriginInstanceId"] = authority.Recipient, ["OperationId"] = decision.ResolutionOperationId, ["State"] = "Prepared",
                ["CommandType"] = RegisteredMetadataDesktopSettlement, ["IntentDigest"] = DesktopMetadataCommandDigest(decision.Command),
                ["Payload"] = new BsonDocument
                {
                    ["Version"] = 1, ["SnapshotId"] = authority.Access.SnapshotId, ["LocalCatalogId"] = authority.Binding.LocalCatalogId,
                    ["BindingRevision"] = authority.Binding.Revision,
                    ["Decision"] = JsonSerializer.Serialize(decision, RegisteredNativeMetadataDesktopJson.Default.RegisteredMetadataDesktopDecision),
                    ["NativeApprovalDigest"] = approval is null ? BsonValue.Null : new BsonValue(approval.ApprovedIntentDigest)
                }
            });
            return SuccessRecord(new RegisteredMetadataDesktopWork(authority, decision, approval, null, null));
        }, token), token);

    /// <summary>Reads only the original prepared choice and exact held progress, with proofs already committed if present.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation reopens both the staged local worker and the original successful Host disposition.</remarks>
    internal Task<Outcome<RegisteredMetadataDesktopWork?>> ReadRegisteredMetadataDesktopSettlementAsync(RegisteredNativeEditAuthority requested,
        Guid conflict, CancellationToken token) => OnLaneAsync<RegisteredMetadataDesktopWork?>(() =>
    {
        var scope = CheckRegisteredNativeEditAuthority(requested);
        if (scope is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var authority })
            return NativeBaselineFailure<RegisteredNativeEditAuthority, RegisteredMetadataDesktopWork?>(scope);
        var row = PendingRecords().FindById(MetadataDesktopSettlementKey(authority, conflict));
        if (row is null)
            return SuccessRecord<RegisteredMetadataDesktopWork?>(null);
        var read = ReadRegisteredMetadataDesktopWork(authority, row);
        return read is Outcome<RegisteredMetadataDesktopWork>.Success { Value: var work } ? SuccessRecord<RegisteredMetadataDesktopWork?>(work) :
            NativeBaselineFailure<RegisteredMetadataDesktopWork, RegisteredMetadataDesktopWork?>(read);
    }, token);

    /// <summary>Recovers only previously approved settlements on the active native catalog.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation does not need a sender to reissue the original held operation.</remarks>
    internal Task<Outcome<ImmutableArray<RegisteredMetadataDesktopWork>>> ReadPendingRegisteredMetadataSettlementsAsync(
        RegisteredNativeEditAuthority requested, CancellationToken token) => OnLaneAsync<ImmutableArray<RegisteredMetadataDesktopWork>>(() =>
    {
        var scope = CheckRegisteredNativeEditAuthority(requested);
        if (scope is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var authority })
            return NativeBaselineFailure<RegisteredNativeEditAuthority, ImmutableArray<RegisteredMetadataDesktopWork>>(scope);
        var pending = PendingRecords().Find(Query.And(Query.EQ("LibraryId", authority.Access.Enrollment.LibraryId),
            Query.EQ("AgreementId", authority.Access.Enrollment.AgreementId), Query.EQ("OriginInstanceId", authority.Recipient),
            Query.EQ("CommandType", RegisteredMetadataDesktopSettlement), Query.EQ("State", "Prepared")));
        var results = ImmutableArray.CreateBuilder<RegisteredMetadataDesktopWork>();
        foreach (var row in pending)
        {
            token.ThrowIfCancellationRequested();
            var read = ReadRegisteredMetadataDesktopWork(authority, row);
            if (read is not Outcome<RegisteredMetadataDesktopWork>.Success { Value: var work })
                return NativeBaselineFailure<RegisteredMetadataDesktopWork, ImmutableArray<RegisteredMetadataDesktopWork>>(read);
            results.Add(work);
        }
        return SuccessRecord(results.ToImmutable());
    }, token);

    /// <summary>Persists exact Desktop physical outcome or reviewed no-op proof before it can settle another owner.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories verifies the new worker marker instead of fabricating original apply.</remarks>
    internal Task<Outcome<RegisteredMetadataDesktopWork>> RecordRegisteredMetadataDesktopProofAsync(RegisteredMetadataDesktopWork prepared,
        RegisteredNativeMetadataEdition observed, NativeApplyVerification? verification, CancellationToken token) =>
        UpdatePreparedRegisteredMetadataDesktopAsync(prepared, (work, row) =>
        {
            if (work.Proof is not null)
                return SuccessRecord(work);
            var review = work.Decision.Command.Review.Token;
            if (!review.Desktop.Matches(observed) || (work.Apply is null) != (verification is null) ||
                !MatchesRegisteredMetadataLocalEdition(work.Authority, review.StableEntityId, review.Kind, observed))
                return RegisteredMetadataDesktopChanged<RegisteredMetadataDesktopWork>();
            var kind = RegisteredNativeMetadataSettlementProof.Observed;
            var accepted = observed;
            if (work.Apply is { } approval && verification is { } verified)
            {
                var actual = verified.Mutation;
                accepted = new(observed.NativeRevision + 1L, actual.NativeKey, actual.Record?.IdentityDigest ?? observed.NativeIdentity,
                    actual.Record is null ? null : review.Host.StableAlbumId, actual.Record);
                if (!RegisteredNativeMetadataSettlementProtocol.IsEdition(accepted, review.Kind) || !accepted.SameValue(review.Host) ||
                    NativeApplyJournalStorage.NativeEffectFailure(approval, verified) is not null)
                    return RegisteredMetadataDesktopChanged<RegisteredMetadataDesktopWork>();
                var current = work.Authority.Position;
                var progress = new NativeApplyCheckpoint(NativeApplyRoute.RegisteredLocalSettlement, work.Authority.Recipient,
                    work.Authority.Access.SnapshotId, current, current);
                var result = new NativeApplyJournalStorage(database).Commit(verified, progress,
                    (intent, _) => CommitRegisteredMetadataDesktopMapping(intent, actual));
                if (result.Failure != NativeJournalFailure.None)
                    return NativeBaselineFailure<NativeApplyRecord, RegisteredMetadataDesktopWork>(NativeJournalOutcome(result));
                kind = RegisteredNativeMetadataSettlementProof.Applied;
            }
            var proof = new RegisteredNativeMetadataLocalProof(kind, accepted, work.Apply, verification?.Mutation);
            row["Payload"].AsDocument["LocalProof"] = JsonSerializer.Serialize(proof, RegisteredNativeMetadataDesktopJson.Default.RegisteredNativeMetadataLocalProof);
            return PendingRecords().Update(row) ? SuccessRecord(work with { Proof = proof }) : RegisteredMetadataDesktopUnavailable<RegisteredMetadataDesktopWork>();
        }, token);

    /// <summary>Commits the distinct exact Host disposition or local result and the original blocked stream's progress together.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation advances only a single original position and emits no separate outbound edit.</remarks>
    internal Task<Outcome<RegisteredMetadataDesktopWork>> CommitRegisteredMetadataDesktopSettlementAsync(RegisteredMetadataDesktopWork prepared,
        RegisteredNativeMetadataSettlementReceipt? host, CancellationToken token) =>
        UpdatePreparedRegisteredMetadataDesktopAsync(prepared, (work, row) =>
        {
            if (work.Receipt is not null)
                return SuccessRecord(work);
            var decision = work.Decision;
            var wrapper = decision.Command.Review;
            var review = wrapper.Token;
            var localOnly = review.Location == RegisteredNativeMetadataConflictLocation.DesktopRecipient &&
                decision.Command.Choice == RegisteredNativeAppConflictChoice.KeepHost;
            if (localOnly != (host is null) || work.Proof is not { } desktop ||
                host is not null && !RegisteredNativeMetadataSettlementProtocol.IsReceipt(MetadataDesktopHostRequest(work), host))
                return RegisteredMetadataDesktopChanged<RegisteredMetadataDesktopWork>();
            var library = review.Original.LibraryId;
            long? through = null;
            if (wrapper.Inbound is { } incoming)
            {
                if (review.HostPosition != incoming.ThroughPosition || work.Authority.Position != incoming.AfterPosition ||
                    !RegisteredMetadataOriginalIsHeld(work.Authority, wrapper, token))
                    return RegisteredMetadataDesktopChanged<RegisteredMetadataDesktopWork>();
                var checkpoint = CatalogCheckpoint(library);
                if (SaveReplicaCheckpoint(library, work.Authority.Recipient, incoming.ThroughPosition, snapshotRequired: false, checkpoint)
                        is not Outcome<ReplicationState>.Success ||
                    FinishPlaylistRecipientLineage(work.Authority, incoming) is not Outcome<bool>.Success)
                    return RegisteredMetadataDesktopUnavailable<RegisteredMetadataDesktopWork>();
                var pending = PendingRecords();
                var source = incoming.MetadataSettlement is { } successor ? RegisteredMetadataSuccessorId(work.Authority, successor) :
                    RegisteredInboundOperationId(RegisteredInboundOperation(work.Authority, incoming));
                var admission = pending.FindById(source);
                if (admission is null)
                    return RegisteredMetadataDesktopUnavailable<RegisteredMetadataDesktopWork>();
                admission["State"] = "Resolved";
                if (!pending.Update(admission))
                    return RegisteredMetadataDesktopUnavailable<RegisteredMetadataDesktopWork>();
                through = incoming.ThroughPosition;
            }
            else if (host is not null && wrapper.Author is { } author)
            {
                var source = review.Original;
                var outgoing = ReadNativeDelivery(library, review.Access.Enrollment.AgreementId, work.Authority.Recipient, work.Authority.Host,
                    author.Position, out var raw, token);
                if (outgoing is not Outcome<NativeEditDelivery?>.Success { Value: { } exact } || raw is not { } stored ||
                    exact.Key.OperationId != source.OperationId || exact.Approval.ApprovedIntentDigest != review.OriginalApprovalDigest ||
                    exact.AcknowledgedNativeRevision is not null || !stored.Target[RegisteredMetadataAuthorDisposition].IsNull)
                    return RegisteredMetadataDesktopChanged<RegisteredMetadataDesktopWork>();
                stored.Target[RegisteredMetadataAuthorDisposition] = JsonSerializer.Serialize(host,
                    RegisteredNativeMetadataSettlementJson.Default.RegisteredNativeMetadataSettlementReceipt);
                if (!database.GetCollection<BsonDocument>(NativeEditOutboxCollection).Update(stored.Row))
                    return RegisteredMetadataDesktopUnavailable<RegisteredMetadataDesktopWork>();
            }
            else
            {
                return RegisteredMetadataDesktopChanged<RegisteredMetadataDesktopWork>();
            }
            var receipt = new RegisteredNativeMetadataSettlementResult(decision.ResolutionOperationId, review.Original, review.ConflictId,
                decision.Command.Choice, desktop, host, through);
            row["State"] = "Completed";
            row["Payload"].AsDocument["Result"] = JsonSerializer.Serialize(receipt, RegisteredNativeMetadataDesktopJson.Default.RegisteredNativeMetadataSettlementResult);
            return PendingRecords().Update(row) ? SuccessRecord(work with { Receipt = receipt }) : RegisteredMetadataDesktopUnavailable<RegisteredMetadataDesktopWork>();
        }, token);

    internal static ResolveRegisteredNativeMetadataSettlement MetadataDesktopHostRequest(RegisteredMetadataDesktopWork work)
    {
        var decision = work.Decision;
        var review = decision.Command.Review;
        var local = review.Token.Location == RegisteredNativeMetadataConflictLocation.HostAuthor && decision.Command.Choice == RegisteredNativeAppConflictChoice.KeepHost
            ? work.Proof : null;
        return new(review.Token, decision.ResolutionOperationId, decision.Command.Choice, review.HostSourceProof, review.Author, local);
    }

    /// <summary>Checks whether an exact authenticated Host successor is an already verified own settlement echo.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation accepts only the hashed corresponding owner receipt on own replay.</remarks>
    private bool OwnRegisteredMetadataSettlementEcho(RegisteredNativeEditAuthority authority, RegisteredNativeMetadataSettlementPublication published)
    {
        if (published.OriginInstanceId != authority.Recipient)
            return false;
        var rows = PendingRecords().Find(Query.And(Query.EQ("LibraryId", published.LibraryId), Query.EQ("OriginInstanceId", authority.Recipient),
            Query.EQ("CommandType", RegisteredMetadataDesktopSettlement), Query.EQ("OperationId", published.OperationId)));
        return rows.Any(row => ReadRegisteredMetadataDesktopWork(authority, row) is Outcome<RegisteredMetadataDesktopWork>.Success
            { Value.Receipt.Host: { } receipt } && receipt.PublishedHostPosition == published.HostPosition &&
            receipt.RequestDigest == published.RequestDigest && receipt.Verified.Matches(published.Accepted));
    }

    private Task<Outcome<RegisteredMetadataDesktopWork>> UpdatePreparedRegisteredMetadataDesktopAsync(RegisteredMetadataDesktopWork requested,
        Func<RegisteredMetadataDesktopWork, BsonDocument, Outcome<RegisteredMetadataDesktopWork>> update, CancellationToken token) =>
        OnLaneAsync(() => Transact<RegisteredMetadataDesktopWork>(() =>
        {
            var scope = CheckRegisteredNativeEditAuthority(requested.Authority);
            if (scope is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var authority })
                return NativeBaselineFailure<RegisteredNativeEditAuthority, RegisteredMetadataDesktopWork>(scope);
            var row = PendingRecords().FindById(MetadataDesktopSettlementKey(authority, requested.Decision.Command.Review.Token.ConflictId));
            if (row is null)
                return RegisteredMetadataDesktopUnavailable<RegisteredMetadataDesktopWork>();
            var read = ReadRegisteredMetadataDesktopWork(authority, row);
            return read is Outcome<RegisteredMetadataDesktopWork>.Success { Value: var work } &&
                work.Decision.ResolutionOperationId == requested.Decision.ResolutionOperationId &&
                DesktopMetadataCommandDigest(work.Decision.Command) == DesktopMetadataCommandDigest(requested.Decision.Command)
                ? update(work, row) : RegisteredMetadataDesktopChanged<RegisteredMetadataDesktopWork>();
        }, token), token);

    private Outcome<RegisteredMetadataDesktopWork> ReadRegisteredMetadataDesktopWork(RegisteredNativeEditAuthority authority, BsonDocument row)
    {
        if (!row["Payload"].IsDocument || !RegisteredRevocationText(row, "CommandType", RegisteredMetadataDesktopSettlement) ||
            !NativeBaselineGuid(row["LibraryId"], authority.Access.Enrollment.LibraryId) ||
            !NativeBaselineGuid(row["AgreementId"], authority.Access.Enrollment.AgreementId) || !NativeBaselineGuid(row["OriginInstanceId"], authority.Recipient))
            return RegisteredMetadataDesktopUnavailable<RegisteredMetadataDesktopWork>();
        var payload = row["Payload"].AsDocument;
        if (!payload["Version"].IsInt32 || payload["Version"].AsInt32 != 1 || !NativeBaselineGuid(payload["SnapshotId"], authority.Access.SnapshotId) ||
            !NativeBaselineGuid(payload["LocalCatalogId"], authority.Binding.LocalCatalogId) || !payload["BindingRevision"].IsInt64 ||
            payload["BindingRevision"].AsInt64 != authority.Binding.Revision ||
            ReadPersistedNativeRating(payload["Decision"], RegisteredNativeMetadataDesktopJson.Default.RegisteredMetadataDesktopDecision) is not { } decision ||
            decision.Command.Review.Token.Access != authority.Access || !NativeBaselineGuid(row["OperationId"], decision.ResolutionOperationId) ||
            !RegisteredRevocationText(row, "IntentDigest", DesktopMetadataCommandDigest(decision.Command)) ||
            !RegisteredRevocationText(row, "_id", MetadataDesktopSettlementKey(authority, decision.Command.Review.Token.ConflictId)))
            return RegisteredMetadataDesktopUnavailable<RegisteredMetadataDesktopWork>();
        NativeApprovedOperation? apply = null;
        NativeApplyRecord? operation = null;
        if (!payload["NativeApprovalDigest"].IsNull)
        {
            var key = new NativeReplicaOperationKey(authority.Access.Enrollment.LibraryId, authority.Access.Enrollment.AgreementId, authority.Recipient,
                decision.ResolutionOperationId);
            var saved = new NativeApplyJournalStorage(database).Read(key);
            if (saved is not { Failure: NativeJournalFailure.None, Value: { } original } ||
                !RegisteredRevocationText(payload, "NativeApprovalDigest", original.Approval.ApprovedIntentDigest))
                return RegisteredMetadataDesktopUnavailable<RegisteredMetadataDesktopWork>();
            operation = original;
            apply = original.Approval;
        }
        var proof = ReadPersistedNativeRating(payload["LocalProof"], RegisteredNativeMetadataDesktopJson.Default.RegisteredNativeMetadataLocalProof);
        if (proof is not null && (!RegisteredNativeMetadataSettlementProtocol.IsEdition(proof.Verified, decision.Command.Review.Token.Kind) ||
            (operation is null ? proof.Proof != RegisteredNativeMetadataSettlementProof.Observed ||
                !proof.Verified.Matches(decision.Command.Review.Token.Desktop) :
                proof.Proof != RegisteredNativeMetadataSettlementProof.Applied ||
                operation.State != NativeApplyState.Applied || operation.Verification is not { } verified ||
                proof.Approval?.ApprovedIntentDigest != apply?.ApprovedIntentDigest || proof.Readback is null ||
                !NativeApplyJournalStorage.WriteMutation(proof.Readback).Equals(NativeApplyJournalStorage.WriteMutation(verified.Mutation)))))
            return RegisteredMetadataDesktopUnavailable<RegisteredMetadataDesktopWork>();
        var receipt = ReadPersistedNativeRating(payload["Result"], RegisteredNativeMetadataDesktopJson.Default.RegisteredNativeMetadataSettlementResult);
        if (RegisteredRevocationText(row, "State", "Prepared"))
            return receipt is null ? SuccessRecord(new RegisteredMetadataDesktopWork(authority, decision, apply, proof, null)) :
                RegisteredMetadataDesktopUnavailable<RegisteredMetadataDesktopWork>();
        return RegisteredRevocationText(row, "State", "Completed") && receipt is not null && proof is not null &&
            receipt.ResolutionOperationId == decision.ResolutionOperationId && receipt.Choice == decision.Command.Choice &&
            receipt.Original == decision.Command.Review.Token.Original && receipt.ConflictId == decision.Command.Review.Token.ConflictId &&
            receipt.Desktop.Verified.Matches(proof.Verified)
            ? SuccessRecord(new RegisteredMetadataDesktopWork(authority, decision, apply, proof, receipt)) :
                RegisteredMetadataDesktopUnavailable<RegisteredMetadataDesktopWork>();
    }

    private bool RegisteredMetadataOriginalIsHeld(RegisteredNativeEditAuthority authority, RegisteredNativeMetadataSettlementReview wrapped,
        CancellationToken token)
    {
        var review = wrapped.Token;
        if (review.Location == RegisteredNativeMetadataConflictLocation.DesktopRecipient && wrapped.Inbound is { MetadataSettlement: { } source } inbound &&
            wrapped.Author is null && review.HostPosition == inbound.ThroughPosition && RegisteredMetadataSuccessorKey(authority, source) == review.Original &&
            RegisteredNativeMetadataSettlementProtocol.Digest(source) == wrapped.HostSourceProof)
        {
            return ReadRegisteredMetadataSuccessor(authority, inbound) is Outcome<RegisteredMetadataSuccessorState>.Success { Value.Conflict: { } held } &&
                held.ConflictId == review.ConflictId && held.OwningApprovalDigest == review.OwningApprovalDigest &&
                RegisteredNativeMetadataSettlementProtocol.Digest(held) == review.HeldEvidenceDigest;
        }
        if (review.Location == RegisteredNativeMetadataConflictLocation.DesktopRecipient && wrapped.Inbound is { } page &&
            page.Native is { } original && wrapped.Author is null && authority.Position == page.AfterPosition &&
            review.HostPosition == page.ThroughPosition && (original.HostApproval.Intent.Key with { AgreementId = authority.Access.Enrollment.AgreementId }) == review.Original &&
            RegisteredNativeMetadataSettlementProtocol.Digest(original) == wrapped.HostSourceProof)
        {
            var admitted = ReadRegisteredNativeInbound(authority, page);
            return admitted is Outcome<RegisteredNativeEditAdmission>.Success { Value.Journal: { State: NativeApplyState.Conflict } journal } &&
                RegisteredNativeEditConflict.FromJournal(journal, page.ThroughPosition, original.Receipt.OriginalApprovalDigest) is { } held &&
                held.ConflictId == review.ConflictId && held.OwningApprovalDigest == review.OwningApprovalDigest &&
                RegisteredNativeMetadataSettlementProtocol.Digest(held) == review.HeldEvidenceDigest;
        }
        if (review.Location != RegisteredNativeMetadataConflictLocation.HostAuthor || wrapped.Author is not { } author || wrapped.Inbound is not null ||
            review.AuthorPosition != author.Position)
            return false;
        var body = ReadNativeDelivery(review.Original.LibraryId, review.Access.Enrollment.AgreementId, authority.Recipient, authority.Host,
            author.Position, out var raw, token);
        return body is Outcome<NativeEditDelivery?>.Success { Value: { AcknowledgedNativeRevision: null } exact } &&
            raw is { } stored && stored.Target[RegisteredMetadataAuthorDisposition].IsNull &&
            ProjectRegisteredNativeAuthorEdit(authority, exact) is { } pinned &&
            RegisteredNativeEditJson.Fingerprint(new(authority.Access, pinned)) == RegisteredNativeEditJson.Fingerprint(new(authority.Access, author));
    }

    private RegisteredMetadataDesktopOwner ReadRegisteredMetadataDesktopOwner(RegisteredNativeEditAuthority authority, Guid stable,
        NativeEntityKind kind, CancellationToken token)
    {
        var owner = ReadDirectNativeEditMapping(authority.Binding, kind, stable);
        var albums = ImmutableArray.CreateBuilder<NativeEntityKey>();
        foreach (var row in database.GetCollection<BsonDocument>(NativeEntityKeys).Find(Query.And(
                     Query.EQ("LibraryId", authority.Binding.LibraryId), Query.EQ("EntityKind", nameof(NativeEntityKind.Album)))))
        {
            token.ThrowIfCancellationRequested();
            if (ReadNativeKey(row) is { } album && album.LocalCatalogId == authority.Binding.LocalCatalogId)
                albums.Add(album);
        }
        return new(owner, albums.ToImmutable());
    }

    private bool MatchesRegisteredMetadataLocalEdition(RegisteredNativeEditAuthority authority, Guid stable, NativeEntityKind kind,
        RegisteredNativeMetadataEdition expected)
    {
        var actual = ReadDirectNativeEditMapping(authority.Binding, kind, stable);
        return expected.NativeRevision == (actual?.LastObservedRevision ?? 0) && expected.NativeKey == actual?.NativeKey &&
            expected.NativeIdentity == actual?.NativeIdentityDigest;
    }

    private bool MatchesRegisteredSettlementDesktopOwner(NativeApplyIntent intent)
    {
        if (intent.Restoration is not { } restoration)
            return MatchesDesktopNativeApplyOwner(intent);
        var row = database.GetCollection<BsonDocument>(NativeEntityKeys).FindById(NativeEntityKeyId(intent.Key.LibraryId, intent.TargetKind, intent.StableEntityId));
        return restoration.Matches(intent) && row is not null && ReadNativeKey(row) is { } reserved &&
            reserved.LocalCatalogId == intent.LocalCatalogId && restoration.RetiredNativeKey == reserved.NativeKey &&
            restoration.RetiredNativeRevision == reserved.LastObservedRevision && restoration.RetiredIdentityDigest == reserved.NativeIdentityDigest;
    }

    private string? CommitRegisteredMetadataDesktopMapping(NativeApplyIntent intent, NativeMutationReadback verified)
    {
        if (intent.Restoration is null)
            return CommitDesktopNativeApplyMapping(intent, verified, out _);
        if (!MatchesRegisteredSettlementDesktopOwner(intent) || verified.Record is not { } actual)
            return "registered-native-metadata-restoration-owner-changed";
        var keys = database.GetCollection<BsonDocument>(NativeEntityKeys);
        if (keys.Find(Query.EQ("NativeKey", actual.NativeKey)).Any(row => ReadNativeKey(row) is { } other &&
            other.LibraryId == intent.Key.LibraryId && other.LocalCatalogId == intent.LocalCatalogId && other.EntityKind == intent.TargetKind &&
            other.StableEntityId != intent.StableEntityId))
            return "registered-native-metadata-restoration-owner-changed";
        var mapping = new NativeEntityKey(intent.Key.LibraryId, intent.TargetKind, intent.StableEntityId, intent.LocalCatalogId,
            actual.NativeKey, intent.Restoration.RetiredNativeRevision + 1L, actual.IdentityDigest);
        return keys.Update(WriteNativeKey(mapping)) ? null : "registered-native-metadata-restoration-owner-changed";
    }

    private static string MetadataDesktopSettlementKey(RegisteredNativeEditAuthority owner, Guid conflict) =>
        $"registered-native-metadata-settlement/{owner.Access.Enrollment.LibraryId:N}/{owner.Access.Enrollment.AgreementId:N}/{owner.Recipient:N}/{conflict:N}";

    private static string DesktopMetadataCommandDigest(SettleRegisteredNativeMetadataConflict command) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(command, RegisteredNativeMetadataDesktopJson.Default.SettleRegisteredNativeMetadataConflict)));

    /// <summary>Compares the entire immutable user-approved decision across independent JSON reads.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation permits exact retry with the originally prepared operation only.</remarks>
    internal static bool SameRegisteredMetadataDesktopCommand(SettleRegisteredNativeMetadataConflict left, SettleRegisteredNativeMetadataConflict right) =>
        DesktopMetadataCommandDigest(left) == DesktopMetadataCommandDigest(right);

    private static Outcome<T> RegisteredMetadataDesktopChanged<T>() => new Outcome<T>.Conflict("registered-native-metadata-settlement-version-changed", null);
    private static Outcome<T> RegisteredMetadataDesktopUnavailable<T>() => new Outcome<T>.DependencyFailure("registered-native-metadata-settlement-receipt-unavailable", false);
}

[JsonSerializable(typeof(RegisteredMetadataDesktopDecision))]
[JsonSerializable(typeof(SettleRegisteredNativeMetadataConflict))]
[JsonSerializable(typeof(RegisteredNativeMetadataSettlementResult))]
[JsonSerializable(typeof(RegisteredNativeMetadataLocalProof))]
internal sealed partial class RegisteredNativeMetadataDesktopJson : JsonSerializerContext;
