using System.Text.Json;
using System.Text.Json.Serialization;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Native.Persistence;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

internal sealed record RegisteredMetadataSuccessorState(RegisteredNativeEditAuthority Authority, BsonDocument? Row,
    NativeApplyRecord? Journal, RegisteredNativeEditConflict? Conflict);

public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string RegisteredMetadataSuccessorCommand = "RegisteredNativeMetadataSuccessor";

    /// <summary>Reopens one immutable ordered Host metadata resolution under the active owning Desktop enrollment.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation never recovers a different winning edition from the same position.</remarks>
    internal Task<Outcome<RegisteredMetadataSuccessorState>> ReadRegisteredMetadataSuccessorAsync(RegisteredNativeEditAuthority owner,
        RegisteredNativeEditPage page, CancellationToken token) => OnLaneAsync(() => ReadRegisteredMetadataSuccessor(owner, page), token);

    /// <summary>Records the exact predecessor, verified mapped edition and local approval before a foreign settlement can write.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories makes local worker recovery and immutable source proof one admission.</remarks>
    internal Task<Outcome<RegisteredMetadataSuccessorState>> PrepareRegisteredMetadataSuccessorAsync(RegisteredNativeEditAuthority owner,
        RegisteredNativeEditPage page, RegisteredNativeMetadataEdition observed, NativeApprovedOperation approval, CancellationToken token) =>
        OnLaneAsync(() => Transact<RegisteredMetadataSuccessorState>(() =>
        {
            var read = ReadRegisteredMetadataSuccessor(owner, page);
            if (read is not Outcome<RegisteredMetadataSuccessorState>.Success { Value: var current } || current.Row is not null)
                return read;
            var source = page.MetadataSettlement!;
            var album = ReadDirectNativeEditMapping(current.Authority.Binding, NativeEntityKind.Album, source.Accepted.StableAlbumId)?.NativeKey;
            var exact = RegisteredNativeMetadataSettlementProtocol.MakeIntent(RegisteredMetadataSuccessorKey(current.Authority, source),
                current.Authority.Binding.LocalCatalogId, source.StableEntityId, source.Kind, observed, source.Accepted, album);
            if (!observed.SameValue(source.Previous) || exact is null || NativeApprovalDigest.Compute(exact) != approval.ApprovedIntentDigest ||
                !MatchesRegisteredMetadataLocalEdition(current.Authority, source.StableEntityId, source.Kind, observed))
                return RegisteredMetadataDesktopChanged<RegisteredMetadataSuccessorState>();
            var journal = new NativeApplyJournalStorage(database).Prepare(approval, MatchesRegisteredSettlementDesktopOwner);
            if (journal is not { Failure: NativeJournalFailure.None, Value.State: NativeApplyState.Prepared })
                return journal.Failure == NativeJournalFailure.None ? RegisteredMetadataDesktopChanged<RegisteredMetadataSuccessorState>() :
                    NativeBaselineFailure<NativeApplyRecord, RegisteredMetadataSuccessorState>(NativeJournalOutcome(journal));
            var row = RegisteredMetadataSuccessorRow(current.Authority, page, "Prepared", approval.ApprovedIntentDigest);
            PendingRecords().Insert(row);
            return SuccessRecord(current with { Row = row, Journal = journal.Value });
        }, token), token);

    /// <summary>Records independently observed competing native values without accepting the Host position.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation durably fences a foreign same-value effect and any stale native worker result.</remarks>
    internal Task<Outcome<ReplicationState>> HoldRegisteredMetadataSuccessorAsync(RegisteredNativeEditAuthority owner, RegisteredNativeEditPage page,
        RegisteredNativeMetadataEdition observed, CancellationToken token) => OnLaneAsync(() => Transact<ReplicationState>(() =>
    {
        var read = ReadRegisteredMetadataSuccessor(owner, page);
        if (read is not Outcome<RegisteredMetadataSuccessorState>.Success { Value: var current })
            return NativeBaselineFailure<RegisteredMetadataSuccessorState, ReplicationState>(read);
        if (current.Conflict is not null)
            return ReadReplicaState(page.LibraryId, current.Authority.Recipient, CatalogCheckpoint(page.LibraryId));
        var source = page.MetadataSettlement!;
        if (!MatchesRegisteredMetadataLocalEdition(current.Authority, source.StableEntityId, source.Kind, observed))
            return RegisteredMetadataDesktopChanged<ReplicationState>();
        var conflict = new RegisteredNativeEditConflict(Guid.NewGuid(), source.StableEntityId, source.Kind, page.ThroughPosition,
            source.RequestDigest, current.Journal?.Approval.ApprovedIntentDigest ?? RegisteredNativeMetadataSettlementProtocol.Digest(source),
            source.Previous.Record, source.Accepted.Record, new(observed.NativeKey ?? 0, source.Kind, observed.Record, observed.Record is null),
            source.Previous.NativeRevision, observed.NativeRevision);
        var receipt = current.Row ?? RegisteredMetadataSuccessorRow(current.Authority, page, "Held", conflict.OwningApprovalDigest);
        receipt["State"] = "Held";
        receipt["Payload"].AsDocument["Conflict"] = JsonSerializer.Serialize(conflict, RegisteredMetadataSuccessorJson.Default.RegisteredNativeEditConflict);
        PendingRecords().Upsert(receipt);
        return ReadReplicaState(page.LibraryId, current.Authority.Recipient, CatalogCheckpoint(page.LibraryId));
    }, token), token);

    /// <summary>Advances the exact Host position only after owning readback, exact originating receipt, or independent reviewed-equivalence proof.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation commits local mapping, typed source, playlist lineage and global cursor together.</remarks>
    internal Task<Outcome<ReplicationState>> CommitRegisteredMetadataSuccessorAsync(RegisteredNativeEditAuthority owner, RegisteredNativeEditPage page,
        RegisteredNativeMetadataEdition? observed, NativeApplyVerification? verified, CancellationToken token) =>
        OnLaneAsync(() => Transact<ReplicationState>(() =>
        {
            var read = ReadRegisteredMetadataSuccessor(owner, page);
            if (read is not Outcome<RegisteredMetadataSuccessorState>.Success { Value: var current })
                return NativeBaselineFailure<RegisteredMetadataSuccessorState, ReplicationState>(read);
            var authority = current.Authority;
            var source = page.MetadataSettlement!;
            if (current.Conflict is not null)
                return ReadReplicaState(page.LibraryId, authority.Recipient, CatalogCheckpoint(page.LibraryId));
            if (verified is not null)
            {
                if (current.Journal is not { State: NativeApplyState.Prepared } journal ||
                    NativeApplyJournalStorage.NativeEffectFailure(journal.Approval, verified) is not null)
                    return RegisteredMetadataDesktopChanged<ReplicationState>();
                var progress = RegisteredInboundCheckpoint(authority, page);
                var committed = new NativeApplyJournalStorage(database).Commit(verified, progress,
                    (intent, _) => CommitRegisteredMetadataDesktopMapping(intent, verified.Mutation));
                if (committed.Failure != NativeJournalFailure.None)
                    return NativeBaselineFailure<NativeApplyRecord, ReplicationState>(NativeJournalOutcome(committed));
            }
            else if (current.Journal is not null || (source.OriginInstanceId == authority.Recipient
                ? !OwnRegisteredMetadataSettlementEcho(authority, source)
                : observed is null || !observed.SameValue(source.Previous) || !observed.SameValue(source.Accepted) ||
                    !MatchesRegisteredMetadataLocalEdition(authority, source.StableEntityId, source.Kind, observed)))
            {
                return RegisteredMetadataDesktopChanged<ReplicationState>();
            }
            var row = current.Row ?? RegisteredMetadataSuccessorRow(authority, page, "Accepted", RegisteredNativeMetadataSettlementProtocol.Digest(source));
            row["State"] = "Accepted";
            PendingRecords().Upsert(row);
            var checkpoint = CatalogCheckpoint(page.LibraryId);
            var written = SaveReplicaCheckpoint(page.LibraryId, authority.Recipient, page.ThroughPosition, snapshotRequired: false, checkpoint);
            if (written is not Outcome<ReplicationState>.Success)
                return written;
            var lineage = FinishPlaylistRecipientLineage(authority, page);
            return lineage is Outcome<bool>.Success ? written : NativeBaselineFailure<bool, ReplicationState>(lineage);
        }, token), token);

    /// <summary>Requires exact scope, checkpoint, authorized source digest, and journal authority on every replay.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract refuses a new position, payload or Album scope for retained work.</remarks>
    private Outcome<RegisteredMetadataSuccessorState> ReadRegisteredMetadataSuccessor(RegisteredNativeEditAuthority requested,
        RegisteredNativeEditPage page)
    {
        var scope = CheckRegisteredNativeEditAuthority(requested);
        if (scope is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var owner })
            return NativeBaselineFailure<RegisteredNativeEditAuthority, RegisteredMetadataSuccessorState>(scope);
        if (page.MetadataSettlement is not { } source || !RegisteredNativeEditWire.IsPage(owner.Access, owner.Recipient, owner.Position, page))
            return RegisteredMetadataDesktopChanged<RegisteredMetadataSuccessorState>();
        if (source.OriginInstanceId == owner.Recipient)
            return OwnRegisteredMetadataSettlementEcho(owner, source)
                ? SuccessRecord(new RegisteredMetadataSuccessorState(owner, null, null, null))
                : RegisteredMetadataDesktopChanged<RegisteredMetadataSuccessorState>();
        var key = RegisteredMetadataSuccessorKey(owner, source);
        var row = PendingRecords().FindById(RegisteredMetadataSuccessorId(owner, source));
        var native = new NativeApplyJournalStorage(database).Read(key);
        if (native.Failure != NativeJournalFailure.None)
            return NativeBaselineFailure<NativeApplyRecord?, RegisteredMetadataSuccessorState>(NativeJournalOutcome(native));
        if (row is null)
            return native.Value is null ? SuccessRecord(new RegisteredMetadataSuccessorState(owner, null, null, null)) :
                RegisteredMetadataDesktopChanged<RegisteredMetadataSuccessorState>();
        if (!RegisteredRevocationText(row, "CommandType", RegisteredMetadataSuccessorCommand) || !row["State"].IsString ||
            row["Payload"] is not { IsDocument: true } body ||
            !NativeBaselineGuid(body["SnapshotId"], owner.Access.SnapshotId) || !NativeBaselineGuid(body["LocalCatalogId"], owner.Binding.LocalCatalogId) ||
            !NativeBaselineGuid(body["RecipientInstanceId"], owner.Recipient) || !body["HostPosition"].IsInt64 ||
            body["HostPosition"].AsInt64 != page.ThroughPosition ||
            !RegisteredRevocationText(body.AsDocument, "PublicationDigest", RegisteredNativeMetadataSettlementProtocol.Digest(source)) ||
            native.Value is { } journal && !RegisteredRevocationText(row, "IntentDigest", journal.Approval.ApprovedIntentDigest))
            return RegisteredMetadataDesktopChanged<RegisteredMetadataSuccessorState>();
        if (row["State"].AsString == "Prepared" && native.Value is { State: NativeApplyState.Prepared })
            return SuccessRecord(new RegisteredMetadataSuccessorState(owner, row, native.Value, null));
        var conflict = ReadRegisteredMetadataSuccessorConflict(row);
        return conflict is not null ? SuccessRecord(new RegisteredMetadataSuccessorState(owner, row, native.Value, conflict)) :
            RegisteredMetadataDesktopChanged<RegisteredMetadataSuccessorState>();
    }

    private static RegisteredNativeEditConflict? ReadRegisteredMetadataSuccessorConflict(BsonDocument row)
    {
        if (!RegisteredRevocationText(row, "State", "Held") || !row["Payload"].IsDocument || !row["Payload"]["Conflict"].IsString)
            return null;
        try { return JsonSerializer.Deserialize(row["Payload"]["Conflict"].AsString, RegisteredMetadataSuccessorJson.Default.RegisteredNativeEditConflict); }
        catch (JsonException) { return null; }
    }

    private static BsonDocument RegisteredMetadataSuccessorRow(RegisteredNativeEditAuthority owner, RegisteredNativeEditPage page, string state, string digest)
    {
        var source = page.MetadataSettlement!;
        return new BsonDocument
        {
            ["_id"] = RegisteredMetadataSuccessorId(owner, source), ["LibraryId"] = source.LibraryId, ["AgreementId"] = owner.Access.Enrollment.AgreementId,
            ["OriginInstanceId"] = source.OriginInstanceId, ["OperationId"] = source.OperationId, ["CommandType"] = RegisteredMetadataSuccessorCommand,
            ["State"] = state, ["IntentDigest"] = digest,
            ["Payload"] = new BsonDocument
            {
                ["Version"] = 1, ["LocalCatalogId"] = owner.Binding.LocalCatalogId, ["SnapshotId"] = owner.Access.SnapshotId,
                ["RecipientInstanceId"] = owner.Recipient, ["HostPosition"] = page.ThroughPosition,
                ["PublicationDigest"] = RegisteredNativeMetadataSettlementProtocol.Digest(source)
            }
        };
    }

    private static NativeReplicaOperationKey RegisteredMetadataSuccessorKey(RegisteredNativeEditAuthority owner, RegisteredNativeMetadataSettlementPublication source) =>
        new(source.LibraryId, owner.Access.Enrollment.AgreementId, source.OriginInstanceId, source.OperationId);

    private static string RegisteredMetadataSuccessorId(RegisteredNativeEditAuthority owner, RegisteredNativeMetadataSettlementPublication source) =>
        $"registered-native-metadata-successor/{source.LibraryId:N}/{owner.Access.Enrollment.AgreementId:N}/{source.OriginInstanceId:N}/{source.OperationId:N}";
}

[JsonSerializable(typeof(RegisteredNativeEditConflict))]
internal sealed partial class RegisteredMetadataSuccessorJson : JsonSerializerContext;
