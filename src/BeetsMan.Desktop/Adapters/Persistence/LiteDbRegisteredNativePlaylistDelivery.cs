using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string RegisteredPlaylistDelivery = "RegisteredNativePlaylistDelivery";
    private const string RegisteredPlaylistConflict = "RegisteredNativePlaylistConflict";

    /// <summary>Commits exact local playlist editions and their immutable ordered delivery in the same owning transaction.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation withholds publication until durable readback verifies the whole local result.</remarks>
    private Outcome<long> CommitRegisteredLocalPlaylists(RegisteredNativeEditAuthority authority, Guid operation,
        RegisteredNativePlaylistChange[] changes, long? batchRevision = null)
    {
        var scope = RegisteredPlaylistScope(authority);
        var queue = ReadRegisteredPlaylistOutbox(scope);
        var next = queue is null ? 0 : queue.LongLength + 1;
        var key = new NativeReplicaOperationKey(scope.LibraryId, scope.AgreementId, scope.OriginInstanceId, operation);
        var delivery = new RegisteredNativePlaylistDelivery(1, key, scope, authority.Host, next, changes);
        if (!RegisteredNativePlaylistProtocol.IsValid(delivery) || PendingRecords().FindById(RegisteredPlaylistDeliveryId(scope, operation)) is not null)
            return new Outcome<long>.Conflict("registered-native-playlist-delivery-operation-changed", null);
        if (RegisteredPlaylistDecisionOwnsEdit(scope, changes.Select(change => change.Accepted.PlaylistId)) ||
            RegisteredPlaylistRecipientDecisionOwnsEdit(scope, changes.Select(change => change.Accepted.PlaylistId)))
            return new Outcome<long>.Conflict("registered-native-playlist-resolution-in-progress", null);
        long baseline = 0;
        foreach (var change in changes)
        {
            var accepted = change.Accepted;
            if (!RegisteredPlaylistBeforeMatches(scope.LibraryId, change) ||
                !RegisteredOccurrencesResolve(scope, [.. accepted.Entries.Select(entry => new PlaylistEntry(
                    entry.EntryId, entry.TrackId, entry.AlbumContextId))]))
                return new Outcome<long>.Conflict("stale-saved-playlist", null);
            baseline = Math.Max(baseline, ReadLocalPlaylist(scope.LibraryId, accepted.PlaylistId)?["SourceRevision"].AsInt64 ?? 0);
        }

        if (batchRevision is { } approved && approved <= baseline)
            return new Outcome<long>.Conflict("registered-native-playlist-batch-revision-changed", baseline);
        var revision = batchRevision ?? AdvanceLocalCatalogRevision(scope.LibraryId, baseline);
        foreach (var change in changes)
        {
            if (!ApplyRegisteredPlaylistEdition(scope.LibraryId, revision, change.Accepted))
                return new Outcome<long>.DependencyFailure("registered-native-playlist-publication-readback-failed", true);
        }

        var body = JsonSerializer.Serialize(delivery, RegisteredNativePlaylistJson.Default.RegisteredNativePlaylistDelivery);
        var id = RegisteredPlaylistDeliveryId(scope, operation);
        var row = new BsonDocument
        {
            ["_id"] = id, ["LibraryId"] = scope.LibraryId, ["AgreementId"] = scope.AgreementId, ["OriginInstanceId"] = scope.OriginInstanceId,
            ["OperationId"] = operation, ["CommandType"] = RegisteredPlaylistDelivery, ["State"] = "Deliverable",
            ["RegisteredPlaylistScope"] = WriteRegisteredPlaylistScope(scope), ["IntentDigest"] = RegisteredNativePlaylistProtocol.Digest(delivery),
            ["Payload"] = new BsonDocument { ["Version"] = 1, ["Position"] = next, ["LocalRevision"] = revision, ["Delivery"] = body }
        };
        PendingRecords().Insert(row);
        return PendingRecords().FindById(id) is { } observed && observed.Equals(row) ? new Outcome<long>.Success(revision)
            : new Outcome<long>.DependencyFailure("registered-native-playlist-receipt-readback-failed", true);
    }

    internal Task<Outcome<RegisteredNativePlaylistDelivery?>> ReadRegisteredNativePlaylistOutboundAsync(RegisteredNativeEditAuthority requested,
        CancellationToken token) => OnLaneAsync<RegisteredNativePlaylistDelivery?>(() =>
    {
        var checkedScope = CheckRegisteredNativeEditAuthority(requested);
        if (checkedScope is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var authority })
            return NativeBaselineFailure<RegisteredNativeEditAuthority, RegisteredNativePlaylistDelivery?>(checkedScope);
        var queued = ReadRegisteredPlaylistOutbox(RegisteredPlaylistScope(authority));
        if (queued is null || queued.Any(item => item.Delivery.HostInstanceId != authority.Host))
            return new Outcome<RegisteredNativePlaylistDelivery?>.DependencyFailure("registered-native-playlist-outbox-unavailable", false);
        var next = queued.FirstOrDefault(item => item.Receipt is null);
        return new Outcome<RegisteredNativePlaylistDelivery?>.Success(next?.Delivery);
    }, token);

    internal Task<Outcome<bool>> AcknowledgeRegisteredNativePlaylistAsync(RegisteredNativeEditAuthority authority,
        RegisteredNativePlaylistDelivery delivery, RegisteredNativePlaylistReceipt receipt, CancellationToken token) =>
        OnLaneAsync(() => Transact(() =>
        {
            var exact = CheckRegisteredNativeEditAuthority(authority);
            return exact is Outcome<RegisteredNativeEditAuthority>.Success { Value: var owner }
                ? AcknowledgeRegisteredNativePlaylist(owner, delivery, receipt)
                : NativeBaselineFailure<RegisteredNativeEditAuthority, bool>(exact);
        }, token), token);

    private Outcome<bool> AcknowledgeRegisteredNativePlaylist(RegisteredNativeEditAuthority authority,
        RegisteredNativePlaylistDelivery delivery, RegisteredNativePlaylistReceipt receipt)
    {
        var scope = RegisteredPlaylistScope(authority);
        if (delivery.Author != scope || delivery.HostInstanceId != authority.Host || !RegisteredNativePlaylistProtocol.IsReceipt(delivery, receipt))
            return RegisteredPlaylistDenied<bool>();
        var outbox = ReadRegisteredPlaylistOutbox(scope);
        var original = outbox?.SingleOrDefault(item => item.Delivery.Operation == delivery.Operation);
        if (original is null || RegisteredNativePlaylistProtocol.Digest(original.Delivery) != receipt.SourceDigest)
            return new Outcome<bool>.Conflict("registered-native-playlist-delivery-receipt-changed", null);
        if (original.Receipt is { } prior)
            return prior == receipt ? new Outcome<bool>.Success(true)
                : new Outcome<bool>.Conflict("registered-native-playlist-delivery-receipt-changed", null);
        if (outbox!.First(item => item.Receipt is null) != original)
            return new Outcome<bool>.Conflict("registered-native-playlist-delivery-position-changed", null);
        original.Row["HostReceipt"] = JsonSerializer.Serialize(receipt, RegisteredNativePlaylistJson.Default.RegisteredNativePlaylistReceipt);
        original.Row["State"] = "Acknowledged";
        return PendingRecords().Update(original.Row) && PendingRecords().FindById(original.Row["_id"]) is { } saved && saved.Equals(original.Row)
            ? new Outcome<bool>.Success(true) : new Outcome<bool>.DependencyFailure("registered-native-playlist-outbox-unavailable", false);
    }

    /// <summary>Verifies an own echo or applies every foreign edition before the shared Host cursor can advance.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation leaves a competing local or foreign edition intact and reviewable.</remarks>
    private Outcome<bool> ApplyRegisteredNativePlaylistPublication(RegisteredNativeEditAuthority owner, RegisteredNativePlaylistPublication publication)
    {
        var scope = RegisteredPlaylistScope(owner);
        if (!RegisteredNativePlaylistProtocol.IsPublication(publication) || publication.Receipt.Operation.LibraryId != scope.LibraryId ||
            publication.Delivery.HostInstanceId != owner.Host)
            return RegisteredPlaylistDenied<bool>();
        var delivery = publication.Delivery;
        var receipt = publication.Receipt;
        if (delivery.Operation.OriginInstanceId == owner.Recipient)
        {
            if (publication.Resolution is not { } resolution)
                return AcknowledgeRegisteredNativePlaylist(owner, delivery, receipt);
            var settled = CompleteRegisteredPlaylistDecision(owner, resolution.Request, resolution.Result);
            return settled is Outcome<RegisteredNativePlaylistSettlement>.Success ? new Outcome<bool>.Success(true) :
                NativeBaselineFailure<RegisteredNativePlaylistSettlement, bool>(settled);
        }
        return ApplyForeignRegisteredPlaylistGroup(owner, RegisteredNativePlaylistRecipientJson.Identify(publication),
            publication.Resolution?.Result.Published ?? delivery.Changes,
            JsonSerializer.Serialize(publication, RegisteredNativePlaylistJson.Default.RegisteredNativePlaylistPublication), false,
            playlist => HoldRegisteredPlaylistPublication(scope, publication, playlist));
    }

    private Outcome<bool> HoldRegisteredPlaylistPublication(RegisteredNativePlaylistScope scope, RegisteredNativePlaylistPublication publication, Guid playlist)
    {
        var id = FormattableString.Invariant($"{RegisteredPlaylistNamespace(scope)}/held-playlist/{publication.Receipt.HostPosition}");
        var pending = PendingRecords();
        var local = ReadNativePlaylistEdition(scope.LibraryId, playlist);
        var row = new BsonDocument
        {
            ["_id"] = id, ["LibraryId"] = scope.LibraryId, ["AgreementId"] = scope.AgreementId, ["OriginInstanceId"] = scope.OriginInstanceId,
            ["OperationId"] = publication.Receipt.Operation.OperationId, ["StableEntityId"] = playlist,
            ["CommandType"] = RegisteredPlaylistConflict, ["State"] = "Conflicted",
            ["IntentDigest"] = publication.Receipt.SourceDigest, ["RegisteredPlaylistScope"] = WriteRegisteredPlaylistScope(scope),
            ["Payload"] = new BsonDocument
            {
                ["Version"] = 1, ["HostPosition"] = publication.Receipt.HostPosition,
                ["Publication"] = JsonSerializer.Serialize(publication, RegisteredNativePlaylistJson.Default.RegisteredNativePlaylistPublication),
                ["Local"] = local is null ? BsonValue.Null : new BsonValue(JsonSerializer.Serialize(ToRegisteredPlaylistEdition(local),
                    RegisteredNativePlaylistJson.Default.RegisteredNativePlaylistEdition))
            }
        };
        if (pending.FindById(id) is { } held)
            return held.Equals(row) ? new Outcome<bool>.Success(false) : new Outcome<bool>.Conflict("registered-native-playlist-held-effect-changed", null);
        pending.Insert(row);
        return new Outcome<bool>.Success(false);
    }

    private bool ApplyRegisteredPlaylistEdition(Guid library, long revision, RegisteredNativePlaylistEdition accepted)
    {
        var effect = new CatalogFeedChange(CatalogEntityKind.Playlist, CatalogEntityOperation.Upsert, accepted.PlaylistId,
            new ReplicaPlaylist(accepted.Name, accepted.Revision, [.. accepted.Entries]));
        return ApplyCatalogChange(library, revision, effect) && ReadNativePlaylistEdition(library, accepted.PlaylistId) is { } saved &&
            RegisteredNativePlaylistProtocol.Digest(ToRegisteredPlaylistEdition(saved)) == RegisteredNativePlaylistProtocol.Digest(accepted);
    }

    private bool RegisteredPlaylistBeforeMatches(Guid library, RegisteredNativePlaylistChange change)
    {
        var current = ReadNativePlaylistEdition(library, change.Accepted.PlaylistId);
        return current is null ? change.Accepted.Revision == 1 && change.PreviousDigest is null :
            current.Version.Revision == change.Accepted.Revision - 1 &&
            RegisteredNativePlaylistProtocol.Digest(ToRegisteredPlaylistEdition(current)) == change.PreviousDigest;
    }

    private RegisteredPlaylistOutboxRow[]? ReadRegisteredPlaylistOutbox(RegisteredNativePlaylistScope scope)
    {
        var rows = PendingRecords().Find(Query.And(Query.EQ("LibraryId", scope.LibraryId), Query.EQ("OriginInstanceId", scope.OriginInstanceId)))
            .Where(row => RegisteredRevocationText(row, "CommandType", RegisteredPlaylistDelivery) &&
                ReadRegisteredPlaylistScope(row["RegisteredPlaylistScope"]) == scope)
            .Select(ReadRegisteredPlaylistOutboxRow).ToArray();
        if (rows.Any(row => row is null))
            return null;
        var ordered = rows.Select(row => row!).OrderBy(row => row.Delivery.AuthorPosition).ToArray();
        var unacknowledged = false;
        for (var index = 0; index < ordered.Length; index++)
        {
            if (ordered[index].Delivery.AuthorPosition != index + 1L || unacknowledged && ordered[index].Receipt is not null)
                return null;
            unacknowledged |= ordered[index].Receipt is null;
        }
        return ordered;
    }

    private static RegisteredPlaylistOutboxRow? ReadRegisteredPlaylistOutboxRow(BsonDocument row)
    {
        if (!row["Payload"].IsDocument || !row["OperationId"].IsGuid || !row["IntentDigest"].IsString)
            return null;
        var payload = row["Payload"].AsDocument;
        if (!payload["Version"].IsInt32 || payload["Version"].AsInt32 != 1 || !payload["Position"].IsInt64 || !payload["Delivery"].IsString)
            return null;
        var delivery = JsonSerializer.Deserialize(payload["Delivery"].AsString, RegisteredNativePlaylistJson.Default.RegisteredNativePlaylistDelivery);
        if (delivery is null || !RegisteredNativePlaylistProtocol.IsValid(delivery) ||
            delivery.Operation.OperationId != row["OperationId"].AsGuid || delivery.AuthorPosition != payload["Position"].AsInt64 ||
            ReadRegisteredPlaylistScope(row["RegisteredPlaylistScope"]) != delivery.Author ||
            !RegisteredRevocationText(row, "_id", RegisteredPlaylistDeliveryId(delivery.Author, delivery.Operation.OperationId)) ||
            row["IntentDigest"].AsString != RegisteredNativePlaylistProtocol.Digest(delivery))
            return null;
        if (row["HostReceipt"].IsNull)
            return RegisteredRevocationText(row, "State", "Deliverable") ? new(delivery, null, row) : null;
        if (!row["HostReceipt"].IsString || !RegisteredRevocationText(row, "State", "Acknowledged"))
            return null;
        var receipt = JsonSerializer.Deserialize(row["HostReceipt"].AsString, RegisteredNativePlaylistJson.Default.RegisteredNativePlaylistReceipt);
        return RegisteredNativePlaylistProtocol.IsReceipt(delivery, receipt) ? new(delivery, receipt, row) : null;
    }

    private static string RegisteredPlaylistDeliveryId(RegisteredNativePlaylistScope scope, Guid operation) =>
        $"{RegisteredPlaylistNamespace(scope)}/delivery/{operation:N}";

    private sealed record RegisteredPlaylistOutboxRow(RegisteredNativePlaylistDelivery Delivery,
        RegisteredNativePlaylistReceipt? Receipt, BsonDocument Row);
}
