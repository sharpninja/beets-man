using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Host.Adapters.Persistence;

public sealed partial class LiteDbHostPlaylistStore
{
    private const string RegisteredListenerType = "RegisteredNativeListener";
    private const string RegisteredListenerFeedKind = "NativeListener";

    /// <summary>Commits exactly one authorized favorite or immutable play with its Host receipt and published revision.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment and ac-durable-reconciliation validate current native scope before any replay or accepted sidecar effect.</remarks>
    Task<HostOutcome<RegisteredNativeListenerReceipt>> IHostRegisteredNativeEditStore.SubmitRegisteredNativeListenerAsync(Guid library,
        AuthenticatedHostInstance caller, SubmitRegisteredNativeListener submitted, CancellationToken token) =>
        ExecuteAsync<RegisteredNativeListenerReceipt>(_ => AcceptRegisteredNativeListener(library, caller, submitted), token);

    /// <summary>Applies the exact stable Item listener sidecar on the existing Host owner while reserving independent positions.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories retains original author proof and verifies owning stored values before publishing.</remarks>
    private HostOutcome<RegisteredNativeListenerReceipt> AcceptRegisteredNativeListener(Guid library, AuthenticatedHostInstance caller,
        SubmitRegisteredNativeListener submitted, SubmitRegisteredNativeFavoriteResolution? reviewed = null)
    {
        if (submitted is not { Access.Enrollment: { } enrollment, Delivery: { } offered } ||
            enrollment.LibraryId != library ||
            caller.LibraryId != library || offered.Operation.LibraryId != library || offered.Operation.AgreementId != enrollment.AgreementId ||
            offered.Operation.OriginInstanceId != caller.InstanceId || offered.LocalCatalogId != submitted.Access.LocalCatalogId ||
            offered.SnapshotId != submitted.Access.SnapshotId)
            return new HostOutcome<RegisteredNativeListenerReceipt>.Rejected("registered-native-listener-invalid");
        var track = RegisteredNativeListenerJson.Track(offered);
        if (track == Guid.Empty)
            return new HostOutcome<RegisteredNativeListenerReceipt>.Rejected("registered-native-listener-invalid");
        var authority = CheckRegisteredNativeEditAccess(submitted.Access, caller);
        if (authority is not HostOutcome<bool>.Success)
            return authority.PropagateFailure<RegisteredNativeListenerReceipt>();
        if (!HostNativeListenerItemExists(library, track))
            return new HostOutcome<RegisteredNativeListenerReceipt>.Rejected("library-track-unavailable", Conflict: true);
        var origin = new HostOperationKey(caller.InstanceId, offered.Operation.OperationId);
        var id = OperationId(origin);
        var digest = RegisteredNativeListenerJson.Digest(offered);
        var receipts = database.GetCollection<BsonDocument>("operation_receipts");
        if (receipts.FindById(id) is { } stored)
        {
            if (!stored["ResolutionOperationId"].IsNull)
                return new HostOutcome<RegisteredNativeListenerReceipt>.Rejected("registered-native-favorite-resolution-required", Conflict: true);
            var prior = ReadRegisteredNativeListenerReceipt(stored);
            return prior is not null && RegisteredNativeListenerJson.IsReceipt(offered, prior.Receipt)
                ? new HostOutcome<RegisteredNativeListenerReceipt>.Success(prior.Receipt)
                : new HostOutcome<RegisteredNativeListenerReceipt>.Rejected("registered-native-listener-operation-reused", Conflict: true);
        }
        var earlier = receipts.Find(Query.And(Query.EQ("LibraryId", library), Query.EQ("OriginInstanceId", caller.InstanceId)))
            .Where(row => GuidMatches(row["AgreementId"], enrollment.AgreementId) && row["Receipt"].IsDocument &&
                Text(row["Receipt"].AsDocument, "Type") == RegisteredListenerType)
            .Select(row => ReadRegisteredNativeListenerReceipt(row) ?? throw new IOException("Invalid registered native listener receipt."))
            .OrderBy(value => value.Delivery.Position).ToArray();
        if (earlier.Where((value, i) => value.Delivery.Position != i + 1L).Any() || offered.Position != earlier.LongLength + 1)
            return new HostOutcome<RegisteredNativeListenerReceipt>.Rejected("registered-native-listener-position-changed", earlier.LongLength, Conflict: true);
        var (kind, recordId, expected, payload) = DescribeLibraryRecord(library, offered.Intent);
        if (offered.PredecessorOperationId is { } dependency)
        {
            var previous = earlier.SingleOrDefault(result => result.Delivery.Operation.OperationId == dependency);
            if (previous is null || previous.Receipt.Record.RecordId != recordId ||
                expected != previous.Delivery.LocalRevision && expected != previous.Receipt.Record.RecordRevision)
                return new HostOutcome<RegisteredNativeListenerReceipt>.Rejected("registered-native-listener-predecessor-changed", Conflict: true);
            expected = previous.Receipt.Record.RecordRevision;
        }
        if (reviewed is not null)
            expected = reviewed.Expected.HostPosition;
        var sidecars = database.GetCollection<BsonDocument>(ListeningRecords);
        var existing = sidecars.FindById(recordId);
        var previousRevision = existing?["Revision"].AsInt64 ?? 0;
        if (existing is not null && (!GuidMatches(existing["LibraryId"], library) || Text(existing, "Kind") != kind.ToString()) ||
            expected is { } wanted && wanted != previousRevision && !(wanted == 0 && kind == CatalogEntityKind.Favorite &&
                existing is not null && IsLibraryRecordDeleted(existing) && previousRevision <= submitted.Access.StartingCheckpoint))
            return new HostOutcome<RegisteredNativeListenerReceipt>.Rejected("stale-library-record", previousRevision, Conflict: true);
        if (kind == CatalogEntityKind.Play && existing is not null && !payload!.All(pair => existing[pair.Key] == pair.Value))
            return new HostOutcome<RegisteredNativeListenerReceipt>.Rejected("play-identity-conflict", previousRevision, Conflict: true);

        var head = ReadFeedHead(database, library);
        var headPosition = head["CurrentRevision"].AsInt64;
        if (headPosition < 0 || headPosition == long.MaxValue)
            return new HostOutcome<RegisteredNativeListenerReceipt>.Unavailable("registered-native-listener-feed-unavailable");
        var keepHost = reviewed?.Choice == RegisteredNativeAppConflictChoice.KeepHost;
        var publish = !keepHost && (kind != CatalogEntityKind.Play || existing is null);
        var position = publish ? headPosition + 1 : headPosition;
        var revision = publish ? position : previousRevision;
        var row = keepHost ? existing! : payload ?? new BsonDocument { ["Deleted"] = true };
        row["_id"] = recordId;
        row["LibraryId"] = library;
        row["Kind"] = kind.ToString();
        row["Revision"] = revision;
        if (publish) sidecars.Upsert(row);
        if (sidecars.FindById(recordId) is not { } owned || owned["Revision"].AsInt64 != revision ||
            row.Any(pair => owned[pair.Key] != pair.Value))
            return new HostOutcome<RegisteredNativeListenerReceipt>.Unavailable("registered-native-listener-owner-readback-unavailable");
        var deleted = keepHost ? IsLibraryRecordDeleted(owned) : payload is null;
        var effect = deleted ? new CatalogFeedChange(kind, CatalogEntityOperation.Delete, recordId) : ProjectReplicaUpsert(kind, owned);
        if (effect is null)
            return new HostOutcome<RegisteredNativeListenerReceipt>.Unavailable("registered-native-listener-owner-readback-unavailable");
        var receipt = new RegisteredNativeListenerReceipt(digest, new(library, origin.OriginInstanceId, origin.OperationId, recordId, revision, position));
        var publication = new RegisteredNativeListenerPublication(offered, receipt, effect);
        var json = JsonSerializer.Serialize(publication, RegisteredNativeListenerJson.Default.RegisteredNativeListenerPublication);
        if (publish)
            AppendFeed(database, head, position, origin, new BsonArray(FeedUpsert(RegisteredListenerFeedKind,
                new BsonDocument { ["LibraryId"] = library, ["Publication"] = json })), recipient => HasRegisteredNativeNotificationBaseline(library, recipient));
        var durable = new BsonDocument
        {
            ["_id"] = id, ["LibraryId"] = library, ["AgreementId"] = enrollment.AgreementId, ["OriginInstanceId"] = caller.InstanceId,
            ["OperationId"] = offered.Operation.OperationId, ["IntentFingerprint"] = digest,
            ["Receipt"] = new BsonDocument { ["Type"] = RegisteredListenerType, ["Version"] = 1, ["Result"] = json }
        };
        if (reviewed is not null)
            durable["ResolutionOperationId"] = reviewed.ResolutionOperationId;
        receipts.Insert(durable);
        return new HostOutcome<RegisteredNativeListenerReceipt>.Success(receipt);
    }

