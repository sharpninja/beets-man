using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string PlaylistCompetitionDecision = "RegisteredNativePlaylistDecision";

    /// <summary>Reads the local incumbent values and the immutable author payload being offered for conflict review.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation pins application-owned ordered playlist fields independently of the native cursor.</remarks>
    internal Task<Outcome<RegisteredNativePlaylistLocalCompetition?>> ReadRegisteredPlaylistCompetitionAsync(RegisteredNativeEditAuthority requested,
        CancellationToken token) => OnLaneAsync<RegisteredNativePlaylistLocalCompetition?>(() =>
    {
        var checkedScope = CheckRegisteredNativeEditAuthority(requested);
        if (checkedScope is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var authority })
            return NativeBaselineFailure<RegisteredNativeEditAuthority, RegisteredNativePlaylistLocalCompetition?>(checkedScope);
        var outbox = ReadRegisteredPlaylistOutbox(RegisteredPlaylistScope(authority));
        if (outbox is null)
            return RegisteredPlaylistDenied<RegisteredNativePlaylistLocalCompetition?>();
        var original = outbox.FirstOrDefault(item => item.Receipt is null);
        return new Outcome<RegisteredNativePlaylistLocalCompetition?>.Success(original is null ? null :
            new(original.Delivery, ObserveRegisteredPlaylistIncumbents(original.Delivery)));
    }, token);

    internal Task<Outcome<ResolveRegisteredNativePlaylistCompetition?>> ReadPreparedRegisteredPlaylistDecisionAsync(
        RegisteredNativeEditAuthority requested, CancellationToken token) => OnLaneAsync<ResolveRegisteredNativePlaylistCompetition?>(() =>
    {
        var checkedScope = CheckRegisteredNativeEditAuthority(requested);
        if (checkedScope is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var authority })
            return NativeBaselineFailure<RegisteredNativeEditAuthority, ResolveRegisteredNativePlaylistCompetition?>(checkedScope);
        var outbox = ReadRegisteredPlaylistOutbox(RegisteredPlaylistScope(authority));
        if (outbox is null)
            return RegisteredPlaylistDenied<ResolveRegisteredNativePlaylistCompetition?>();
        var original = outbox.FirstOrDefault(item => item.Receipt is null);
        if (original is null)
            return new Outcome<ResolveRegisteredNativePlaylistCompetition?>.Success(null);
        var prepared = PendingRecords().FindById(RegisteredPlaylistDecisionId(original.Delivery));
        if (prepared is null || RegisteredRevocationText(prepared, "State", "Rejected"))
            return new Outcome<ResolveRegisteredNativePlaylistCompetition?>.Success(null);
        return ReadRegisteredPlaylistDecision(prepared, original.Delivery) is { } decision && decision.Access == authority.Access &&
            RegisteredRevocationText(prepared, "State", "Prepared") ? new Outcome<ResolveRegisteredNativePlaylistCompetition?>.Success(decision)
            : RegisteredPlaylistDenied<ResolveRegisteredNativePlaylistCompetition?>();
    }, token);

    /// <summary>Durably prepares exactly one scoped user decision before calling the Host.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review rechecks the presented local versions and leaves the original effect untouched until verified Host settlement.</remarks>
    internal Task<Outcome<ResolveRegisteredNativePlaylistCompetition>> PrepareRegisteredPlaylistDecisionAsync(RegisteredNativeEditAuthority requested,
        ResolveRegisteredNativePlaylistCompetition decision, CancellationToken token) =>
        OnLaneAsync(() => Transact(() =>
        {
            var checkedScope = CheckRegisteredNativeEditAuthority(requested);
            if (checkedScope is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var authority })
                return NativeBaselineFailure<RegisteredNativeEditAuthority, ResolveRegisteredNativePlaylistCompetition>(checkedScope);
            if (!RegisteredNativePlaylistConflictProtocol.IsRequest(decision) || decision.Access != authority.Access ||
                RegisteredPlaylistScope(authority) != decision.Original.Author || decision.Original.HostInstanceId != authority.Host)
                return RegisteredPlaylistDenied<ResolveRegisteredNativePlaylistCompetition>();
            var pending = PendingRecords();
            var id = RegisteredPlaylistDecisionId(decision.Original);
            var fingerprint = RegisteredNativePlaylistConflictProtocol.Fingerprint(decision);
            var previous = pending.FindById(id);
            if (previous is not null && !RegisteredRevocationText(previous, "State", "Rejected"))
                return ReadRegisteredPlaylistDecision(previous, decision.Original) is { } saved &&
                    RegisteredNativePlaylistConflictProtocol.Fingerprint(saved) == fingerprint
                    ? new Outcome<ResolveRegisteredNativePlaylistCompetition>.Success(saved)
                    : new Outcome<ResolveRegisteredNativePlaylistCompetition>.Conflict("registered-native-playlist-resolution-already-prepared", authority.Position);
            var original = ReadRegisteredPlaylistOutbox(decision.Original.Author)?.FirstOrDefault(item => item.Receipt is null);
            if (original is null || RegisteredNativePlaylistProtocol.Digest(original.Delivery) != decision.Review.OriginalDigest ||
                !RegisteredNativePlaylistConflictProtocol.SameEditions(decision.Local, ObserveRegisteredPlaylistIncumbents(decision.Original)))
                return new Outcome<ResolveRegisteredNativePlaylistCompetition>.Conflict("registered-native-playlist-review-changed", authority.Position);

            pending.Upsert(new BsonDocument
            {
                ["_id"] = id, ["LibraryId"] = decision.Original.Author.LibraryId, ["AgreementId"] = decision.Original.Author.AgreementId,
                ["OriginInstanceId"] = decision.Original.Author.OriginInstanceId, ["OperationId"] = decision.Original.Operation.OperationId,
                ["CommandType"] = PlaylistCompetitionDecision, ["State"] = "Prepared", ["IntentDigest"] = fingerprint,
                ["RegisteredPlaylistScope"] = WriteRegisteredPlaylistScope(decision.Original.Author),
                ["Payload"] = new BsonDocument
                {
                    ["Version"] = 1, ["DecisionId"] = decision.DecisionId,
                    ["Decision"] = JsonSerializer.Serialize(decision, RegisteredNativePlaylistConflictJson.Default.ResolveRegisteredNativePlaylistCompetition)
                }
            });
            return new Outcome<ResolveRegisteredNativePlaylistCompetition>.Success(decision);
        }, token), token);

    internal Task<Outcome<RegisteredNativePlaylistSettlement>> CompleteRegisteredPlaylistDecisionAsync(RegisteredNativeEditAuthority requested,
        ResolveRegisteredNativePlaylistCompetition decision, RegisteredNativePlaylistSettlement settlement, CancellationToken token) =>
        OnLaneAsync(() => Transact(() =>
        {
            var checkedScope = CheckRegisteredNativeEditAuthority(requested);
            return checkedScope is Outcome<RegisteredNativeEditAuthority>.Success { Value: var authority }
                ? CompleteRegisteredPlaylistDecision(authority, decision, settlement)
                : NativeBaselineFailure<RegisteredNativeEditAuthority, RegisteredNativePlaylistSettlement>(checkedScope);
        }, token), token);

    private Outcome<RegisteredNativePlaylistSettlement> CompleteRegisteredPlaylistDecision(RegisteredNativeEditAuthority authority,
        ResolveRegisteredNativePlaylistCompetition decision, RegisteredNativePlaylistSettlement settlement)
    {
        var scope = RegisteredPlaylistScope(authority);
        if (scope != decision.Original.Author || decision.Access != authority.Access || authority.Host != decision.Original.HostInstanceId ||
            !RegisteredNativePlaylistConflictProtocol.IsSettlement(decision, settlement))
            return RegisteredPlaylistDenied<RegisteredNativePlaylistSettlement>();
        var records = PendingRecords();
        var row = records.FindById(RegisteredPlaylistDecisionId(decision.Original));
        if (row is null || ReadRegisteredPlaylistDecision(row, decision.Original) is not { } stored ||
            RegisteredNativePlaylistConflictProtocol.Fingerprint(stored) != settlement.DecisionDigest ||
            !row["Payload"].IsDocument)
            return RegisteredPlaylistDenied<RegisteredNativePlaylistSettlement>();
        var body = row["Payload"].AsDocument;
        if (RegisteredRevocationText(row, "State", "Settled") && body["Settlement"].IsString)
        {
            var prior = JsonSerializer.Deserialize(body["Settlement"].AsString, RegisteredNativePlaylistConflictJson.Default.RegisteredNativePlaylistSettlement);
            return RegisteredNativePlaylistConflictProtocol.IsSettlement(decision, prior)
                ? new Outcome<RegisteredNativePlaylistSettlement>.Success(prior!) : RegisteredPlaylistDenied<RegisteredNativePlaylistSettlement>();
        }
        if (!RegisteredRevocationText(row, "State", "Prepared") ||
            !RegisteredNativePlaylistConflictProtocol.SameEditions(decision.Local, ObserveRegisteredPlaylistIncumbents(decision.Original)))
            return new Outcome<RegisteredNativePlaylistSettlement>.Conflict("registered-native-playlist-review-changed", authority.Position);
        var acknowledged = AcknowledgeRegisteredNativePlaylist(authority, decision.Original, settlement.OriginalReceipt);
        if (acknowledged is not Outcome<bool>.Success)
            return NativeBaselineFailure<bool, RegisteredNativePlaylistSettlement>(acknowledged);
        var baseline = decision.Local.Select(entry => ReadLocalPlaylist(scope.LibraryId, entry.PlaylistId)?["SourceRevision"].AsInt64 ?? 0L).Max();
        var revision = AdvanceLocalCatalogRevision(scope.LibraryId, Math.Max(baseline, settlement.OriginalReceipt.HostPosition));
        foreach (var accepted in settlement.Accepted)
        {
            if (accepted.Edition is { } edition)
            {
                if (!RegisteredOccurrencesResolve(scope, [.. edition.Entries.Select(entry =>
                    new BeetsMan.Desktop.Application.Library.PlaylistEntry(entry.EntryId, entry.TrackId, entry.AlbumContextId))]) ||
                    !ApplyRegisteredPlaylistEdition(scope.LibraryId, revision, edition))
                    return new Outcome<RegisteredNativePlaylistSettlement>.Conflict("registered-native-playlist-settlement-unavailable", authority.Position);
            }
            else if (!ApplyCatalogChange(scope.LibraryId, revision,
                new(CatalogEntityKind.Playlist, CatalogEntityOperation.Delete, accepted.PlaylistId)) ||
                ReadLocalPlaylist(scope.LibraryId, accepted.PlaylistId) is not null)
                return new Outcome<RegisteredNativePlaylistSettlement>.Conflict("registered-native-playlist-settlement-unavailable", authority.Position);
        }
        row["State"] = "Settled";
        body["Settlement"] = JsonSerializer.Serialize(settlement, RegisteredNativePlaylistConflictJson.Default.RegisteredNativePlaylistSettlement);
        return records.Update(row) ? new Outcome<RegisteredNativePlaylistSettlement>.Success(settlement) :
            new Outcome<RegisteredNativePlaylistSettlement>.DependencyFailure("registered-native-playlist-settlement-unavailable", true);
    }

    internal Task<Outcome<bool>> RejectRegisteredPlaylistDecisionAsync(RegisteredNativeEditAuthority requested,
        ResolveRegisteredNativePlaylistCompetition decision, CancellationToken token) =>
        OnLaneAsync(() => Transact<bool>(() =>
        {
            var checkedScope = CheckRegisteredNativeEditAuthority(requested);
            var pending = PendingRecords();
            var row = pending.FindById(RegisteredPlaylistDecisionId(decision.Original));
            if (checkedScope is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var current } || decision.Access != current.Access ||
                row is null || !RegisteredRevocationText(row, "State", "Prepared") ||
                ReadRegisteredPlaylistDecision(row, decision.Original) is not { } saved ||
                RegisteredNativePlaylistConflictProtocol.Fingerprint(saved) != RegisteredNativePlaylistConflictProtocol.Fingerprint(decision))
                return RegisteredPlaylistDenied<bool>();
            row["State"] = "Rejected";
            return pending.Update(row) ? new Outcome<bool>.Success(true) :
                new Outcome<bool>.DependencyFailure("registered-native-playlist-resolution-unavailable", true);
        }, token), token);

    private bool RegisteredPlaylistDecisionOwnsEdit(RegisteredNativePlaylistScope scope, IEnumerable<Guid> playlists) =>
        PendingRecords().Find(Query.EQ("LibraryId", scope.LibraryId)).Where(row =>
            RegisteredRevocationText(row, "CommandType", PlaylistCompetitionDecision) &&
            RegisteredRevocationText(row, "State", "Prepared") && ReadRegisteredPlaylistScope(row["RegisteredPlaylistScope"]) == scope)
            .Any(row => row["Payload"].IsDocument && row["Payload"].AsDocument["Decision"].IsString &&
                JsonSerializer.Deserialize(row["Payload"].AsDocument["Decision"].AsString,
                    RegisteredNativePlaylistConflictJson.Default.ResolveRegisteredNativePlaylistCompetition) is { } decision &&
                RegisteredNativePlaylistConflictProtocol.IsRequest(decision) &&
                playlists.Any(id => decision.Local.Any(incumbent => incumbent.PlaylistId == id)));

    private bool IsRegisteredPlaylistSettlementCovered(RegisteredNativePlaylistScope scope, Guid playlist, long position) =>
        PendingRecords().Find(Query.EQ("LibraryId", scope.LibraryId)).Where(row =>
            RegisteredRevocationText(row, "CommandType", PlaylistCompetitionDecision) &&
            RegisteredRevocationText(row, "State", "Settled") && ReadRegisteredPlaylistScope(row["RegisteredPlaylistScope"]) == scope)
            .Any(row =>
            {
                if (!row["Payload"].IsDocument || !row["Payload"].AsDocument["Decision"].IsString || !row["Payload"].AsDocument["Settlement"].IsString)
                    return false;
                var payload = row["Payload"].AsDocument;
                var decision = JsonSerializer.Deserialize(payload["Decision"].AsString,
                    RegisteredNativePlaylistConflictJson.Default.ResolveRegisteredNativePlaylistCompetition);
                var settlement = JsonSerializer.Deserialize(payload["Settlement"].AsString,
                    RegisteredNativePlaylistConflictJson.Default.RegisteredNativePlaylistSettlement);
                return decision is not null && settlement is not null && RegisteredNativePlaylistConflictProtocol.IsSettlement(decision, settlement) &&
                    position <= settlement.OriginalReceipt.HostPosition && settlement.Accepted.Any(accepted => accepted.PlaylistId == playlist);
            });

    private RegisteredPlaylistIncumbent[] ObserveRegisteredPlaylistIncumbents(RegisteredNativePlaylistDelivery original) =>
        [.. original.Changes.Select(change =>
        {
            var id = change.Accepted.PlaylistId;
            var local = ReadNativePlaylistEdition(original.Operation.LibraryId, id);
            return new RegisteredPlaylistIncumbent(id, local is null ? null : ToRegisteredPlaylistEdition(local));
        })];

    private static ResolveRegisteredNativePlaylistCompetition? ReadRegisteredPlaylistDecision(BsonDocument row, RegisteredNativePlaylistDelivery original)
    {
        if (ReadRegisteredPlaylistScope(row["RegisteredPlaylistScope"]) != original.Author ||
            !RegisteredRevocationText(row, "_id", RegisteredPlaylistDecisionId(original)) ||
            !RegisteredRevocationText(row, "CommandType", PlaylistCompetitionDecision) || !row["Payload"].IsDocument)
            return null;
        var body = row["Payload"].AsDocument;
        if (!body["Version"].IsInt32 || body["Version"].AsInt32 != 1 || !body["DecisionId"].IsGuid || !body["Decision"].IsString)
            return null;
        var decision = JsonSerializer.Deserialize(body["Decision"].AsString,
            RegisteredNativePlaylistConflictJson.Default.ResolveRegisteredNativePlaylistCompetition);
        return decision is not null && RegisteredNativePlaylistConflictProtocol.IsRequest(decision) &&
            decision.DecisionId == body["DecisionId"].AsGuid && decision.Review.OriginalDigest == RegisteredNativePlaylistProtocol.Digest(original) &&
            RegisteredRevocationText(row, "IntentDigest", RegisteredNativePlaylistConflictProtocol.Fingerprint(decision)) ? decision : null;
    }

    private static string RegisteredPlaylistDecisionId(RegisteredNativePlaylistDelivery original) =>
        $"{RegisteredPlaylistNamespace(original.Author)}/resolution/{original.Operation.OperationId:N}";
}