    private bool HostNativeListenerItemExists(Guid library, Guid track) =>
        ReadRegisteredHostNativeMapping(library, NativeEntityKind.Item, track) is not null;

    private static RegisteredNativeListenerPublication? ReadRegisteredNativeListenerReceipt(BsonDocument row)
    {
        if (!row["Receipt"].IsDocument || row["Receipt"].AsDocument is not { } receipt ||
            Text(receipt, "Type") != RegisteredListenerType || Text(receipt, "Result") is not { } json)
            return null;
        var parsed = ReadRegisteredNativeEditJson(json, RegisteredNativeListenerJson.Default.RegisteredNativeListenerPublication);
        return parsed is { Delivery: { Operation: { } key }, Receipt: { } original } && RegisteredNativeListenerJson.IsReceipt(parsed.Delivery, original) &&
            GuidMatches(row["LibraryId"], key.LibraryId) && GuidMatches(row["AgreementId"], key.AgreementId) &&
            GuidMatches(row["OriginInstanceId"], key.OriginInstanceId) && GuidMatches(row["OperationId"], key.OperationId) &&
            Text(row, "IntentFingerprint") == original.DeliveryDigest ? parsed : null;
    }

    private static RegisteredNativeListenerPublication? ReadRegisteredNativeListenerFeed(BsonDocument row, Guid library, long position)
    {
        var changes = row["Changes"].AsArray;
        if (changes.Count != 1 || !changes[0].IsDocument)
            return null;
        var change = changes[0].AsDocument;
        if (!change["Version"].IsInt32 || change["Version"].AsInt32 != 1 || Text(change, "Kind") != RegisteredListenerFeedKind ||
            Text(change, "Operation") != "Upsert" || !change["Payload"].IsDocument || !GuidMatches(change["Payload"]["LibraryId"], library) ||
            Text(change["Payload"].AsDocument, "Publication") is not { } json)
            return null;
        var parsed = ReadRegisteredNativeEditJson(json, RegisteredNativeListenerJson.Default.RegisteredNativeListenerPublication);
        return parsed is { Delivery: { Operation: { } key }, Receipt: { Record: { } record } receipt, Effect: { } effect } &&
            RegisteredNativeListenerJson.IsReceipt(parsed.Delivery, receipt) && effect.RecordId == record.RecordId && key.LibraryId == library &&
            record.FeedRevision == position && record.RecordRevision == position && GuidMatches(row["OriginInstanceId"], key.OriginInstanceId) &&
            GuidMatches(row["OperationId"], key.OperationId) ? parsed : null;
    }

    /// <summary>Refuses the unscoped legacy route once a caller has a retained native library baseline.</summary>
    private bool HasRegisteredNativeListenerBaseline(Guid library, Guid caller) => database.GetCollection<BsonDocument>("operation_receipts")
        .Find(Query.And(Query.EQ("LibraryId", library), Query.EQ("OriginInstanceId", caller)))
        .Any(row => row["Receipt"].IsDocument && Text(row["Receipt"].AsDocument, "Type") == RegisteredNativeBaselineReceipt);
}
